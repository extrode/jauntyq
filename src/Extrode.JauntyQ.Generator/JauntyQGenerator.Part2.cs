using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Extrode.JauntyQ.Analysis.Scoping;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Extrode.JauntyQ.SqlParser.Tokens;

namespace Extrode.JauntyQ.Generator;

public partial class JauntyQGenerator : IIncrementalGenerator
{
    /// <summary>
    /// Parses, validates and emits a single user .sql file. Pure function of
    /// (file, common prefix, schema state) so the incremental pipeline can
    /// cache it per file.
    ///
    /// Called only through <see cref="ProcessFile"/>, which contains a throw out
    /// of this method to the one file that caused it.
    /// </summary>
    private static FileResult ProcessFileCore(
        AdditionalText sqlFile,
        string commonPrefix,
        SchemaState schemaState,
        CancellationToken cancellationToken)
    {
        string entityName = ExtractEntityName(sqlFile.Path, commonPrefix);
        string methodName = System.IO.Path.GetFileNameWithoutExtension(sqlFile.Path);

        var sqlText = sqlFile.GetText(cancellationToken)?.ToString();
        if (string.IsNullOrWhiteSpace(sqlText))
            return FileResult.None(entityName, methodName, claims: false);

        // JNT2004 (H1): the folder/file name becomes a C# class/method name.
        // Reject anything that is not a bare identifier so a hostile path can't
        // inject code into the generated entity or method signature. "Queries"
        // is the safe catch-all entity and is always valid.
        if (!IdentifierGuard.IsValidIdentifier(entityName) || !IdentifierGuard.IsValidIdentifier(methodName))
        {
            var badNameDiag = ImmutableArray.Create(DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                $"SQL file path yields an illegal C# name (entity '{entityName}', method '{methodName}'). Rename the file/folder to a valid identifier (letters, digits, underscore; not starting with a digit)."));
            return FileResult.WithDiagnostics(entityName, methodName, badNameDiag);
        }

        // JNT2004 (H1, keyword case): a bare identifier can still be a reserved
        // C# keyword (a file literally named 'class.sql' or 'int.sql'). Unlike
        // parameters and column aliases — which flow through IdentifierGuard.Escape
        // — the entity/method names are emitted verbatim as a class and method,
        // so a keyword yields uncompilable code ('public class class'). Reject it
        // with actionable guidance rather than emit broken source.
        if (IdentifierGuard.IsReservedKeyword(entityName) || IdentifierGuard.IsReservedKeyword(methodName))
        {
            string offender = IdentifierGuard.IsReservedKeyword(methodName) ? methodName : entityName;
            var keywordNameDiag = ImmutableArray.Create(DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                $"SQL file path yields the C# reserved keyword '{offender}' as an entity/method name, which cannot be emitted as-is. Rename the file/folder (e.g. '{offender}Query')."));
            return FileResult.WithDiagnostics(entityName, methodName, keywordNameDiag);
        }

        // From here on the file claims its entity.method slot: a user file
        // always overrides the auto-CRUD synthetic of the same name, even
        // when it currently fails validation.
        if (schemaState.ParseFailed)
            // Stryker disable once Boolean : with no parsed schema there are no synthetics for a claim to suppress
            return FileResult.None(entityName, methodName, claims: true); // JNT6001 comes from the aggregate step

        var schema = schemaState.Schema;

        // Parse directives (before tokenization, since tokenizer strips comments)
        var (directives, cleanedSql) = Directives.DirectiveParser.Parse(sqlText!);

        // JNT3008 (warning, non-fatal): directive-lookalike comments that
        // parsed as nothing — a bare value-taking directive or a one-edit
        // typo of a known name. The line stayed a plain comment; tell the
        // author their intent was dropped instead of silently ignoring it.
        //
        // JNT3011 (warning, non-fatal) rides the same channel: a non-repeatable
        // directive written twice, where the later line overwrote the earlier
        // one silently. Both are collected before the -- @call short-circuit
        // below, so a file that binds a procedure still reports its directive
        // hygiene.
        var warnBuilder = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        if (directives.SuspiciousDirectives != null)
            foreach (var message in directives.SuspiciousDirectives)
                warnBuilder.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3008, message));
        if (directives.DuplicateDirectives != null)
            foreach (var message in directives.DuplicateDirectives)
                warnBuilder.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3011, message));
        var directiveWarnings = warnBuilder.ToImmutable();

        // -- @call binds to an existing stored procedure. The file has no SQL
        // body of its own; the callable contract (params + result columns)
        // comes from the schema snapshot, so this short-circuits the SQL
        // parse/validate pipeline entirely.
        if (directives.CallProcName != null)
        {
            // AUD-R8 (JNT2005 sibling-sweep): every other directive
            // presupposes the file has its own parsed query (a result shape,
            // parameters bound from the SQL text, a statement @identity can
            // check, etc.) -- none of that exists for @call. Before this
            // check, e.g. "-- @call X" + "-- @proc Y" in the same file
            // emitted ZERO diagnostics and silently discarded @proc (and
            // every other directive here behaves the same way, since the
            // @call branch below never consults them). Reject the
            // combination explicitly instead of silently picking @call.
            string? conflictingDirective =
                directives.IsProc ? "@proc" :
                directives.IsFirst ? "@first" :
                directives.ReturnsIdentity ? "@identity" :
                directives.IsStream ? "@stream" :
                directives.EachParams != null ? "@each" :
                directives.TypeDirectives != null ? "@type" :
                directives.ExplicitParams != null ? "@params" :
                (directives.ResultTypeName != null || directives.ResultIsVoid || directives.InlineColumns != null) ? "@result" :
                directives.AllowUnindexedReason != null ? "@allow-unindexed" :
                directives.AllowSortReason != null ? "@allow-sort" :
                directives.UnscopedReason != null ? "@unscoped" :
                directives.MirrorsTarget != null ? "@mirrors" :
                directives.AllowNPlusOneReason != null ? "@allow-n-plus-one" :
                null;

            if (conflictingDirective != null)
            {
                var conflictDiagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
                conflictDiagnostics.AddRange(directiveWarnings);
                conflictDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3003,
                    $"-- @call cannot be combined with -- {conflictingDirective}: @call has no SQL body of " +
                    "its own -- its parameter and result shape come entirely from the schema snapshot's " +
                    $"procedure signature, so -- {conflictingDirective} would be silently ignored. Remove one directive."));
                return FileResult.WithDiagnostics(entityName, methodName, conflictDiagnostics.ToImmutable());
            }

            var callDiagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            callDiagnostics.AddRange(directiveWarnings);

            if (schema == null)
                return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());

            if (!TryResolveProcedure(schema, directives.CallProcName, out var procedure))
            {
                callDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2005,
                    $"Stored procedure '{directives.CallProcName}' was not found in the schema snapshot. Re-run 'jaunty schema pull' after the procedure exists, or check the name."));
                return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());
            }

            // Reject illegal C# identifiers among the emitted result columns
            // (JNT2004), consistent with the SELECT projection guard.
            foreach (var rc in procedure!.Results)
            {
                if (!IdentifierGuard.IsValidIdentifier(DialectMapper.ToPascalCase(rc.Name)))
                {
                    callDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                        $"Stored procedure '{procedure.Name}' returns a column '{rc.Name}' that maps to an illegal C# identifier."));
                    return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());
                }
            }

            // JNT2011: two distinct result columns folding to the same
            // PascalCased property name would emit a duplicate member into
            // EmitProcCall's Result DTO (CodeEmitter.Part10.cs) -- the exact
            // sibling of the canonical row-POCO check in
            // JauntyQGenerator.Part4.cs, here for a stored procedure's own
            // result-set columns instead of a table's columns.
            string? dupProcCol = FindDuplicateColumnPropertyName(procedure.Results);
            if (dupProcCol != null)
            {
                callDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2011,
                    $"Stored procedure '{procedure.Name}' has two result columns that map to the same generated property '{dupProcCol}'. " +
                    $"The Result DTO cannot declare '{dupProcCol}' twice; alias one column distinctly in the procedure's own SELECT."));
                return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());
            }
            foreach (var resultCol in procedure.Results)
            {
                if (DialectMapper.ToPascalCase(resultCol.Name) == methodName)
                {
                    callDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2011,
                        $"Stored procedure '{procedure.Name}' returns a column '{resultCol.Name}' that maps to the property '{methodName}', " +
                        $"the name of its own generated type Result.{methodName}, and a C# member cannot share its type's name. " +
                        $"Alias the column in the procedure's SELECT or rename the .sql file."));
                    return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());
                }
            }

            // JNT2013: two distinct parameters folding to the same C# formal
            // would emit a duplicate parameter into every EmitProcCall
            // overload (CodeEmitter.Part11.cs) -- the parameter-list sibling
            // of the result-column check immediately above. No rename by the
            // generator can resolve this: both names are real and legitimate,
            // so it has to be rejected and aliased in the procedure itself.
            string? dupProcParam = FindDuplicateParameterName(procedure.Params, out string? firstRaw, out string? secondRaw);
            if (dupProcParam != null)
            {
                callDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2013,
                    $"Stored procedure '{procedure.Name}' has two parameters, '{firstRaw}' and '{secondRaw}', that map to the same generated parameter '{dupProcParam}'. " +
                    $"The generated method cannot declare '{dupProcParam}' twice; rename one of them in the procedure definition."));
                return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());
            }

            // JNT2026: two return-value parameters. A procedure has one return
            // status, so both would become `out` parameters of which at most
            // one can ever be populated, with nothing defining which. Checked
            // here rather than in the emitter for the same reason JNT2013 is:
            // the emitter's job is to emit, and a parameter list that cannot be
            // emitted correctly has to be refused before it gets there.
            int returnValueParams = 0;
            string? secondReturnValueParam = null;
            string? firstReturnValueParam = null;
            foreach (var p in procedure.Params)
            {
                if (p.Direction != ProcedureParamDirection.ReturnValue)
                    continue;
                returnValueParams++;
                if (returnValueParams == 1)
                    firstReturnValueParam = p.Name;
                else if (returnValueParams == 2)
                    secondReturnValueParam = p.Name;
            }
            if (returnValueParams > 1)
            {
                callDiagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2026,
                    $"Stored procedure '{procedure.Name}' declares {returnValueParams} parameters with direction 'ReturnValue' ('{firstReturnValueParam}', '{secondReturnValueParam}', ...). " +
                    $"A procedure has exactly one return status, so at most one of them could ever carry a value and nothing defines which. " +
                    $"Keep one and give the others direction 'Out'."));
                return FileResult.WithDiagnostics(entityName, methodName, callDiagnostics.ToImmutable());
            }

            string callSource = CodeEmitter.EmitProcCall(entityName, methodName, procedure, schema.Dialect, schema);
            return new FileResult(
                PerFileHintName(entityName, methodName),
                callSource,
                callDiagnostics.ToImmutable(),
                new FileSummary(entityName, methodName, claims: true, emitted: true, canonicalTable: null, emitsResultType: procedure.Results.Count > 0),
                fingerprint: $"@call:{procedure.Name}",
                path: sqlFile.Path);
        }

        // Tokenize (use cleaned SQL with directive lines removed)
        var tokens = SqlTokenizer.Tokenize(cleanedSql, schema?.Dialect);

        // JNT1003: input exceeded the tokenizer's size cap and was refused
        // before any tokenizing happened. Bail before parsing.
        int tooLargeIndex = tokens.FindIndex(t => t.Type == Extrode.JauntyQ.SqlParser.Tokens.TokenType.TooLarge);
        if (tooLargeIndex >= 0)
        {
            var tooLargeDiag = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            tooLargeDiag.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT1003,
                $"SQL text is {tokens[tooLargeIndex].Value} characters, exceeding the {SqlTokenizer.MaxInputLength}-character limit; refusing to tokenize."));
            return FileResult.WithDiagnostics(entityName, methodName, tooLargeDiag.ToImmutable());
        }

        // JNT1005: parenthesis nesting exceeded the tokenizer's depth cap and
        // was refused. The recursive-descent parser is O(n²) in depth, so a
        // pathologically deep file would otherwise hang the build. Bail before
        // parsing.
        int tooDeepIndex = tokens.FindIndex(t => t.Type == Extrode.JauntyQ.SqlParser.Tokens.TokenType.TooDeep);
        if (tooDeepIndex >= 0)
        {
            var tooDeepDiag = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            tooDeepDiag.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT1005,
                $"SQL nests parentheses more than {SqlTokenizer.MaxNestingDepth} levels deep; refusing to parse. Simplify the query — nesting this deep is almost always a generated-SQL or copy-paste error."));
            return FileResult.WithDiagnostics(entityName, methodName, tooDeepDiag.ToImmutable());
        }

        // JNT1002: an unterminated block comment, quoted identifier
        // ([Name/"Name/`Name), or string literal ran to end-of-input. Bail
        // before parsing rather than let the parser work off a
        // truncated/corrupted token stream.
        int unterminatedIndex = tokens.FindIndex(t => t.Type == Extrode.JauntyQ.SqlParser.Tokens.TokenType.Unterminated);
        if (unterminatedIndex >= 0)
        {
            var unterminatedDiag = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            unterminatedDiag.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT1002,
                $"Unterminated {tokens[unterminatedIndex].Value}: reached end of file before finding its closing delimiter."
                + BackslashEscapeHint(tokens[unterminatedIndex].Value, cleanedSql)));
            return FileResult.WithDiagnostics(entityName, methodName, unterminatedDiag.ToImmutable());
        }

        // JNT1004: a character the tokenizer does not recognize. Bail before
        // parsing — skipping the character (the old behavior) silently corrupts
        // the token stream and the parsed model no longer describes the query
        // that will actually run.
        int unknownIndex = tokens.FindIndex(t => t.Type == Extrode.JauntyQ.SqlParser.Tokens.TokenType.Unknown);
        if (unknownIndex >= 0)
        {
            var unknownDiag = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            unknownDiag.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT1004,
                $"Unsupported character '{tokens[unknownIndex].Value}' in SQL; JauntyQ cannot safely parse this file. Remove the character or rewrite the construct."));
            return FileResult.WithDiagnostics(entityName, methodName, unknownDiag.ToImmutable());
        }

        // Parse
        var queryModel = SqlParser.SqlParser.Parse(tokens, methodName);

        // Validate
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        diagnostics.AddRange(directiveWarnings);
        var errors = QueryValidator.Validate(queryModel, schema);

        // Spec 015: -- @allow-unindexed <reason> accepts this query's unindexed
        // filters deliberately. Applied HERE rather than inside QueryValidator
        // because the validator takes no directives and threading them through
        // every caller would spread a narrow policy across a wide surface --
        // the suppression is a reporting decision, not an analysis one.
        //
        // Only JNT8004. Every other diagnostic this query raises still fires,
        // which is what keeps the directive an accepted-scan marker rather than
        // a general silencer.
        //
        // -- @allow-sort is the same shape one code over: it accepts JNT8007,
        // the runtime sort, and nothing else. Tracked with its own bool rather
        // than a shared one so each directive's JNT8012 rests on its own
        // evidence -- a query carrying both directives where only the filter
        // index has landed must still be told the sort one is dead.
        bool allowUnindexed = directives.AllowUnindexedReason != null;
        bool allowSort = directives.AllowSortReason != null;
        bool suppressedFilter = false;
        bool suppressedSort = false;

        bool hasErrors = false;
        foreach (var error in errors)
        {
            if (allowUnindexed && error.Code == "JNT8004")
            {
                suppressedFilter = true;
                continue;
            }

            if (allowSort && error.Code == "JNT8007")
            {
                suppressedSort = true;
                continue;
            }

            diagnostics.Add(DiagnosticInfo.ForValidation(error));
            if (error.Severity == ValidationSeverity.Error)
                hasErrors = true;
        }

        // Spec 021: each reach of a scoped table with no scope-parameter proof
        // is an error. The file still claims its method slot, so a synthetic
        // auto-CRUD method of the same name does not quietly take its place.
        // -- @unscoped <reason> accepts them for this file only.
        bool unscoped = directives.UnscopedReason != null;
        bool suppressedUnscoped = false;
        if (schemaState.Scopes != null)
        {
            foreach (var reach in ScopeAnalyzer.FindUnproven(queryModel, schemaState.Scopes))
            {
                if (unscoped)
                {
                    suppressedUnscoped = true;
                    continue;
                }
                diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT4005, reach.Message));
                hasErrors = true;
            }
        }

        // JNT8012: the directive is present but nothing needed suppressing. An
        // exemption that outlives the condition that justified it is how an
        // escape hatch quietly becomes the default, so a dead one is reported
        // rather than tolerated.
        //
        // "Suppressed nothing" is only evidence of a dead directive when the
        // JNT8004 analysis actually reached a verdict. Three cases where it
        // does not, and where the old placement -- before the gate below --
        // reported the directive as dead anyway:
        //
        //   * schema == null: no snapshot, so no index analysis ran at all.
        //   * hasErrors: the query failed earlier validation, so its filter
        //     columns were never resolved against any index.
        //   * the snapshot declares no index metadata anywhere, which makes
        //     QueryValidator's index checks return early (Part2.cs:88) --
        //     a schema that simply never recorded indexes cannot show that
        //     this query's filters are covered.
        //
        // In all three the consumer was told "the index it was waiting for
        // probably exists now: remove the directive" on the strength of an
        // analysis that never happened. Deleting the directive on that advice
        // would then produce the JNT8004 it was suppressing all along.
        if (hasErrors || schema == null)
            return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());

        if (allowUnindexed && !suppressedFilter && SchemaDeclaresAnyIndex(schema))
        {
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT8012,
                "-- @allow-unindexed is declared but no filter column on this query is unindexed, so it " +
                "suppresses nothing. The index it was waiting for probably exists now: remove the directive. " +
                $"(Stated reason: {directives.AllowUnindexedReason})"));
        }

        // JNT4006, gated like JNT8012: only when the scope analysis reached a
        // verdict, which needs a scope file with at least one entry left.
        if (unscoped && !suppressedUnscoped && schemaState.Scopes is { Count: > 0 })
        {
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT4006,
                "-- @unscoped is declared but this query reaches every scoped table with its scope parameter, " +
                "so it accepts nothing. Remove the directive. " +
                $"(Stated reason: {directives.UnscopedReason})"));
        }

        // The sort half, gated identically. Naming the directive in the message
        // is what keeps "remove the directive" unambiguous on a query that
        // carries both.
        if (allowSort && !suppressedSort && SchemaDeclaresAnyIndex(schema))
        {
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT8012,
                "-- @allow-sort is declared but no ORDER BY column on this query is unindexed, so it " +
                "suppresses nothing. The index it was waiting for probably exists now: remove the directive. " +
                $"(Stated reason: {directives.AllowSortReason})"));
        }

        // -- @result void (JNT3003): the method returns rows affected, so a
        // statement that produces rows would have them silently discarded.
        if (directives.ResultIsVoid)
        {
            string? rowSource =
                queryModel.StatementType == StatementType.Select ? "a SELECT" :
                queryModel.HasReturning ? "a RETURNING clause" :
                HasOutputClause(tokens) ? "an OUTPUT clause" :
                directives.ReturnsIdentity ? "-- @identity" :
                directives.IsFirst ? "-- @first" :
                directives.IsStream ? "-- @stream" :
                null;
            if (rowSource != null)
            {
                diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3003,
                    $"-- @result void cannot be combined with {rowSource}: it returns rows, and -- @result void " +
                    "returns the rows-affected count instead, so they would be silently discarded. Remove one."));
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }
        }

        // -- @identity preconditions (JNT7001). Synthetic auto-CRUD SQL
        // only carries the directive when resolvable; this gate catches
        // user files.
        if (directives.ReturnsIdentity)
        {
            string? problem = null;
            if (queryModel.HasReturning)
                problem = "-- @identity cannot be combined with a user-written RETURNING clause; use one or the other";
            else if (directives.IsProc)
                problem = "-- @identity cannot be combined with -- @proc";
            else if (queryModel.StatementType != StatementType.Insert)
                problem = "-- @identity is only valid on INSERT statements";
            else if (string.IsNullOrEmpty(schema.Dialect))
                problem = "-- @identity requires a dialect in the schema snapshot; re-run 'jaunty schema pull' with the current CLI";
            else if (CodeEmitter.ResolveIdentityInfo(queryModel, schema, directives) == null)
                problem = $"-- @identity requires exactly one identity column on the target table '{queryModel.TargetTable}'";
            // SQL Server returns the identity through OUTPUT INSERTED, which the
            // emitter splices in before VALUES; with no VALUES (INSERT ... SELECT)
            // the statement would run and then report no identity.
            else if (string.Equals(schema.Dialect, "sqlserver", StringComparison.OrdinalIgnoreCase)
                && CodeEmitter.FindValuesKeyword(cleanedSql) < 0)
                problem = "-- @identity on SQL Server requires INSERT ... VALUES, where OUTPUT INSERTED can be placed";

            if (problem != null)
            {
                diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT7001, problem));
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }
        }

        // -- @stream preconditions (JNT3003). Streaming yields rows lazily off
        // the reader, so it is only meaningful for multi-row SELECTs and cannot
        // combine with @first (single row) or @proc.
        if (directives.IsStream)
        {
            string? problem = null;
            if (queryModel.StatementType != StatementType.Select)
                problem = "-- @stream is only valid on SELECT queries";
            else if (directives.IsFirst)
                problem = "-- @stream cannot be combined with -- @first (streaming is for multi-row results)";
            else if (directives.IsProc)
                problem = "-- @stream cannot be combined with -- @proc";

            if (problem != null)
            {
                diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3003, problem));
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }
        }

        // -- @first preconditions (JNT3003). @first reduces a result set to its
        // first row, so it needs a result set: a SELECT, or a CRUD statement
        // carrying RETURNING (which routes through Emit and does have rows).
        // On a plain INSERT/UPDATE/DELETE it was SILENTLY dropped -- the same
        // silent-ignore the @stream and @each gates above and below exist to
        // prevent, left ungated because nothing observable goes wrong: a plain
        // INSERT has no result shape for @first to change. Nothing observable
        // going wrong is exactly why the author never finds out, which is the
        // JNT2015/JNT2019/JNT2020 policy applied here -- a directive is
        // applied or it is reported.
        if (directives.IsFirst
            && queryModel.StatementType != StatementType.Select
            && !queryModel.HasReturning)
        {
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3003, HasOutputClause(tokens)
                ? "-- @first is not valid here: the generated " +
                  "method does not read the rows of an OUTPUT clause, so the directive would be silently ignored. " +
                  "Remove it, or the OUTPUT clause."
                : "-- @first is only valid on a SELECT or on a statement with a RETURNING clause: " +
                  $"a plain {queryModel.StatementType.ToString().ToUpperInvariant()} produces no rows for it to " +
                  "reduce, so the directive would be silently ignored. Remove it, or add RETURNING."));
            return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
        }

        // -- @result TypeName / (T1 Name1, ...) preconditions (JNT3003), the
        // same rule as @first above: both shape a result set, and a plain
        // INSERT/UPDATE/DELETE reaches EmitCrud, which returns rows affected
        // and reads neither, so the directive would be silently ignored.
        if ((directives.ResultTypeName != null || directives.InlineColumns != null)
            && queryModel.StatementType != StatementType.Select
            && !queryModel.HasReturning)
        {
            string form = directives.ResultTypeName ?? "(...)";
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3003, HasOutputClause(tokens)
                ? $"-- @result {form} is not valid here: the " +
                  "generated method does not read the rows of an OUTPUT clause and returns the rows-affected count, " +
                  "so the directive would be silently ignored. Remove it, or the OUTPUT clause."
                : $"-- @result {form} is only valid on a SELECT or on a statement with a RETURNING clause: " +
                  $"a plain {queryModel.StatementType.ToString().ToUpperInvariant()} returns the rows-affected count, " +
                  "so the directive would be silently ignored. Remove it (or write -- @result void), or add RETURNING."));
            return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
        }

        // -- @each preconditions (JNT3003). Runtime IN-list expansion is
        // implemented for SELECT queries only; left ungated on a CRUD
        // statement, the directive would be SILENTLY ignored (the parameter
        // stays scalar and the SQL is never expanded) — fail the file with a
        // clear message instead.
        // EachParams is null until a name is added, so non-null means non-empty.
        if (directives.EachParams != null)
        {
            string? eachProblem = null;
            if (queryModel.StatementType != StatementType.Select)
                eachProblem = "-- @each is only supported on SELECT queries; runtime IN-list expansion is not implemented for INSERT/UPDATE/DELETE";
            else if (directives.IsProc)
                eachProblem = "-- @each cannot be combined with -- @proc (a stored procedure call has a fixed parameter list; IN-list expansion rewrites the SQL text)";
            else
            {
                // A name matching no parameter would otherwise be a silent
                // no-op: the method takes a scalar instead of a list and the
                // SQL is never expanded. Same never-silently-ignored rule as
                // the gates above.
                foreach (var eachName in directives.EachParams)
                {
                    if (!queryModel.Parameters.Exists(p => string.Equals(p.Name, eachName, StringComparison.OrdinalIgnoreCase)))
                    {
                        eachProblem = $"-- @each names unknown parameter '{eachName}': the query has no @{eachName} parameter. Check the spelling; left as-is the directive would be silently ignored.";
                        break;
                    }
                }
            }

            if (eachProblem != null)
            {
                diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT3003, eachProblem));
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }
        }

        // JNT7002: -- @proc emits a "CREATE OR ALTER PROCEDURE ... AS BEGIN
        // ... END" DDL script (EmitProcScript) with T-SQL-only parameter
        // types from CSharpToSqlTypeMapper (nvarchar(MAX), uniqueidentifier,
        // datetime2, varbinary(MAX), bit). Postgres and MySQL have no
        // "CREATE OR ALTER" syntax and no "uniqueidentifier" type, and
        // SQLite has no stored procedures at all -- without this gate, a
        // non-SQL-Server project's -- @proc file silently generated a
        // non-functional SQL string constant with zero diagnostic anywhere
        // in the pipeline.
        if (directives.IsProc && !string.Equals(schema.Dialect, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT7002,
                $"-- @proc generates SQL Server-only T-SQL (CREATE OR ALTER PROCEDURE, T-SQL parameter types) and is not supported under the '{schema.Dialect}' dialect."));
            return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
        }

        // JNT2004: an explicit -- @proc <name> becomes the CommandText string
        // literal emitted for the StoredProcedure call. Reject anything that is
        // not a bare identifier so a hostile name cannot break out of the C#
        // literal and inject build-time code. A synthesized name (entity_method)
        // is already identifier-validated upstream, so only the explicit form
        // needs guarding here.
        if (directives.IsProc
            && directives.ProcName != null
            && !IdentifierGuard.IsValidIdentifier(directives.ProcName))
        {
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                $"-- @proc name '{directives.ProcName}' is not a valid C# identifier. Use letters, digits, and underscores, not starting with a digit."));
            return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
        }

        string source;
        string? canonicalTable = null;
        bool emitsResultType = false;

        if (queryModel.StatementType != StatementType.Select)
        {
            // CRUD (INSERT, UPDATE, DELETE) — no projection, returns int

            // JNT2004 (H2): parameter names are emitted as C# parameter
            // identifiers; reject illegal ones before they reach emission.
            var crudParamDiag = ValidateParameterNames(queryModel, entityName, methodName);
            if (crudParamDiag != null)
            {
                diagnostics.Add(crudParamDiag);
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }

            // JNT4003: Check for unresolved parameter types
            bool hasUnresolvedCrudParam = false;
            foreach (var param in queryModel.Parameters)
            {
                string inferredType = CodeEmitter.InferCrudParameterType(param, queryModel, schema, directives);
                if (inferredType == "object")
                {
                    diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT4003, param.Name));
                    hasUnresolvedCrudParam = true;
                }
            }

            if (hasUnresolvedCrudParam)
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());

            if (queryModel.HasReturning)
            {
                // RETURNING makes a CRUD statement row-returning: build a
                // projection from the RETURNING list (plain columns resolve
                // against the target table; expressions follow Feature A) and
                // emit reader code instead of a rows-affected int.
                var returningProjection = ProjectionBuilder.Build(queryModel, queryModel.Returning, schema, directives);

                var retExprDiag = ValidateExpressionTypes(queryModel.Returning, returningProjection, directives);
                if (retExprDiag.Count > 0)
                {
                    foreach (var d in retExprDiag)
                        diagnostics.Add(d);
                    return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
                }

                foreach (var pcol in returningProjection.Columns)
                {
                    if (!IdentifierGuard.IsValidIdentifier(pcol.Name))
                    {
                        diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                            $"RETURNING column or alias maps to an illegal C# identifier '{pcol.Name}'. Use a valid identifier."));
                        return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
                    }
                }

                // JNT3009: duplicate emitted property name in the RETURNING row
                // type (same rule as the SELECT projection below).
                var dupReturningCol = FindDuplicateResultColumn(returningProjection)
                    ?? ApplyResultDirective(ref returningProjection, directives)
                    ?? (directives.ResultTypeName == null ? FindResultColumnNamedLikeItsType(returningProjection) : null);
                if (dupReturningCol != null)
                {
                    diagnostics.Add(dupReturningCol);
                    return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
                }
                emitsResultType = directives.ResultTypeName == null;

                source = CodeEmitter.EmitCrudReturning(queryModel, returningProjection, cleanedSql, entityName, schema, directives);
            }
            else
            {
                source = CodeEmitter.EmitCrud(queryModel, cleanedSql, entityName, schema, directives);
            }
        }
        else
        {
            // SELECT — build projection and emit reader code
            var projection = ProjectionBuilder.Build(queryModel, schema, directives);

            // JNT3005/JNT3006: expression projection type resolution.
            var exprDiag = ValidateExpressionTypes(queryModel.Columns, projection, directives);
            if (exprDiag.Count > 0)
            {
                foreach (var d in exprDiag)
                    diagnostics.Add(d);
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }

            // JNT2004 (C1): every projected name is emitted as a C# member;
            // reject any that is not a bare identifier so a hostile column
            // alias cannot inject code into the generated projection type.
            foreach (var pcol in projection.Columns)
            {
                if (!IdentifierGuard.IsValidIdentifier(pcol.Name))
                {
                    diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                        $"Column or alias maps to an illegal C# identifier '{pcol.Name}'. Use a SQL alias that is a valid identifier (letters, digits, underscore; not starting with a digit)."));
                    return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
                }
            }

            // JNT3009: two SELECT items that map to the same generated property
            // name (e.g. `id as X, other as X`, or `x`/`X`, or `my_col`/`myCol`
            // after PascalCasing) would emit a row type with a duplicate member
            // — a confusing CS0102 inside generated code. Catch it here with a
            // clear diagnostic naming the property.
            var dupResultCol = FindDuplicateResultColumn(projection);
            if (dupResultCol != null)
            {
                diagnostics.Add(dupResultCol);
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }

            // -- @result TypeName / (T1 Name1, ...): validated against the
            // projection, which the inline form then renames and retypes.
            dupResultCol = ApplyResultDirective(ref projection, directives);
            if (dupResultCol != null)
            {
                diagnostics.Add(dupResultCol);
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }

            // JNT2004 (H2): parameter names are emitted as C# parameter identifiers.
            var selectParamDiag = ValidateParameterNames(queryModel, entityName, methodName);
            if (selectParamDiag != null)
            {
                diagnostics.Add(selectParamDiag);
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
            }

            // JNT4003: Check for unresolved parameter types
            bool hasUnresolvedParam = false;
            foreach (var param in queryModel.Parameters)
            {
                string inferredType = CodeEmitter.InferParameterType(param.Name, queryModel, projection, schema, directives);
                if (inferredType == "object")
                {
                    diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT4003, param.Name));
                    hasUnresolvedParam = true;
                }
            }

            if (hasUnresolvedParam)
                return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());

            // Full-row single-table projections return the canonical
            // per-table POCO instead of a query-specific Result type.
            string? canonicalRowType = ResolveCanonicalRowType(queryModel, projection, schema, directives);
            if (canonicalRowType != null)
                canonicalTable = queryModel.Tables[0].TableName;
            else if (directives.ResultTypeName == null)
            {
                var aliasNamedLikeType = FindResultColumnNamedLikeItsType(projection);
                if (aliasNamedLikeType != null)
                {
                    diagnostics.Add(aliasNamedLikeType);
                    return FileResult.WithDiagnostics(entityName, methodName, diagnostics.ToImmutable());
                }
                emitsResultType = true;
            }

            source = CodeEmitter.Emit(queryModel, projection, cleanedSql, entityName, schema, directives, canonicalRowType);
        }

        // Build-time RISKY or BREAKING impact (JNT9004): this file passed validation against
        // the effective (post-migration) schema, so a named column the migration
        // removed already failed above via the JNT2xxx validation errors. A
        // column removed under a subquery "*" (a top-level "*" is JNT3002)
        // passes validation but classifies BREAKING, so
        // flag RISKY and BREAKING alike as a non-fatal warning without changing
        // what fails the build.
        if (schemaState.MigrationDelta != null)
        {
            // Stryker disable once String : ClassifySingle copies EntityMethod into its result and the JNT9004 text below builds its own
            var impactInput = new QueryImpactInput(sqlFile.Path, $"{entityName}.{methodName}",
                ReferencedObjects.Resolve(queryModel));
            var impact = ImpactClassifier.ClassifySingle(schemaState.MigrationDelta, impactInput);
            if (impact.Classification != Classification.Safe)
            {
                var reasonTexts = new System.Collections.Generic.List<string>(impact.Reasons.Count);
                foreach (var r in impact.Reasons)
                    reasonTexts.Add($"{r.SchemaObject} {r.Effect}");
                var reasons = string.Join("; ", reasonTexts);
                diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT9004,
                    $"{entityName}.{methodName}: {reasons} " +
                    (impact.Classification == Classification.Breaking
                        ? "(BREAKING: a pending migration removed what this query reads)"
                        : "(RISKY: a pending migration changed what this query reads)")));
            }
        }

        return new FileResult(
            PerFileHintName(entityName, methodName),
            source,
            diagnostics.ToImmutable(),
            new FileSummary(entityName, methodName, claims: true, emitted: true, canonicalTable, emitsResultType, emitsProcType: directives.IsProc),
            ComputeFingerprint(tokens),
            queryModel,
            sqlFile.Path,
            directives.MirrorsTarget,
            directives.AllowNPlusOneReason);
    }

    /// <summary>
    /// Returns a JNT3009 diagnostic when two projected columns collapse to the
    /// same emitted member name, else null. The comparison is on the emitted
    /// form — <c>DialectMapper.ToPascalCase(name)</c>, exactly what the row POCO
    /// and mapper use — so it catches case-only clashes (<c>x</c>/<c>X</c>) and
    /// separator clashes (<c>my_col</c>/<c>myCol</c>) that both fold to one C#
    /// property, which the compiler would otherwise reject with an opaque CS0102
    /// inside generated code.
    /// </summary>
    private static DiagnosticInfo? FindDuplicateResultColumn(ProjectionModel projection)
    {
        var seen = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
        foreach (var pcol in projection.Columns)
        {
            string emitted = DialectMapper.ToPascalCase(pcol.Name);
            if (!seen.Add(emitted))
                return DiagnosticInfo.From(JauntyDiagnostics.JNT3009,
                    $"Two result columns map to the same generated property '{emitted}'. Give each SELECT/RETURNING item a distinct alias (AS) — the generated row type cannot declare '{emitted}' twice.");
        }
        return null;
    }

    /// <summary>
    /// JNT3009's other shape: a query's own result type is named after the
    /// query (Result.{Name}), so a column folding to that name would be a
    /// member named like its enclosing type (CS0542).
    /// </summary>
    private static DiagnosticInfo? FindResultColumnNamedLikeItsType(ProjectionModel projection)
    {
        foreach (var pcol in projection.Columns)
        {
            string emitted = DialectMapper.ToPascalCase(pcol.Name);
            if (emitted == projection.Name)
                return DiagnosticInfo.From(JauntyDiagnostics.JNT3009,
                    $"Result column '{pcol.Name}' maps to the property '{emitted}', the name of its own generated type Result.{projection.Name}, " +
                    $"and a C# member cannot share its type's name. Alias the column (AS) or rename the .sql file.");
        }
        return null;
    }

    /// <summary>
    /// Applies <c>-- @result TypeName</c> and <c>-- @result (T1 Name1, ...)</c>
    /// to a SELECT or RETURNING projection. Both forms are emitted verbatim as
    /// C#, so each name is checked first (JNT2004). The inline form must
    /// declare every projected column, in any order, under its
    /// PascalCased name compared case-insensitively (JNT3012); the projection
    /// is then replaced by one carrying the declared names and types, which
    /// the DTO and the reader calls are both emitted from. Null when the
    /// directive is absent or applies cleanly.
    /// </summary>
    private static DiagnosticInfo? ApplyResultDirective(ref ProjectionModel projection, Directives.DirectiveModel directives)
    {
        if (directives.ResultTypeName != null && !IsResultTypeName(directives.ResultTypeName))
            return DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                $"-- @result type '{directives.ResultTypeName}' is not a C# type name. Use a class name, optionally namespace-qualified (MyApp.Dto.ProductCard).");

        var declared = directives.InlineColumns;
        if (declared == null)
            return null;

        foreach (var d in declared)
        {
            if (!IdentifierGuard.IsValidIdentifier(d.Name) || !IsResultTypeName(d.Type))
                return DiagnosticInfo.From(JauntyDiagnostics.JNT2004,
                    $"-- @result column '{d.Type} {d.Name}' is not a C# type followed by a valid identifier. Write each column as '<type> <Name>'.");
        }

        var problems = new System.Collections.Generic.List<string>();
        foreach (var d in declared)
        {
            if (!projection.Columns.Exists(c => ResultColumnMatches(c, d)))
                problems.Add($"it declares '{d.Name}', which no column of the query maps to");
        }
        foreach (var c in projection.Columns)
        {
            if (!declared.Exists(d => ResultColumnMatches(c, d)))
                problems.Add($"the query returns '{c.SourceName}', which it does not declare");
        }
        if (problems.Count == 0 && declared.Count != projection.Columns.Count)
            problems.Add($"it declares {declared.Count} columns where the query returns {projection.Columns.Count}");
        if (problems.Count > 0)
            return DiagnosticInfo.From(JauntyDiagnostics.JNT3012,
                $"-- @result ({string.Join(", ", declared.ConvertAll(d => $"{d.Type} {d.Name}"))}) does not match the query's columns: " +
                string.Join("; ", problems) + ". Declare exactly the query's columns, named after their aliases.");

        // The reader call is emitted for the declared type, and providers do
        // not agree on conversions: SqlDataReader.GetInt64 on an int column
        // throws where Npgsql widens. A non-nullable declaration over a
        // nullable column throws on the first NULL. So the declared type must
        // be the column's own type, or its nullable form.
        foreach (var d in declared)
        {
            var source = projection.Columns.Find(c => ResultColumnMatches(c, d));
            string declaredType = NormalizeResultType(d.Type);
            if (declaredType != source.Type && declaredType != source.Type + "?")
                problems.Add($"it declares '{d.Type} {d.Name}', but the column '{source.SourceName}' reads as '{source.Type}'");
        }
        if (problems.Count > 0)
            return DiagnosticInfo.From(JauntyDiagnostics.JNT3012,
                $"-- @result ({string.Join(", ", declared.ConvertAll(d => $"{d.Type} {d.Name}"))}) does not match the query's column types: " +
                string.Join("; ", problems) + ". Declare each column as the type it reads as, or that type with '?'.");

        var columns = new System.Collections.Generic.List<ProjectionColumn>(declared.Count);
        for (int i = 0; i < declared.Count; i++)
        {
            var source = projection.Columns.Find(c => ResultColumnMatches(c, declared[i]));
            columns.Add(new ProjectionColumn
            {
                Name = declared[i].Name,
                Type = NormalizeResultType(declared[i].Type),
                Ordinal = source.Ordinal,
                SourceName = source.SourceName,
                IsExpression = source.IsExpression,
            });
        }
        projection = new ProjectionModel { Name = projection.Name, Columns = columns };
        return null;
    }

    private static bool ResultColumnMatches(ProjectionColumn column, Directives.InlineColumn declared)
        => string.Equals(DialectMapper.ToPascalCase(declared.Name), column.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A type name that is safe to emit verbatim: dotted identifiers, an
    /// optional <c>global::</c> prefix, then optionally <c>[]</c> and <c>?</c>.
    /// </summary>
    private static bool IsResultTypeName(string type)
    {
        string name = type.StartsWith("global::", StringComparison.Ordinal) ? type.Substring(8) : type;
        if (name.EndsWith("?", StringComparison.Ordinal))
            name = name.Substring(0, name.Length - 1);
        if (name.EndsWith("[]", StringComparison.Ordinal))
            name = name.Substring(0, name.Length - 2);
        foreach (var segment in name.Split('.'))
        {
            if (!IdentifierGuard.IsValidIdentifier(segment))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The emitter keys reader calls on the System-qualified names
    /// DialectMapper produces; a declared short name gets the same call.
    /// <c>global::</c> is dropped and BCL names map to their keywords, so
    /// <c>global::System.Int64</c> compares and reads as <c>long</c>.
    /// </summary>
    private static string NormalizeResultType(string type)
    {
        string baseType = type.StartsWith("global::", StringComparison.Ordinal) ? type.Substring(8) : type;
        bool nullable = baseType.EndsWith("?", StringComparison.Ordinal);
        if (nullable)
            baseType = baseType.Substring(0, baseType.Length - 1);
        bool array = baseType.EndsWith("[]", StringComparison.Ordinal);
        if (array)
            baseType = baseType.Substring(0, baseType.Length - 2);
        baseType = baseType switch
        {
            "System.Boolean" => "bool",
            "System.Byte" => "byte",
            "System.SByte" => "sbyte",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Decimal" => "decimal",
            "System.String" => "string",
            "System.Object" => "object",
            "System.Char" => "char",
            "DateTime" or "DateTimeOffset" or "TimeSpan" or "Guid" => "System." + baseType,
            _ => baseType,
        };
        return baseType + (array ? "[]" : "") + (nullable ? "?" : "");
    }

    /// <summary>
    /// SQL Server's row-returning form of INSERT/UPDATE/DELETE: a top-level
    /// <c>OUTPUT inserted.x</c> / <c>OUTPUT deleted.x</c>. The parser records
    /// RETURNING but not OUTPUT.
    /// </summary>
    private static bool HasOutputClause(System.Collections.Generic.List<Token> tokens)
    {
        int depth = 0;
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Type == TokenType.Symbol && t.Value == "(") depth++;
            else if (t.Type == TokenType.Symbol && t.Value == ")") depth--;
            else if (depth == 0
                && string.Equals(t.Value, "OUTPUT", StringComparison.OrdinalIgnoreCase)
                && IsOutputPseudoTable(tokens[i + 1].Value))
                return true;
        }
        return false;
    }

    // The tokenizer reads "inserted.x" as one identifier; a quoted
    // [inserted].[x] arrives as "inserted" followed by ".".
    private static bool IsOutputPseudoTable(string value)
        => string.Equals(value, "inserted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "deleted", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("inserted.", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("deleted.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Mirrors QueryValidator.Part2's own precondition for running the index
    /// checks at all: a snapshot with no index metadata anywhere makes JNT8004
    /// return early. Kept as its own predicate so JNT8012 asks the same
    /// question the analysis asked, rather than assuming the analysis ran.
    /// </summary>
    private static bool SchemaDeclaresAnyIndex(DatabaseSchema schema)
    {
        foreach (var table in schema.Tables.Values)
        {
            if (table.Indexes.Count > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Names the real cause when an unterminated string literal is actually a
    /// MySQL backslash escape.
    ///
    /// The tokenizer recognizes only the ANSI <c>''</c> escape, so <c>\'</c>
    /// leaves quote parity off by one and the scan runs to end of file —
    /// measured 2026-08-17 and pinned by <c>TokenizerTests</c>'s three
    /// backslash cases. The refusal itself is correct and deliberate; what was
    /// wrong is that JNT1002 then blamed a missing quote the author can see is
    /// present, sending them looking for a typo that is not there.
    ///
    /// Appended only to the <c>' ... '</c> arm (a backslash near an unclosed
    /// block comment or bracket means nothing) and only when the file actually
    /// contains the sequence. It is a hint, not a claim: the tokenizer has no
    /// dialect context — see the <c>@@</c> branch in <see cref="SqlTokenizer"/>
    /// — so this cannot tell a MySQL escape from a Windows path in a genuinely
    /// unbalanced SQL Server file, and says "if this is MySQL" rather than
    /// asserting. Honoring the escape properly needs dialect at the tokenizer,
    /// which is a decision recorded in <c>the todo list</c>, not a patch.
    /// </summary>
    private static string BackslashEscapeHint(string unterminatedKind, string sql)
    {
        if (unterminatedKind != "' ... '" || !sql.Contains(@"\'"))
            return string.Empty;

        return @" This file contains \', which is MySQL's backslash escape — JauntyQ's tokenizer" +
               " implements only the ANSI '' (doubled-quote) escape, so if this is MySQL SQL the" +
               @" literal is not unterminated, it is unreadable. Write '' in place of \'.";
    }
}

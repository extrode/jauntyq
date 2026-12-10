using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser.IR;

namespace Extrode.JauntyQ.Generator;

public static partial class CodeEmitter
{
    /// <summary>
    /// Resolves the schema column a parameter is bound to (explicit
    /// alias-qualification first, then the CRUD target table, then a unique
    /// unqualified match). An explicit qualifier (e.g. <c>e.outcome</c> in an
    /// INSERT...SELECT's source WHERE clause) must win over the CRUD target
    /// table even when the target table happens to have a same-named column —
    /// otherwise a write-target column silently shadows the column the SQL
    /// actually references.
    ///
    /// A binding carried up from a subquery or CTE body resolves against that
    /// body (<see cref="ParameterRef.BoundScope"/>), where SQL binds it. And an
    /// INSERT...SELECT's WHERE is outside the target table's scope, so there a
    /// compared parameter skips the target and looks only at the source tables.
    /// </summary>
    private static ColumnSchema? ResolveBoundColumn(ParameterRef param, QueryModel query, DatabaseSchema? schema, out string? tableName)
    {
        tableName = null;
        if (schema == null || string.IsNullOrEmpty(param.BoundColumnName))
            return null;

        var ctes = query.Ctes;
        query = BindingScope.Of(param, query, schema);
        bool targetOutOfScope = query.StatementType == StatementType.Insert && !param.IsWriteTarget;

        if (!string.IsNullOrEmpty(param.BoundTableAlias))
        {
            string? resolved = ResolveAlias(param.BoundTableAlias, query);
            if (resolved == null)
                return null;
            if (SchemaLookup.TryGetTable(schema, resolved, out var aliased) &&
                SchemaLookup.TryGetColumn(aliased!, param.BoundColumnName, out var aliasedCol))
            {
                tableName = resolved;
                return aliasedCol;
            }
            var qualifiedViaCte = ProjectionBuilder.ResolveThroughCtes(resolved, param.BoundColumnName, ctes, schema, depth: 0);
            if (qualifiedViaCte != null)
                tableName = resolved;
            return qualifiedViaCte;
        }

        if (query.TargetTable != null && !targetOutOfScope &&
            SchemaLookup.TryGetTable(schema, query.TargetTable, out var target) &&
            SchemaLookup.TryGetColumn(target!, param.BoundColumnName, out var targetCol))
        {
            tableName = query.TargetTable;
            return targetCol;
        }

        for (int i = targetOutOfScope ? 1 : 0; i < query.Tables.Count; i++)
        {
            var table = query.Tables[i];
            if (SchemaLookup.TryGetTable(schema, table.TableName, out var tableSchema) &&
                SchemaLookup.TryGetColumn(tableSchema!, param.BoundColumnName, out var col))
            {
                tableName = table.TableName;
                return col;
            }
        }

        // Not in any schema table: the column may be reached through a CTE,
        // as ResolveColumnType already allows for the parameter's type. Two
        // CTEs exposing it make the name ambiguous: leave it unresolved.
        ColumnSchema? match = null;
        string? matchTable = null;
        for (int i = targetOutOfScope ? 1 : 0; i < query.Tables.Count; i++)
        {
            var table = query.Tables[i];
            var viaCte = ProjectionBuilder.ResolveThroughCtes(table.TableName, param.BoundColumnName, ctes, schema, depth: 0);
            if (viaCte == null)
                continue;
            if (match != null)
                return null;
            match = viaCte;
            matchTable = table.TableName;
        }
        tableName = matchTable;
        return match;
    }

    private static EmittedParam CreateEmittedParam(string name, string csharpType, bool isNullable,
        ColumnSchema? column, string? tableName, bool isWriteTarget, bool isEach = false)
    {
        if (column == null)
            return new EmittedParam(name, csharpType, isNullable, isEach: isEach);
        return new EmittedParam(name, csharpType, isNullable,
            column.MaxLength, column.Precision, column.Scale, isWriteTarget,
            $"{tableName}.{column.Name}", isEach, column.DbType);
    }

    /// <summary>
    /// Client-side value guards, emitted before the connection opens.
    /// Null guards first: a null passed for a non-nullable reference parameter
    /// (possible from non-NRT callers) would otherwise surface as an NRE deep
    /// in the length guard / Size expression, or reach the provider as an
    /// unset parameter value — fail fast with the parameter's name instead.
    /// Then length guards for write parameters: fails fast with the exact
    /// column and limit instead of a server round-trip ending in a truncation
    /// error; also what makes the fixed DbParameter.Size safe (ADO.NET
    /// providers silently truncate oversize values to Size).
    /// </summary>
    private static void EmitValueGuards(System.Text.StringBuilder sb, System.Collections.Generic.List<EmittedParam> paramInfos, DatabaseSchema? schema = null)
    {
        // AUD-R50-03 (residual): exception type names are emitted as bare
        // literals here; a table whose entity/row-POCO name equals one of them
        // (e.g. "argument_exceptions") would otherwise shadow the BCL type
        // namespace-wide and break the throw with CS1729 — route through
        // TypeRef so the colliding case gets global::-qualified instead.
        string argNullExType = TypeRef(schema, "ArgumentNullException", "System");
        string argExType = TypeRef(schema, "ArgumentException", "System");
        bool any = false;
        foreach (var param in paramInfos)
        {
            // -- @each lists (IReadOnlyList<T>) and non-nullable string/byte[]
            // params dereference below (.Count/.Length) — null-guard them.
            if (!param.IsEach && param.CSharpType is not ("string" or "byte[]"))
                continue;
            sb.AppendLine($"            if ({param.CSharpName} is null)");
            sb.AppendLine($"                throw new {argNullExType}(nameof({param.CSharpName}));");
            any = true;
        }
        foreach (var param in paramInfos)
        {
            if (!param.IsWriteTarget || param.MaxLength is not int max || max <= 0)
                continue;
            bool isText = param.CSharpType is "string" or "string?";
            bool isBinary = param.CSharpType is "byte[]" or "byte[]?";
            if (!isText && !isBinary)
                continue;
            string unit = isText ? "characters" : "bytes";
            // Postgres, MySQL and SQLite measure varchar(n) in characters: a
            // surrogate pair is one. Length bounds the code-point count from
            // above, so the count only runs when Length is already over.
            string measured = $"{param.CSharpName}.Length";
            string condition = $"{param.CSharpName}.Length > {max}";
            if (isText && !QueryValidator.MeasuresLengthInCodeUnits(schema?.Dialect))
            {
                string codePoints = $"global::System.Text.Encoding.UTF32.GetByteCount({param.CSharpName}) / 4";
                condition += $" && {codePoints} > {max}";
                measured = $"({codePoints})";
            }
            if (param.CSharpType is not ("string" or "byte[]"))
                condition = $"{param.CSharpName} != null && {condition}";
            sb.AppendLine($"            if ({condition})");
            sb.AppendLine($"                throw new {argExType}($\"Value ({{{measured}}} {unit}) exceeds {param.ColumnDisplay} max length ({max}).\", nameof({param.CSharpName}));");
            any = true;
        }
        if (any)
            sb.AppendLine();
    }

    /// <summary>
    /// DbParameter.Size / Precision / Scale from the schema snapshot.
    /// Fixed Size keeps the server plan cache to one plan per query instead
    /// of one per distinct value length. Write parameters are guarded above,
    /// so the fixed Size can never truncate; comparison parameters size
    /// dynamically because a truncated key could match the wrong row.
    /// </summary>
    // A fixed Size is only safe where the guard counted in the provider's own
    // unit (UTF-16 code units, SQL Server) or the provider never truncates
    // input values to Size (MySqlConnector); elsewhere a value the character
    // guard passed can be longer in code units and would be truncated.
    private static void EmitParameterSizing(System.Text.StringBuilder sb, EmittedParam param, string varName, string? dialect = null) =>
        EmitParameterSizing(sb, param.CSharpType, param.MaxLength, param.Precision, param.Scale,
            param.IsWriteTarget && (QueryValidator.MeasuresLengthInCodeUnits(dialect)
                || string.Equals(dialect, "mysql", System.StringComparison.OrdinalIgnoreCase)
                || param.CSharpType is not ("string" or "string?")),
            varName, param.CSharpName);

    /// <summary>
    /// Same DbParameter.Size / Precision / Scale sizing, but for a value
    /// expression that is not simply "the parameter itself" — namely one
    /// element of a -- @each list (<see cref="EmitEachParameterBinding"/>),
    /// whose value expression is "list[i]", not the list parameter's own
    /// name, and whose emitted lines sit one nesting level deeper (inside
    /// the each-loop's own for-block). -- @each params are always comparison
    /// (IN-list) params, never write targets, so the dynamic-sizing branch
    /// is the only one reachable from that caller; the write-target branch
    /// exists for the plain single-value overload above.
    /// </summary>
    internal static void EmitParameterSizing(
        System.Text.StringBuilder sb, string csharpType, int? maxLength, int? precision, int? scale,
        bool isWriteTarget, string varName, string valueExpr, string indent = "                ")
    {
        bool isText = csharpType is "string" or "string?";
        bool isBinary = csharpType is "byte[]" or "byte[]?";
        if ((isText || isBinary) && maxLength is int max)
        {
            if (max < 0)
            {
                sb.AppendLine($"{indent}{varName}.Size = -1;");
            }
            else if (isWriteTarget)
            {
                sb.AppendLine($"{indent}{varName}.Size = {max};");
            }
            else
            {
                string sizeExpr = csharpType is "string" or "byte[]"
                    ? $"{valueExpr}.Length > {max} ? {valueExpr}.Length : {max}"
                    : $"{valueExpr} == null ? {max} : ({valueExpr}.Length > {max} ? {valueExpr}.Length : {max})";
                sb.AppendLine($"{indent}{varName}.Size = {sizeExpr};");
            }
        }

        if (csharpType is "decimal" or "decimal?" && precision is int prec && prec > 0)
        {
            sb.AppendLine($"{indent}{varName}.Precision = {prec};");
            sb.AppendLine($"{indent}{varName}.Scale = {scale ?? 0};");
        }
    }

    internal static void EmitColumnNames(System.Text.StringBuilder sb, string methodName, ProjectionModel projection)
    {
        sb.Append($"        private static readonly string[] __{methodName}Columns = {{ ");
        // Ordered by reader ordinal: an inline -- @result list keeps its own
        // declared order but each column still reads its SELECT position.
        var ordered = new System.Collections.Generic.List<ProjectionColumn>(projection.Columns);
        ordered.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
        for (int i = 0; i < ordered.Count; i++)
        {
            var col = ordered[i];
            string sourceName = string.IsNullOrEmpty(col.SourceName) ? col.Name : col.SourceName;
            if (i > 0) sb.Append(", ");
            // JNT2004 (C3): sourceName comes from a SQL alias/column and is
            // embedded in a regular string literal; encode it so a quote or
            // backslash cannot break out of the literal.
            sb.Append($"\"{IdentifierGuard.ToStringLiteral(sourceName)}\"");
        }
        sb.AppendLine(" };");
        // One-time shape-guard latch (0 = not yet validated). The guard runs on
        // the first execution of this query per process and never again, so the
        // per-row-free drift check is also per-query-once, as documented.
        sb.AppendLine($"        private static int __{methodName}Validated;");
    }

}

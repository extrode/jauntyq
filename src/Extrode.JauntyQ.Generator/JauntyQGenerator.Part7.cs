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

/// <summary>
/// Parsed schema snapshot state. Rebuilt only when the snapshot json changes;
/// otherwise every pipeline node shares the same cached instance, so the
/// default reference equality is exactly right for incremental caching.
/// </summary>
internal sealed class SchemaState
{
    public DatabaseSchema? Schema { get; }
    public bool ParseFailed { get; }

    /// <summary>
    /// JNT0001 text when <see cref="Load"/> itself threw, else null. Distinct from
    /// <see cref="ParseFailed"/>, which is the expected outcome of a malformed
    /// snapshot and already has JNT6001 to say so: this is an unexpected throw out
    /// of migration simulation or DDL parsing, and without it that throw escapes
    /// into the driver and takes the whole generator with it.
    /// </summary>
    public string? InternalError { get; }

    /// <summary>JNT9001/JNT9002 from parsing and simulating pending migrations, and JNT9005 for a repeated migration file name.</summary>
    public ImmutableArray<DiagnosticInfo> MigrationDiagnostics { get; }

    /// <summary>
    /// Baseline→effective delta when pending migrations were applied, else null.
    /// Drives the build-time JNT9004 warning (RISKY, and BREAKING under a
    /// subquery "*"). Computed once here so every
    /// per-file node shares it (reference-cached with the rest of SchemaState).
    /// </summary>
    public SchemaDelta? MigrationDelta { get; }

    /// <summary>
    /// The scopes <c>jaunty.scope.json</c> declares that survived resolution
    /// against the effective schema (spec 021), or null when there is no scope
    /// file or no schema to resolve it against. Null, not empty, so a project
    /// without the file takes none of the scoped code paths.
    /// </summary>
    public IReadOnlyList<ScopeColumn>? Scopes { get; }

    /// <summary>JNT6004 for each scope entry that was dropped, or for a file that would not parse.</summary>
    public ImmutableArray<DiagnosticInfo> ScopeDiagnostics { get; }

    /// <summary>
    /// The state a throw out of <see cref="Load"/> degrades to: no schema, and the
    /// message that says why. ParseFailed is left false so JNT6001 does not also
    /// fire — one internal error reads better than an internal error plus a
    /// "run jaunty schema pull" that would not help.
    /// </summary>
    public static SchemaState Failed(string internalError) =>
        new SchemaState(null, parseFailed: false, internalError: internalError);

    private SchemaState(DatabaseSchema? schema, bool parseFailed,
        ImmutableArray<DiagnosticInfo> migrationDiagnostics = default,
        SchemaDelta? migrationDelta = null,
        string? internalError = null,
        IReadOnlyList<ScopeColumn>? scopes = null,
        ImmutableArray<DiagnosticInfo> scopeDiagnostics = default)
    {
        Scopes = scopes;
        ScopeDiagnostics = scopeDiagnostics.IsDefault ? ImmutableArray<DiagnosticInfo>.Empty : scopeDiagnostics;
        Schema = schema;
        ParseFailed = parseFailed;
        InternalError = internalError;
        MigrationDiagnostics = migrationDiagnostics.IsDefault
            ? ImmutableArray<DiagnosticInfo>.Empty
            : migrationDiagnostics;
        MigrationDelta = migrationDelta;
    }

    public static SchemaState Load(
        string? json,
        ImmutableArray<(string Path, string Text)> migrations,
        ImmutableArray<(string Name, string Text)> ddlFiles,
        string? dialectOverride,
        string? scopePath = null,
        string? scopeJson = null)
    {
        var migrationsByName = migrations.IsDefault
            ? default
            : ImmutableArray.CreateRange(migrations, static m => (Name: System.IO.Path.GetFileName(m.Path), m.Text));
        var state = LoadSchema(json, migrationsByName, ddlFiles, dialectOverride);

        // Migrations order and track by bare file name, so the same name in two
        // subfolders has no defined order. Paths are sorted so the message is
        // the same whatever order AdditionalFiles arrive in.
        if (!migrations.IsDefaultOrEmpty)
        {
            var paths = new List<string>(migrations.Length);
            foreach (var m in migrations)
                paths.Add(m.Path);
            paths.Sort(StringComparer.Ordinal);
            var duplicates = MigrationFileNames.FindDuplicates(paths);
            if (duplicates.Count > 0)
            {
                var withDuplicates = ImmutableArray.CreateBuilder<DiagnosticInfo>();
                foreach (var (name, first, second) in duplicates)
                    withDuplicates.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT9005,
                        $"Migration file name '{name}' is used by both '{first}' and '{second}'; names must be unique across subdirectories of db/migrations."));
                withDuplicates.AddRange(state.MigrationDiagnostics);
                state = new SchemaState(state.Schema, state.ParseFailed, withDuplicates.ToImmutable(), state.MigrationDelta,
                    state.InternalError);
            }
        }
        if (scopeJson == null || state.Schema == null)
            return state;

        var problems = new List<string>();
        List<ScopeColumn> scopes = new List<ScopeColumn>();
        string? unusable = null;
        try
        {
            var file = ScopeLoader.Load(scopeJson);
            if (file.Scopes.Count == 0)
                unusable = $"Scope file '{scopePath}' declares no entries under \"scopes\". Every table is unscoped until it is fixed.";
            else
                scopes = ScopeResolver.Resolve(file, state.Schema, problems);
        }
        catch (System.Text.Json.JsonException ex)
        {
            unusable = $"Scope file '{scopePath}' could not be read ({ex.Message}). Every table is unscoped until it is fixed.";
        }

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>(problems.Count + 1);
        if (unusable != null)
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT6005, $"{unusable} ({scopePath})"));
        foreach (var problem in problems)
            diagnostics.Add(DiagnosticInfo.From(JauntyDiagnostics.JNT6004, $"{problem} ({scopePath})"));

        return new SchemaState(state.Schema, state.ParseFailed, state.MigrationDiagnostics, state.MigrationDelta,
            state.InternalError, scopes, diagnostics.ToImmutable());
    }

    private static SchemaState LoadSchema(
        string? json,
        ImmutableArray<(string Name, string Text)> migrations,
        ImmutableArray<(string Name, string Text)> ddlFiles,
        string? dialectOverride)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            // A JSON snapshot is authoritative. db/ddl/*.sql files, if any, are
            // deliberately NOT consulted here (no merge, no diagnostic): DDL is
            // the ALTERNATIVE base-schema source used only when no snapshot has
            // been pulled, so the snapshot wins outright when it exists.
            DatabaseSchema snapshot;
            try
            {
                snapshot = SchemaLoader.Load(json!);
            }
            catch
            {
                return new SchemaState(null, parseFailed: true);
            }

            if (migrations.IsDefaultOrEmpty)
                return new SchemaState(snapshot, parseFailed: false);

            // Pending migrations are applied to a clone of the snapshot in
            // filename order; the generator validates and emits against the
            // post-migration world, so a breaking migration fails this build
            // instead of the deploy.
            var snapshotDiagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            var createdTables = new System.Collections.Generic.HashSet<string>();
            var effectiveFromJson = ApplyMigrations(snapshot, migrations, snapshotDiagnostics, createdTables);
            // SchemaSimulator.Apply works on a clone, so `snapshot` is still the
            // pre-migration baseline for the impact delta.
            var jsonDelta = StructuralSchemaDiff.Compute(snapshot, effectiveFromJson, createdTables);
            return new SchemaState(effectiveFromJson, parseFailed: false,
                snapshotDiagnostics.ToImmutable(), jsonDelta);
        }

        // No JSON snapshot. If db/ddl/*.sql files exist, they DEFINE the base
        // schema (DDL-as-schema-source mode); otherwise there is no schema.
        if (ddlFiles.IsDefaultOrEmpty)
            return new SchemaState(null, parseFailed: false);

        // DDL mode needs an explicit dialect: with no snapshot there is nothing
        // to infer it from. An unknown/empty dialect is a hard error (JNT9003)
        // and yields Schema: null so the pipeline degrades exactly as the
        // no-schema case does; the aggregate step still reports the diagnostic.
        //
        // KNOWN LIMITATION: the MigrationParser does not populate
        // TableSchema.Indexes — inline UNIQUE column constraints and
        // standalone CREATE [UNIQUE] INDEX statements are dropped (classified
        // Ignored). So tables DEFINED in DDL/migration files have correct
        // PK/identity/column-type metadata but NO secondary unique-index
        // metadata: JNT8004 and the Upsert alternate-key resolution only ever
        // see the PK for such tables. Snapshot-sourced tables are unaffected —
        // SchemaSimulator.Clone carries Indexes, Procedures and Sequences
        // through migration simulation.
        if (string.IsNullOrEmpty(dialectOverride) || !DialectMapper.IsKnownDialect(dialectOverride!))
        {
            var diag = ImmutableArray.Create(DiagnosticInfo.From(JauntyDiagnostics.JNT9003,
                "db/ddl/*.sql schema source found but no valid dialect is set. With no JSON snapshot there is " +
                "nothing to infer the dialect from; declare it in the consuming project's .csproj, e.g. " +
                "<JauntyQDialect>sqlserver</JauntyQDialect> (or postgres, mysql, sqlite)."));
            return new SchemaState(null, parseFailed: false, diag);
        }

        // Build the base schema by simulating the ddl files onto an empty
        // database of the declared dialect, then apply any db/migrations/*.sql
        // on top of that base exactly as they apply on top of a JSON snapshot.
        var baseSchema = new DatabaseSchema { Dialect = dialectOverride! };
        var ddlDiagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var ddlBuilt = ApplyMigrations(baseSchema, ddlFiles, ddlDiagnostics);
        var migrationCreated = new System.Collections.Generic.HashSet<string>();
        var effective = migrations.IsDefaultOrEmpty
            ? ddlBuilt
            : ApplyMigrations(ddlBuilt, migrations, ddlDiagnostics, migrationCreated);

        // Impact delta only when migrations were applied on top of the DDL base.
        var ddlDelta = migrations.IsDefaultOrEmpty
            ? null
            : StructuralSchemaDiff.Compute(ddlBuilt, effective, migrationCreated);

        return new SchemaState(effective, parseFailed: false, ddlDiagnostics.ToImmutable(), ddlDelta);
    }

    /// <summary>
    /// Parses each file (filename-sorted for determinism) and simulates its
    /// statements onto a clone of <paramref name="baseSchema"/>, appending any
    /// JNT9001/JNT9002 findings to <paramref name="diagnostics"/>. Shared by
    /// the JSON-snapshot path (migrations on a pulled snapshot) and the DDL path
    /// (ddl files on an empty schema, then migrations on the ddl-built schema).
    /// </summary>
    private static DatabaseSchema ApplyMigrations(
        DatabaseSchema baseSchema,
        ImmutableArray<(string Name, string Text)> files,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        System.Collections.Generic.ICollection<string>? createdTables = null)
    {
        var ordered = new System.Collections.Generic.List<(string Name, string Text)>(files);
        ordered.Sort(static (a, b) => MigrationOrder.Compare(a.Name, b.Name));

        var parsed = new System.Collections.Generic.List<(string FileName, System.Collections.Generic.List<MigrationStatement> Statements)>();
        foreach (var file in ordered)
            parsed.Add((file.Name, MigrationParser.Parse(file.Text, baseSchema.Dialect)));

        var diags = new System.Collections.Generic.List<AnalysisDiagnostic>();
        var effective = SchemaSimulator.Apply(baseSchema, parsed, diags, createdTables);

        foreach (var d in diags)
            diagnostics.Add(DiagnosticInfo.From(MigrationDescriptor(d.Code), d.Message));

        return effective;
    }

    /// <summary>
    /// Maps a Roslyn-free <see cref="AnalysisDiagnostic"/> code from the shared
    /// migration simulator back to its Roslyn <c>DiagnosticDescriptor</c>. The
    /// simulator only emits JNT9001 (unmodeled statement) and JNT9002 (invalid
    /// operation); anything else falls back to JNT9002.
    /// </summary>
    private static DiagnosticDescriptor MigrationDescriptor(string code) => code switch
    {
        "JNT9001" => JauntyDiagnostics.JNT9001,
        _ => JauntyDiagnostics.JNT9002,
    };
}

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Extrode.JauntyQ.SqlParser.Tokens;

namespace Extrode.JauntyQ.Generator;

public partial class JauntyQGenerator : IIncrementalGenerator
{

    private static void RecordSyntheticWrite(
        System.Collections.Generic.Dictionary<string, (string Entity, bool Insert, bool Update, bool Delete, bool Upsert)> map,
        string tableName, string entityName, string method)
    {
        map.TryGetValue(tableName, out var info);
        info.Entity = entityName;
        switch (method)
        {
            case "Insert": info.Insert = true; break;
            case "Update": info.Update = true; break;
            case "Delete": info.Delete = true; break;
            case "Upsert": info.Upsert = true; break;
        }
        map[tableName] = info;
    }

    /// <summary>
    /// A query returns the canonical per-table POCO when it selects exactly
    /// the table's full column set, in table order, from a single table,
    /// with no custom result shaping directives.
    /// </summary>
    private static string? ResolveCanonicalRowType(
        QueryModel queryModel,
        ProjectionModel projection,
        DatabaseSchema schema,
        Directives.DirectiveModel directives)
    {
        if (directives.ResultTypeName != null || directives.InlineColumns != null || directives.ResultIsVoid)
            return null;
        if (queryModel.Tables.Count != 1)
            return null;
        if (!SchemaLookup.TryGetTable(schema, queryModel.Tables[0].TableName, out var resolvedTableSchema))
            return null;
        var tableSchema = resolvedTableSchema!;
        if (projection.Columns.Count != tableSchema.Columns.Count)
            return null;

        // AUD-R64-01 (fix 2): a table whose columns collide under
        // DialectMapper.ToPascalCase (JNT2011) has no safely-emittable
        // shared row type at all -- routing a full-row query to it here
        // would leave that query's own generated source referencing a type
        // JauntyQGenerator's row-POCO emission loop (Part4.cs) will not
        // emit. Fall through to this query's own per-projection type
        // instead, which the pre-existing JNT3009 duplicate-result-column
        // check (Part2.cs) already guards independently.
        if (FindDuplicateColumnPropertyName(tableSchema.Columns.Values) != null)
            return null;

        int i = 0;
        foreach (var col in tableSchema.Columns.Values)
        {
            // SourceName is never empty here: every ProjectionBuilder path
            // sets it from the schema column, the column reference, or the
            // expression's alias, the same alias its Name is derived from.
            var proj = projection.Columns[i++];
            if (proj.IsExpression)
                return null;
            if (!string.Equals(proj.SourceName, col.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            string expectedType = DialectMapper.MapColumnToCSharp(col, schema.Dialect, schema);
            if (!string.Equals(proj.Type, expectedType, StringComparison.Ordinal))
                return null;
        }

        return Inflector.RowTypeName(DialectMapper.ToPascalCase(tableSchema.Name));
    }

    internal enum SqlFileKind
    {
        Query,
        Migration,
        Ddl
    }

    /// <summary>
    /// Classifies a SQL file as a query, a migration or a baseline DDL file by
    /// its folder names. Convention: db/ddl/*.sql defines the base schema
    /// (applied in filename order when no JSON snapshot is present), while
    /// db/migrations/*.sql is incremental change on top of that baseline or
    /// snapshot. Keep query entity folders away from both names.
    ///
    /// Only folder names count, never the file name, and the matching folder
    /// nearest the file wins (db/migrations/ddl/x.sql is DDL). With the
    /// project folder known (build_property.ProjectDir), only folders below it
    /// count, so a checkout under an ancestor named "migrations" or "ddl" stays
    /// a query project; a file outside the project folder is judged by its
    /// immediate parent folder alone. Without a project folder every folder in
    /// the path counts.
    /// </summary>
    internal static SqlFileKind ClassifySqlPath(string path, string? projectDir)
    {
        string normPath = path.Replace('\\', '/');
        int lastSlash = normPath.LastIndexOf('/');
        if (lastSlash <= 0)
            return SqlFileKind.Query;

        string dirPart = normPath.Substring(0, lastSlash);

        if (!string.IsNullOrWhiteSpace(projectDir))
        {
            string normProj = projectDir!.Replace('\\', '/');
            if (!normProj.EndsWith("/", StringComparison.Ordinal))
                normProj += "/";

            if (normPath.StartsWith(normProj, StringComparison.OrdinalIgnoreCase))
            {
                string rem = normPath.Substring(normProj.Length);
                int remLastSlash = rem.LastIndexOf('/');
                if (remLastSlash <= 0)
                    return SqlFileKind.Query;
                string remDirs = rem.Substring(0, remLastSlash);
                return ScanNearestMatch(remDirs.Split('/'));
            }

            int parentSlash = dirPart.LastIndexOf('/');
            string immediateParent = parentSlash >= 0 ? dirPart.Substring(parentSlash + 1) : dirPart;
            return MatchSegment(immediateParent);
        }

        return ScanNearestMatch(dirPart.Split('/'));
    }

    private static SqlFileKind ScanNearestMatch(string[] segments)
    {
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            var kind = MatchSegment(segments[i]);
            if (kind != SqlFileKind.Query)
                return kind;
        }
        return SqlFileKind.Query;
    }

    private static SqlFileKind MatchSegment(string segment)
    {
        if (string.Equals(segment, "migrations", StringComparison.OrdinalIgnoreCase))
            return SqlFileKind.Migration;
        if (string.Equals(segment, "ddl", StringComparison.OrdinalIgnoreCase))
            return SqlFileKind.Ddl;
        return SqlFileKind.Query;
    }

    /// <summary>
    /// Extracts the entity name from a SQL file path by comparing to the common directory prefix.
    /// Files directly in the root SQL folder get entity name "Queries" (catch-all).
    /// Files in a subfolder get the subfolder name as entity name.
    ///
    /// Thin forwarding wrapper (audit round 61) over the canonical algorithm in
    /// <see cref="Extrode.JauntyQ.Analysis.EntityNameResolver.ExtractEntityName"/>, which
    /// Extrode.JauntyQ.Cli's ImpactCommand/UsageManifestBuilder now call directly instead
    /// of maintaining their own copy. Kept here, rather than deleted, so
    /// InternalCachingTypeTests.cs's AUD-R31-01 regression test (which calls this
    /// method by this exact name) stays unedited.
    /// </summary>
    internal static string ExtractEntityName(string filePath, string commonPrefix)
        => Extrode.JauntyQ.Analysis.EntityNameResolver.ExtractEntityName(filePath, commonPrefix);

    internal static string ComputeCommonDirectoryPrefix(ImmutableArray<AdditionalText> files)
    {
        if (files.IsEmpty)
            return "";
        var paths = ImmutableArray.CreateBuilder<string>(files.Length);
        foreach (var file in files)
            paths.Add(file.Path);
        return ComputeCommonDirectoryPrefix(paths.MoveToImmutable());
    }

}

using Extrode.JauntyQ.Schema;

namespace Extrode.JauntyQ.Generator;

/// <summary>
/// Case-insensitive lookup of tables/columns in a schema snapshot. Table and
/// alias names as written in a .sql file (and alias resolution elsewhere in
/// this pipeline, e.g. CodeEmitter's ResolveAlias) are matched case-insensitively,
/// but <see cref="DatabaseSchema.Tables"/> and <see cref="TableSchema.Columns"/>
/// are plain (ordinal, case-sensitive) dictionaries keyed by whatever casing the
/// snapshot was pulled with -- so a direct TryGetValue silently misses whenever
/// the .sql file's casing differs from the live database's. Falls back to a
/// linear case-insensitive scan only when the fast-path exact lookup misses,
/// mirroring the same pattern already used for stored-procedure resolution
/// (see JauntyQGenerator.Part3.TryResolveProcedure). When multiple case-variants
/// exist, the all-lowercase key wins over dictionary order because PostgreSQL
/// folds unquoted identifiers to lowercase.
/// </summary>
internal static class SchemaLookup
{
    public static bool TryGetTable(DatabaseSchema schema, string name, out TableSchema? table)
    {
        if (schema.Tables.TryGetValue(name, out table))
            return true;
        string lower = name.ToLowerInvariant();
        TableSchema? first = null;
        foreach (var kvp in schema.Tables)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(kvp.Key, lower, StringComparison.Ordinal))
                {
                    table = kvp.Value;
                    return true;
                }
                first ??= kvp.Value;
            }
        }
        if (first != null)
        {
            table = first;
            return true;
        }
        table = null;
        return false;
    }

    public static bool ContainsTable(DatabaseSchema schema, string name) =>
        TryGetTable(schema, name, out _);

    public static bool TryGetColumn(TableSchema table, string name, out ColumnSchema? column)
    {
        if (table.Columns.TryGetValue(name, out column))
            return true;
        string lower = name.ToLowerInvariant();
        ColumnSchema? first = null;
        foreach (var kvp in table.Columns)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(kvp.Key, lower, StringComparison.Ordinal))
                {
                    column = kvp.Value;
                    return true;
                }
                first ??= kvp.Value;
            }
        }
        if (first != null)
        {
            column = first;
            return true;
        }
        column = null;
        return false;
    }

    public static bool ContainsColumn(TableSchema table, string name) =>
        TryGetColumn(table, name, out _);
}

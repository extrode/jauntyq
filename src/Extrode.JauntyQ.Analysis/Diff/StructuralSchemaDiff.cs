using Extrode.JauntyQ.Schema;

namespace Extrode.JauntyQ.Analysis.Diff;

/// <summary>
/// Computes a name-based <see cref="SchemaDelta"/> between the pre-migration
/// baseline and the post-migration effective schema (the output of
/// <c>SchemaSimulator.Apply</c>). Composes the existing schema model — it is a
/// field-by-field structural comparison, not a new diffing engine. Tables and
/// columns are matched by name (case-insensitive); ordinal/position changes are
/// intentionally ignored here because a query references columns by name, not by
/// position (positional drift is the separate concern of <c>schema verify</c>).
/// </summary>
public static class StructuralSchemaDiff
{
    public static SchemaDelta Compute(DatabaseSchema baseline, DatabaseSchema effective)
    {
        var addedTables = new List<string>();
        var removedTables = new List<string>();
        var modifiedTables = new List<TableDelta>();

        foreach (var table in baseline.Tables.Values)
        {
            // Matched case-insensitively, as the doc above promises: the
            // simulator re-adds a dropped-and-recreated table under the
            // migration's spelling, so an ordinal lookup reported
            // 'Customers' removed and 'customers' added for what is one table.
            var after = FindTable(effective, table.Name);
            if (after == null)
            {
                removedTables.Add(table.Name);
                continue;
            }

            var delta = CompareTable(table, after, baseline, effective);
            if (delta != null)
                modifiedTables.Add(delta);
        }

        foreach (var table in effective.Tables.Values)
        {
            if (FindTable(baseline, table.Name) == null)
                addedTables.Add(table.Name);
        }

        return new SchemaDelta(addedTables, removedTables, modifiedTables);
    }

    private static TableDelta? CompareTable(TableSchema baseline, TableSchema effective, DatabaseSchema baselineSchema, DatabaseSchema effectiveSchema)
    {
        var added = new List<string>();
        var removed = new List<string>();
        var modified = new List<ColumnChange>();

        var effectiveByName = ByName(effective.Columns.Values);
        var baselineByName = ByName(baseline.Columns.Values);

        foreach (var col in baseline.Columns.Values)
        {
            if (!TryFindColumn(effectiveByName, col.Name, out var after))
            {
                removed.Add(col.Name);
                continue;
            }

            var kinds = DiffColumn(col, after, baselineSchema, effectiveSchema);
            if (kinds.Count > 0)
                modified.Add(new ColumnChange(col.Name, col, after, kinds));
        }

        foreach (var col in effective.Columns.Values)
        {
            if (!TryFindColumn(baselineByName, col.Name, out _))
                added.Add(col.Name);
        }

        if (added.Count == 0 && removed.Count == 0 && modified.Count == 0)
            return null;

        return new TableDelta(effective.Name, added, removed, modified);
    }

    private static List<ColumnChangeKind> DiffColumn(ColumnSchema before, ColumnSchema after, DatabaseSchema baselineSchema, DatabaseSchema effectiveSchema)
    {
        var kinds = new List<ColumnChangeKind>();
        if (!string.Equals(before.DbType, after.DbType, StringComparison.OrdinalIgnoreCase))
            kinds.Add(ColumnChangeKind.Type);
        if (before.IsNullable != after.IsNullable)
            kinds.Add(ColumnChangeKind.Nullability);
        if (before.MaxLength != after.MaxLength)
            kinds.Add(ColumnChangeKind.MaxLength);
        if (before.Precision != after.Precision || before.Scale != after.Scale)
            kinds.Add(ColumnChangeKind.PrecisionScale);
        if (before.IsUnicode != after.IsUnicode)
            kinds.Add(ColumnChangeKind.Unicode);
        if (before.IsPrimaryKey != after.IsPrimaryKey)
            kinds.Add(ColumnChangeKind.PrimaryKey);
        if (before.IsIdentity != after.IsIdentity)
            kinds.Add(ColumnChangeKind.Identity);
        if (before.IsRowVersion != after.IsRowVersion)
            kinds.Add(ColumnChangeKind.RowVersion);
        // Previously undiffed: a migration that turns a plain column
        // computed/generated (or vice versa) produced zero delta here, so a
        // query writing to that column via INSERT/UPDATE was classified Safe
        // by ImpactClassifier instead of Risky, even though the write will
        // be rejected by the database once the column is generated.
        if (before.IsComputed != after.IsComputed)
            kinds.Add(ColumnChangeKind.Computed);
        // The column's generated C# enum type: which enum it maps to, and
        // that enum's members. A MySQL MODIFY that drops a member keeps
        // DbType "enum" and every facet above, so without this the delta was
        // empty and a query reading a removed value was classified Safe.
        if (!string.Equals(before.EnumName, after.EnumName, StringComparison.OrdinalIgnoreCase) ||
            !SameMembers(EnumValues(baselineSchema, before.EnumName), EnumValues(effectiveSchema, after.EnumName)))
            kinds.Add(ColumnChangeKind.Enum);
        return kinds;
    }

    private static List<string>? EnumValues(DatabaseSchema schema, string? enumName)
    {
        if (enumName == null || !schema.Enums.TryGetValue(enumName, out var e))
            return null;
        var values = new List<string>(e.Members.Count);
        foreach (var m in e.Members)
            values.Add(m.Value);
        return values;
    }

    private static bool SameMembers(List<string>? a, List<string>? b)
    {
        if (a == null || b == null)
            return a == b;
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static TableSchema? FindTable(DatabaseSchema schema, string name)
    {
        if (schema.Tables.TryGetValue(name, out var exact))
            return exact;
        foreach (var table in schema.Tables.Values)
        {
            if (string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase))
                return table;
        }
        return null;
    }

    private static Dictionary<string, ColumnSchema> ByName(IEnumerable<ColumnSchema> columns)
    {
        var map = new Dictionary<string, ColumnSchema>(StringComparer.Ordinal);
        foreach (var c in columns)
            map[c.Name] = c;
        return map;
    }

    private static bool TryFindColumn(Dictionary<string, ColumnSchema> map, string name, out ColumnSchema column)
    {
        if (map.TryGetValue(name, out column!))
            return true;
        foreach (var c in map.Values)
        {
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                column = c;
                return true;
            }
        }
        return false;
    }
}

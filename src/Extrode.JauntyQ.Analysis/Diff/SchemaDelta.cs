using Extrode.JauntyQ.Schema;

namespace Extrode.JauntyQ.Analysis.Diff;

/// <summary>
/// The kind of change a migration made to a column that still exists in the
/// effective schema. Drives the RISKY reason text and, for the generator, the
/// JNT9004 message.
/// </summary>
public enum ColumnChangeKind
{
    Type,
    Nullability,
    MaxLength,
    PrecisionScale,
    Unicode,
    PrimaryKey,
    Identity,
    RowVersion,
    Computed,

    /// <summary>The column maps to a different generated enum, or its enum's
    /// members (values or order) changed.</summary>
    Enum
}

/// <summary>
/// One column that exists in both the baseline and the effective schema but
/// changed. <see cref="Baseline"/>/<see cref="Effective"/> carry the before/after
/// facets so callers can render precise reason text ("varchar(100) → varchar(50)").
/// </summary>
public sealed class ColumnChange
{
    public string Column { get; }
    public IReadOnlyList<ColumnChangeKind> Kinds { get; }
    public ColumnSchema Baseline { get; }
    public ColumnSchema Effective { get; }

    public ColumnChange(string column, ColumnSchema baseline, ColumnSchema effective, IReadOnlyList<ColumnChangeKind> kinds)
    {
        Column = column;
        Baseline = baseline;
        Effective = effective;
        Kinds = kinds;
    }
}

/// <summary>The kind of change a migration made to one of a table's indexes.</summary>
public enum IndexChangeKind
{
    Added,
    Removed,

    /// <summary>The index exists on both sides but became, or stopped being, unique.</summary>
    Uniqueness
}

/// <summary>One unique index of a surviving table that was added or removed, or an index that changed uniqueness.</summary>
public sealed class IndexChange
{
    public string Index { get; }
    public IndexChangeKind Kind { get; }

    public IndexChange(string index, IndexChangeKind kind)
    {
        Index = index;
        Kind = kind;
    }
}

/// <summary>One table's added / removed / modified columns (compared by name),
/// and its changed indexes.</summary>
public sealed class TableDelta
{
    public string Table { get; }
    public IReadOnlyList<string> AddedColumns { get; }
    public IReadOnlyList<string> RemovedColumns { get; }
    public IReadOnlyList<ColumnChange> ModifiedColumns { get; }
    public IReadOnlyList<IndexChange> IndexChanges { get; }

    /// <summary>Exact names of the table's columns in the effective schema.</summary>
    internal HashSet<string> EffectiveColumns { get; }

    public TableDelta(string table, IReadOnlyList<string> added, IReadOnlyList<string> removed, IReadOnlyList<ColumnChange> modified,
        IReadOnlyList<IndexChange>? indexChanges = null, IEnumerable<string>? effectiveColumns = null)
    {
        Table = table;
        AddedColumns = added;
        RemovedColumns = removed;
        ModifiedColumns = modified;
        IndexChanges = indexChanges ?? Array.Empty<IndexChange>();
        EffectiveColumns = new HashSet<string>(effectiveColumns ?? Array.Empty<string>(), StringComparer.Ordinal);
    }
}

/// <summary>
/// A name-based baseline→effective schema difference produced by
/// <see cref="StructuralSchemaDiff"/>. Impact classification is fundamentally a
/// query's referenced objects intersected with this delta, so it exposes O(1)
/// lookups (<see cref="IsTableRemoved"/>, <see cref="IsColumnRemoved"/>,
/// <see cref="FindColumnChange"/>) in addition to the enumerable collections.
/// Name matching is exact first, then case-insensitive, except that a name the
/// effective schema still holds exactly is never matched to a case-only
/// sibling: after <c>DROP TABLE "Orders"</c> a surviving <c>orders</c> is not removed.
/// </summary>
public sealed class SchemaDelta
{
    public IReadOnlyList<string> AddedTables { get; }
    public IReadOnlyList<string> RemovedTables { get; }
    public IReadOnlyList<TableDelta> ModifiedTables { get; }

    private readonly HashSet<string> _removedTables;
    private readonly HashSet<string> _effectiveTables;

    public SchemaDelta(
        IReadOnlyList<string> addedTables,
        IReadOnlyList<string> removedTables,
        IReadOnlyList<TableDelta> modifiedTables,
        IEnumerable<string>? effectiveTables = null)
    {
        AddedTables = addedTables;
        RemovedTables = removedTables;
        ModifiedTables = modifiedTables;

        _removedTables = new HashSet<string>(removedTables, StringComparer.OrdinalIgnoreCase);
        _effectiveTables = new HashSet<string>(effectiveTables ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    /// <summary>True when the migration set changed nothing.</summary>
    public bool IsEmpty =>
        AddedTables.Count == 0 && RemovedTables.Count == 0 && ModifiedTables.Count == 0;

    /// <summary>True when the table was dropped by the migration set.</summary>
    public bool IsTableRemoved(string table) =>
        !_effectiveTables.Contains(table) && _removedTables.Contains(table);

    /// <summary>True when the column was dropped (its table survives but the column doesn't).</summary>
    public bool IsColumnRemoved(string table, string column)
    {
        var t = FindTableDelta(table);
        return t != null && Find(t.RemovedColumns, c => c, column, t.EffectiveColumns) != null;
    }

    /// <summary>The change for a still-present modified column, or null if it was not modified.</summary>
    public ColumnChange? FindColumnChange(string table, string column)
    {
        var t = FindTableDelta(table);
        return t == null ? null : Find(t.ModifiedColumns, c => c.Column, column, t.EffectiveColumns);
    }

    /// <summary>The index changes on a surviving table; empty if none.</summary>
    public IReadOnlyList<IndexChange> FindIndexChanges(string table) =>
        FindTableDelta(table)?.IndexChanges ?? Array.Empty<IndexChange>();

    /// <summary>The delta of a surviving modified table, matched as column lookups match it; null if unchanged.</summary>
    internal TableDelta? FindTableDelta(string table) =>
        Find(ModifiedTables, t => t.Table, table, _effectiveTables);

    /// <summary>The exact match, else a case-insensitive one unless
    /// <paramref name="name"/> is itself an exact surviving name, in which case
    /// a case-insensitive hit is its sibling, not it.</summary>
    private static T? Find<T>(IEnumerable<T> items, Func<T, string> nameOf, string name, HashSet<string> surviving) where T : class
    {
        T? folded = null;
        foreach (var item in items)
        {
            if (string.Equals(nameOf(item), name, StringComparison.Ordinal))
                return item;
            if (folded == null && string.Equals(nameOf(item), name, StringComparison.OrdinalIgnoreCase))
                folded = item;
        }
        return surviving.Contains(name) ? null : folded;
    }
}

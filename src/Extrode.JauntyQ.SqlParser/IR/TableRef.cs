namespace Extrode.JauntyQ.SqlParser.IR;

public enum JoinKind
{
    /// <summary>The first FROM table, or an INNER/CROSS JOIN: a matched row
    /// requires this table's columns to be present.</summary>
    None,

    /// <summary>LEFT [OUTER] JOIN: this table's columns are NULL on the
    /// projected row whenever no match exists.</summary>
    Left,

    /// <summary>RIGHT [OUTER] JOIN: every table already in the FROM/JOIN
    /// chain becomes optional instead of this one.</summary>
    Right,

    /// <summary>FULL [OUTER] JOIN: both this table and everything already in
    /// the FROM/JOIN chain are optional.</summary>
    Full
}

public class TableRef
{
    public string TableName { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;

    /// <summary>How this table entered the FROM/JOIN chain. Drives whether
    /// its columns must project as nullable regardless of the schema's own
    /// NOT NULL constraint — see ProjectionBuilder's join-nullability pass.</summary>
    public JoinKind Join { get; set; } = JoinKind.None;

    /// <summary>
    /// This join's ON clause split into top-level AND-conjuncts, the same shape
    /// as <see cref="QueryModel.PredicateAtoms"/>. Empty for the first FROM
    /// table, a comma-joined table, and a USING join. Read by the scope check
    /// (spec 021): a table on the nullable side of an outer join can only be
    /// filtered in its own ON clause.
    /// </summary>
    public List<PredicateAtom> OnAtoms { get; } = new();

    /// <summary>
    /// The columns this join named in <c>USING (...)</c>. Each is merged with
    /// the same-named column of the preceding table into one output column,
    /// so an unqualified reference to it is not ambiguous.
    /// </summary>
    public List<string> UsingColumns { get; } = new();

    /// <summary>
    /// True when this table entered through <c>NATURAL [LEFT|RIGHT|FULL]
    /// JOIN</c>: an implicit USING over every column it shares with the
    /// tables before it. The parser has no schema to list those columns, so
    /// <see cref="UsingColumns"/> stays empty and a schema-aware consumer
    /// applies the merge.
    /// </summary>
    public bool Natural { get; set; }

    /// <summary>
    /// True when this table begins a FROM item: the first FROM table, a table
    /// after a top-level comma, or an UPDATE/DELETE target. A USING join's
    /// left tree stops here; <see cref="JoinKind.None"/> alone cannot tell
    /// this from an INNER JOIN.
    /// </summary>
    public bool StartsFromItem { get; set; }
}

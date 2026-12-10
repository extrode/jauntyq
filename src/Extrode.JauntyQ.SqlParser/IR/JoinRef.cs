namespace Extrode.JauntyQ.SqlParser.IR;

public class JoinRef
{
    public string LeftTable { get; set; } = string.Empty;
    public string LeftColumn { get; set; } = string.Empty;
    public string RightTable { get; set; } = string.Empty;
    public string RightColumn { get; set; } = string.Empty;

    /// <summary>
    /// For a <c>JOIN ... USING (col)</c> pair: the key (alias, else table
    /// name) of every table before the joined one, nearest first. USING
    /// resolves against the whole left join tree, and without a schema the
    /// parser cannot tell which earlier table holds the column, so
    /// <see cref="LeftTable"/> starts as the nearest one and a schema-aware
    /// consumer picks the first candidate that has the column. Empty for an
    /// ON join.
    /// </summary>
    public List<string> UsingLeftCandidates { get; } = new();
}

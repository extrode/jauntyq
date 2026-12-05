using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Xunit;

namespace Extrode.JauntyQ.SqlParser.Tests;

public class OrderByNullsOrderingTests
{
    private static QueryModel ParseSql(string sql)
        => SqlParser.Parse(SqlTokenizer.Tokenize(sql), "Q");

    [Theory]
    [InlineData("select a.id from t a order by a.id nulls last")]
    [InlineData("select a.id from t a order by a.id nulls first")]
    [InlineData("select a.id from t a order by a.id desc nulls last")]
    [InlineData("select a.id from t a order by a.id asc nulls first")]
    public void NullsOrdering_IsAModifier_NotAnExpressionItem(string sql)
    {
        var item = Assert.Single(ParseSql(sql).OrderBy);
        Assert.Equal(OrderByItemKind.PlainColumn, item.Kind);
        Assert.Equal("id", item.BoundColumnName);
    }

    [Fact]
    public void NullsOrdering_OnSecondItem_KeepsBothItemsPlain()
    {
        var items = ParseSql("select a.id, a.n from t a order by a.id nulls last, a.n desc nulls first").OrderBy;
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(OrderByItemKind.PlainColumn, i.Kind));
    }

    [Fact]
    public void QuotedNulls_BeforeAnAlias_IsAColumnReference()
    {
        var col = Assert.Single(ParseSql("select x + \"nulls\" last from t a").Columns);
        Assert.Contains(col.ReferencedColumns, c => c.ColumnName == "nulls");
    }

    [Fact]
    public void QuotedNullsFirst_InOrderBy_IsNotAModifier()
    {
        var item = Assert.Single(ParseSql("select a.id from t a order by \"nulls\" \"first\"").OrderBy);
        Assert.Contains(item.ReferencedColumns, c => c.ColumnName == "nulls");
    }
}

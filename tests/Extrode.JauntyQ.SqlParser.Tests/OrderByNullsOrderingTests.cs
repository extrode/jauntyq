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

    private static bool IsNullsWord(string name) =>
        name.Equals("nulls", System.StringComparison.OrdinalIgnoreCase) ||
        name.Equals("first", System.StringComparison.OrdinalIgnoreCase) ||
        name.Equals("last", System.StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("select a.id from t a order by lower(a.name) nulls last")]
    [InlineData("select a.id from t a order by a.x + a.y desc nulls first")]
    public void NullsOrdering_AfterAnExpression_AddsNoPhantomColumns(string sql)
    {
        var item = Assert.Single(ParseSql(sql).OrderBy);
        Assert.Equal(OrderByItemKind.Expression, item.Kind);
        Assert.NotEmpty(item.ReferencedColumns);
        Assert.DoesNotContain(item.ReferencedColumns, r => IsNullsWord(r.ColumnName));
    }

    [Fact]
    public void NullsOrdering_InsideAWindowOrderBy_AddsNoPhantomColumns()
    {
        var item = Assert.Single(ParseSql(
            "select a.id from t a order by row_number() over (order by a.x nulls last)").OrderBy);

        Assert.DoesNotContain(item.ReferencedColumns, r => IsNullsWord(r.ColumnName));
        Assert.Contains(item.ReferencedColumns, r => r.ColumnName == "x");
    }

    [Fact]
    public void NullsOrdering_OnSecondItem_KeepsBothItemsPlain()
    {
        var items = ParseSql("select a.id, a.n from t a order by a.id nulls last, a.n desc nulls first").OrderBy;
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(OrderByItemKind.PlainColumn, i.Kind));
    }
}

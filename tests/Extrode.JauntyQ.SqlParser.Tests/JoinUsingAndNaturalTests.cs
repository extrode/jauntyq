using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Xunit;

namespace Extrode.JauntyQ.SqlParser.Tests;

[Trait("Category", "AuditRegression")]
public class JoinUsingAndNaturalTests
{
    private static QueryModel ParseSql(string sql)
        => SqlParser.Parse(SqlTokenizer.Tokenize(sql), "TestQuery");

    [Fact]
    public void AUsingJoin_ListsEveryEarlierTableAsALeftCandidate_NearestFirst()
    {
        var model = ParseSql(
            "select c.name, s.shipment_id from orders o join customers c on c.customer_id = o.customer_id join shipments s using (order_id)");

        var join = Assert.Single(model.Joins, j => j.RightTable == "s");
        Assert.Equal("c", join.LeftTable);
        Assert.Equal(new[] { "c", "o" }, join.UsingLeftCandidates);
    }

    [Fact]
    public void AUsingJoinWithoutAliases_ListsTableNamesAsCandidates()
    {
        var model = ParseSql("select 1 from orders join customers using (customer_id) join shipments using (order_id)");

        var join = Assert.Single(model.Joins, j => j.RightTable == "shipments");
        Assert.Equal(new[] { "customers", "orders" }, join.UsingLeftCandidates);
    }

    [Fact]
    public void AnOnJoin_HasNoUsingCandidates()
    {
        var model = ParseSql("select 1 from orders o join customers c on c.customer_id = o.customer_id");

        Assert.Empty(Assert.Single(model.Joins).UsingLeftCandidates);
    }

    [Theory]
    [InlineData("select customer_id from customers natural join orders")]
    [InlineData("select customer_id from customers c natural join orders o")]
    [InlineData("select customer_id from customers NATURAL LEFT OUTER JOIN orders")]
    [InlineData("select customer_id from customers c join regions r on r.id = c.region_id natural join orders")]
    public void ANaturalJoin_MarksTheJoinedTableNatural(string sql)
    {
        var model = ParseSql(sql);

        var orders = Assert.Single(model.Tables, t => t.TableName == "orders");
        Assert.True(orders.Natural);
        Assert.All(model.Tables, t => Assert.Equal(t.TableName == "orders", t.Natural));
    }

    [Fact]
    public void APlainJoin_IsNotNatural()
    {
        var model = ParseSql("select 1 from customers c join orders o on o.customer_id = c.customer_id");

        Assert.All(model.Tables, t => Assert.False(t.Natural));
    }

    [Fact]
    public void AUsingJoin_StopsItsCandidatesAtTheTableThatBeganItsFromItem()
    {
        var model = ParseSql("select b.x from a, c join b using (cid)");

        Assert.Equal(new[] { "c" }, Assert.Single(model.Joins).UsingLeftCandidates);
    }
}

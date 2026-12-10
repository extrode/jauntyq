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
}

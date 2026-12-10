using Extrode.JauntyQ.Generator;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

[Trait("Category", "AuditRegression")]
public class JoinUsingAndNaturalValidatorTests
{
    private static TableSchema Table(string name, params string[] columns)
    {
        var cols = new Dictionary<string, ColumnSchema>();
        foreach (var c in columns)
            cols[c] = new ColumnSchema { Name = c, DbType = "int", IsNullable = false };
        return new TableSchema { Name = name, Columns = cols };
    }

    private static DatabaseSchema Schema() => new()
    {
        Tables = new Dictionary<string, TableSchema>
        {
            ["orders"] = Table("orders", "order_id", "customer_id"),
            ["customers"] = Table("customers", "customer_id", "name"),
            ["shipments"] = Table("shipments", "shipment_id", "order_id")
        }
    };

    private static QueryModel ParseSql(string sql)
        => SqlParser.SqlParser.Parse(SqlTokenizer.Tokenize(sql), "TestQuery");

    [Fact]
    public void AUsingColumnFromAnEarlierTable_IsNotReportedMissing()
    {
        var query = ParseSql(@"
select c.name, s.shipment_id from orders o
join customers c on c.customer_id = o.customer_id
join shipments s using (order_id)");

        var errors = QueryValidator.Validate(query, Schema());

        Assert.Empty(errors);
    }

    [Fact]
    public void AUsingColumnFromAnEarlierTable_PairsWithThatTable()
    {
        var query = ParseSql(@"
select c.name, s.shipment_id from orders o
join customers c on c.customer_id = o.customer_id
join shipments s using (order_id)");

        QueryValidator.Validate(query, Schema());

        var join = Assert.Single(query.Joins, j => j.RightTable == "s");
        Assert.Equal("o", join.LeftTable);
    }

    [Fact]
    public void AUsingColumnNoEarlierTableHas_IsStillReportedMissing()
    {
        var query = ParseSql(@"
select s.shipment_id from orders o
join customers c on c.customer_id = o.customer_id
join shipments s using (shipment_id)");

        var errors = QueryValidator.Validate(query, Schema());

        Assert.Contains(errors, e => e.Code == "JNT2002" && e.Message.Contains("shipment_id") && e.Message.Contains("customers"));
    }

    [Fact]
    public void AnUnqualifiedNaturalJoinColumn_IsNotAmbiguous()
    {
        var query = ParseSql("select customer_id, name from customers natural join orders");

        var errors = QueryValidator.Validate(query, Schema());

        Assert.Empty(errors);
    }

    [Fact]
    public void AnUnqualifiedColumnSharedAcrossAnOnJoin_IsStillAmbiguous()
    {
        var query = ParseSql("select customer_id, name from customers c join orders o on o.customer_id = c.customer_id");

        var errors = QueryValidator.Validate(query, Schema());

        Assert.Contains(errors, e => e.Code == "JNT2003" && e.Message.Contains("customer_id"));
    }

    [Fact]
    public void ANaturalJoinOfTwoTables_IsNotACartesianProduct()
    {
        var query = ParseSql("select c.name, o.order_id from customers c natural join orders o");

        var errors = QueryValidator.Validate(query, Schema());

        Assert.DoesNotContain(errors, e => e.Code == "JNT8001");
    }

    private static DatabaseSchema CommaSchema() => new()
    {
        Tables = new Dictionary<string, TableSchema>
        {
            ["a"] = Table("a", "id", "cid"),
            ["c"] = Table("c", "id"),
            ["b"] = Table("b", "cid", "x")
        }
    };

    [Fact]
    public void AUsingColumnOnlyInAnEarlierCommaItem_IsReportedMissing()
    {
        var query = ParseSql("select b.x from a, c join b using (cid)");

        var errors = QueryValidator.Validate(query, CommaSchema());

        Assert.Contains(errors, e => e.Code == "JNT2002" && e.Message.Contains("'cid'") && e.Message.Contains("'c'"));
        Assert.Equal("c", Assert.Single(query.Joins).LeftTable);
    }

    [Fact]
    public void AUsingColumnFromAnEarlierJoinedTable_StillPairsWithIt()
    {
        var query = ParseSql("select b.x from a join c on c.id = a.id join b using (cid)");

        var errors = QueryValidator.Validate(query, CommaSchema());

        Assert.DoesNotContain(errors, e => e.Code == "JNT2002");
        Assert.Equal("a", Assert.Single(query.Joins, j => j.RightTable == "b").LeftTable);
    }
}

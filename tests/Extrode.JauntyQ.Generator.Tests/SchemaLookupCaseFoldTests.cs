using Extrode.JauntyQ.Generator;
using Extrode.JauntyQ.Schema;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class SchemaLookupCaseFoldTests
{
    [Fact]
    public void TryGetTable_CaseFoldFallback_PrefersAllLowercaseKeyOverEarlierVariant()
    {
        var schema = new DatabaseSchema { Dialect = "postgres" };
        var quoted = new TableSchema { Name = "Orders" };
        var unquoted = new TableSchema { Name = "orders" };
        schema.Tables["Orders"] = quoted;
        schema.Tables["orders"] = unquoted;

        Assert.True(SchemaLookup.TryGetTable(schema, "ORDERS", out var found));
        Assert.Same(unquoted, found);
    }

    [Fact]
    public void TryGetColumn_CaseFoldFallback_PrefersAllLowercaseKeyOverEarlierVariant()
    {
        var table = new TableSchema { Name = "orders" };
        var quoted = new ColumnSchema { Name = "Status", DbType = "text" };
        var unquoted = new ColumnSchema { Name = "status", DbType = "integer" };
        table.Columns["Status"] = quoted;
        table.Columns["status"] = unquoted;

        Assert.True(SchemaLookup.TryGetColumn(table, "STATUS", out var found));
        Assert.Same(unquoted, found);
    }

    [Fact]
    public void TryGetTable_ExactCaseMatch_ReturnsExactVariant()
    {
        var schema = new DatabaseSchema { Dialect = "postgres" };
        var quoted = new TableSchema { Name = "Orders" };
        var unquoted = new TableSchema { Name = "orders" };
        schema.Tables["Orders"] = quoted;
        schema.Tables["orders"] = unquoted;

        Assert.True(SchemaLookup.TryGetTable(schema, "Orders", out var found));
        Assert.Same(quoted, found);
    }

    [Fact]
    public void TryGetTable_SingleCaseVariant_StillFoundCaseInsensitively()
    {
        var schema = new DatabaseSchema { Dialect = "postgres" };
        var customers = new TableSchema { Name = "Customers" };
        schema.Tables["Customers"] = customers;

        Assert.True(SchemaLookup.TryGetTable(schema, "customers", out var found));
        Assert.Same(customers, found);
    }
}

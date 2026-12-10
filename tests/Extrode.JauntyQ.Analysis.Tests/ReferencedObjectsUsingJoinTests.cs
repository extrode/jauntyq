using Extrode.JauntyQ.Analysis.Impact;
using Extrode.JauntyQ.SqlParser;
using Xunit;

namespace Extrode.JauntyQ.Analysis.Tests;

[Trait("Category", "AuditRegression")]
public class ReferencedObjectsUsingJoinTests
{
    [Fact]
    public void AUsingColumn_IsAttributedToEveryEarlierTable()
    {
        var model = SqlParser.SqlParser.Parse(SqlTokenizer.Tokenize(
            "select c.name, s.shipment_id from orders o join customers c on c.customer_id = o.customer_id join shipments s using (order_id)"), "q");

        var refs = ReferencedObjects.Resolve(model);

        Assert.Contains(refs.Columns, c => c.Table == "orders" && c.Column == "order_id");
        Assert.Contains(refs.Columns, c => c.Table == "shipments" && c.Column == "order_id");
    }
}

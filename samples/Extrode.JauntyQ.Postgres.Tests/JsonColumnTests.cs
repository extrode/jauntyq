using Extrode.JauntyQ.Generated;
using Xunit;

namespace Extrode.JauntyQ.Postgres.Tests;

[Collection("Postgres")]
public class JsonColumnTests
{
    private readonly PostgresFixture _fx;
    public JsonColumnTests(PostgresFixture fx) => _fx = fx;

    [SkippableFact]
    public void Insert_JsonAndJsonbParameters_RoundTrip()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        int id = _fx.Db.Documents.Insert("Pg Json Insert", "{\"a\": 1}", "{\"b\":[1,2]}");

        var doc = _fx.Db.Documents.GetById(id);
        Assert.NotNull(doc);
        Assert.Equal("{\"a\": 1}", doc!.Payload);
        Assert.Equal("{\"b\":[1,2]}", doc.Extra);
    }

    [SkippableFact]
    public async Task BulkInsert_JsonAndJsonbColumns_ViaBinaryCopy()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var rows = new[]
        {
            new Document { Title = "Pg Json Bulk A", Payload = "{\"n\": 1}", Extra = "{\"x\":true}" },
            new Document { Title = "Pg Json Bulk B", Payload = "[1, 2]", Extra = null },
        };
        Assert.Equal(2, _fx.Db.Documents.BulkInsert(rows));

        var asyncRows = new[] { new Document { Title = "Pg Json Bulk C", Payload = "{\"n\": 3}", Extra = "[]" } };
        Assert.Equal(1, await _fx.Db.Documents.BulkInsertAsync(asyncRows));

        var all = _fx.Db.Documents.GetAll();
        Assert.Contains(all, d => d.Title == "Pg Json Bulk A" && d.Payload == "{\"n\": 1}" && d.Extra == "{\"x\":true}");
        Assert.Contains(all, d => d.Title == "Pg Json Bulk B" && d.Payload == "[1, 2]" && d.Extra == null);
        Assert.Contains(all, d => d.Title == "Pg Json Bulk C" && d.Payload == "{\"n\": 3}" && d.Extra == "[]");
    }
}

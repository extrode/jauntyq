using System.Linq;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.Schema.Extraction;
using Npgsql;
using Xunit;

namespace Extrode.JauntyQ.Schema.Extraction.Tests;

public sealed class PostgresMaterializedViewDomainFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public DatabaseSchema PublicSchema { get; private set; } = new();
    public DatabaseSchema AppSchema { get; private set; } = new();

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.Postgres;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }
        var connectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_pg_matview_domain");

        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE DOMAIN pssn AS varchar(9);
                CREATE DOMAIN ""Zip"" AS char(5);
                CREATE TABLE addr (z ""Zip"", pn pssn);
                CREATE MATERIALIZED VIEW addr_mv AS SELECT z, pn FROM addr;

                CREATE SCHEMA app;
                CREATE DOMAIN app.ssn AS varchar(11);
                CREATE DOMAIN app.amt AS numeric(10,2);
                CREATE DOMAIN app.ints AS int[];
                CREATE DOMAIN app.ssn2 AS app.ssn;
                CREATE TABLE app.p (
                    nid app.ssn,
                    pn public.pssn,
                    a app.amt,
                    i app.ints,
                    n2 app.ssn2,
                    v varchar(3),
                    x numeric(5,1));
                CREATE MATERIALIZED VIEW app.p_mv AS SELECT nid, pn, a, i, n2, v, x FROM app.p;";
            await cmd.ExecuteNonQueryAsync();
        }

        PublicSchema = await new PostgresExtractor().ExtractAsync(connectionString);
        AppSchema = await new PostgresExtractor("app").ExtractAsync(connectionString);
        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public class PostgresMaterializedViewDomainTests : IClassFixture<PostgresMaterializedViewDomainFixture>
{
    private readonly PostgresMaterializedViewDomainFixture _fx;
    public PostgresMaterializedViewDomainTests(PostgresMaterializedViewDomainFixture fx) => _fx = fx;

    [SkippableFact]
    public void MaterializedView_DomainOffSearchPath_ResolvesToBaseType()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var nid = _fx.AppSchema.Tables["p_mv"].Columns["nid"];

        Assert.Equal("character varying", nid.DbType);
        Assert.Equal(11, nid.MaxLength);
        Assert.Equal("ssn", nid.ResolvedFromUserType);
        Assert.True(nid.IsUnicode);
    }

    [SkippableFact]
    public void MaterializedView_DomainInAnotherSchema_ResolvesToBaseType()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var pn = _fx.AppSchema.Tables["p_mv"].Columns["pn"];

        Assert.Equal("character varying", pn.DbType);
        Assert.Equal(9, pn.MaxLength);
        Assert.Equal("pssn", pn.ResolvedFromUserType);
    }

    [SkippableFact]
    public void MaterializedView_QuotedDomainName_ResolvesToBaseType()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var z = _fx.PublicSchema.Tables["addr_mv"].Columns["z"];

        Assert.Equal("character", z.DbType);
        Assert.Equal(5, z.MaxLength);
        Assert.Equal("Zip", z.ResolvedFromUserType);
    }

    [SkippableTheory]
    [InlineData("app", "p", "p_mv")]
    [InlineData("public", "addr", "addr_mv")]
    public void MaterializedView_DomainColumns_MatchBaseTablePass(string schemaName, string table, string matview)
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var schema = schemaName == "app" ? _fx.AppSchema : _fx.PublicSchema;

        Assert.Equal(Shape(schema.Tables[table]), Shape(schema.Tables[matview]));

        static (string, string, int?, int?, int?, bool?, string?, string?)[] Shape(TableSchema t) =>
            t.Columns.Values
                .Select(c => (c.Name, c.DbType, c.MaxLength, c.Precision, c.Scale, c.IsUnicode, c.EnumName, c.ResolvedFromUserType))
                .ToArray();
    }
}

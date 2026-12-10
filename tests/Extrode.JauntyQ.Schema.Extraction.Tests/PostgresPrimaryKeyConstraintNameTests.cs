using System.Linq;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.Schema.Extraction;
using Npgsql;
using Xunit;

namespace Extrode.JauntyQ.Schema.Extraction.Tests;

public sealed class PostgresPrimaryKeyConstraintNameFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public DatabaseSchema Schema { get; private set; } = new();

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.Postgres;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }
        var connectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_pg_pk_constraint_name");

        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE a (id int CONSTRAINT k PRIMARY KEY);
                CREATE TABLE b (id int PRIMARY KEY, a_id int CONSTRAINT k REFERENCES a(id));";
            await cmd.ExecuteNonQueryAsync();
        }

        Schema = await new PostgresExtractor().ExtractAsync(connectionString);
        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public class PostgresPrimaryKeyConstraintNameTests : IClassFixture<PostgresPrimaryKeyConstraintNameFixture>
{
    private readonly PostgresPrimaryKeyConstraintNameFixture _fx;
    public PostgresPrimaryKeyConstraintNameTests(PostgresPrimaryKeyConstraintNameFixture fx) => _fx = fx;

    [SkippableFact]
    public void ForeignKeyReusingAnotherTablesPrimaryKeyName_IsNotMarkedPrimaryKey()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        Assert.Equal(new[] { "id" }, PrimaryKey(_fx.Schema.Tables["b"]));
        Assert.Equal(new[] { "id" }, PrimaryKey(_fx.Schema.Tables["a"]));

        static string[] PrimaryKey(TableSchema t) =>
            t.Columns.Values.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToArray();
    }
}

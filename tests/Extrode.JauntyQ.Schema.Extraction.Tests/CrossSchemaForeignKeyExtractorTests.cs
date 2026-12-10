using System.Linq;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.Schema.Extraction;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace Extrode.JauntyQ.Schema.Extraction.Tests;

public sealed class PostgresCrossSchemaForeignKeyFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public DatabaseSchema PublicSchema { get; private set; } = new();
    public DatabaseSchema BillingSchema { get; private set; } = new();

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.Postgres;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }
        var connectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_pg_cross_schema_fk");

        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE SCHEMA billing;
                CREATE TABLE billing.customers (id int PRIMARY KEY);
                CREATE TABLE customers (id int PRIMARY KEY);
                CREATE TABLE orders (
                    id int PRIMARY KEY,
                    customer_id int REFERENCES billing.customers(id),
                    local_customer_id int REFERENCES customers(id));";
            await cmd.ExecuteNonQueryAsync();
        }

        PublicSchema = await new PostgresExtractor().ExtractAsync(connectionString);
        BillingSchema = await new PostgresExtractor("billing").ExtractAsync(connectionString);
        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public sealed class MySqlCrossSchemaForeignKeyFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public DatabaseSchema Schema { get; private set; } = new();

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.MySql;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }
        var otherConnectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_mysql_fk_other");
        var connectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_mysql_fk_main");
        var otherDb = new MySqlConnectionStringBuilder(otherConnectionString).Database;

        await using (var conn = new MySqlConnection(otherConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE customers (id INT PRIMARY KEY)";
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var conn = new MySqlConnection(connectionString))
        {
            await conn.OpenAsync();
            string[] statements =
            {
                "CREATE TABLE customers (id INT PRIMARY KEY)",
                $@"CREATE TABLE orders (
                    id INT PRIMARY KEY,
                    customer_id INT,
                    local_customer_id INT,
                    FOREIGN KEY (customer_id) REFERENCES `{otherDb}`.customers(id),
                    FOREIGN KEY (local_customer_id) REFERENCES customers(id))"
            };
            foreach (string sql in statements)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }
        }

        Schema = await new MySqlExtractor().ExtractAsync(connectionString);
        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public class PostgresCrossSchemaForeignKeyExtractorTests : IClassFixture<PostgresCrossSchemaForeignKeyFixture>
{
    private readonly PostgresCrossSchemaForeignKeyFixture _fx;
    public PostgresCrossSchemaForeignKeyExtractorTests(PostgresCrossSchemaForeignKeyFixture fx) => _fx = fx;

    [SkippableFact]
    public void ForeignKeyIntoAnotherSchema_IsNotCaptured()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        Assert.Equal(
            new[] { ("orders", "local_customer_id", "customers", "id") },
            _fx.PublicSchema.ForeignKeys.Select(fk => (fk.FromTable, fk.FromColumn, fk.ToTable, fk.ToColumn)));
    }

    [SkippableFact]
    public void ForeignKeyFromAnotherSchema_IsNotCaptured()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        Assert.Empty(_fx.BillingSchema.ForeignKeys);
    }
}

public class MySqlCrossSchemaForeignKeyExtractorTests : IClassFixture<MySqlCrossSchemaForeignKeyFixture>
{
    private readonly MySqlCrossSchemaForeignKeyFixture _fx;
    public MySqlCrossSchemaForeignKeyExtractorTests(MySqlCrossSchemaForeignKeyFixture fx) => _fx = fx;

    [SkippableFact]
    public void ForeignKeyIntoAnotherDatabase_IsNotCaptured()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        Assert.Equal(
            new[] { ("orders", "local_customer_id", "customers", "id") },
            _fx.Schema.ForeignKeys.Select(fk => (fk.FromTable, fk.FromColumn, fk.ToTable, fk.ToColumn)));
    }
}

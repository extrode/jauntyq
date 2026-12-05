using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Extrode.JauntyQ.Schema.Extraction.Tests;

public sealed class SqlServerAuditFixFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public string ConnectionString { get; private set; } = "";
    public string LockedConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.MsSql;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }
        ConnectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_audit_fix");

        LockedConnectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_audit_fix_locked");
        string lockedDb = new SqlConnectionStringBuilder(LockedConnectionString).InitialCatalog;

        await using (var lockedConn = new SqlConnection(LockedConnectionString))
        {
            await lockedConn.OpenAsync();
            await using var lockedCmd = lockedConn.CreateCommand();
            lockedCmd.CommandText = "CREATE TABLE dbo.locked_t (a int)";
            await lockedCmd.ExecuteNonQueryAsync();
        }

        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        foreach (var sql in new[]
        {
            "CREATE TYPE dbo.ShortName FROM nvarchar(50)",
            "CREATE TYPE dbo.Money2 FROM decimal(12,3)",
            "CREATE TYPE dbo.NameList AS TABLE (aliased dbo.ShortName, plain nvarchar(50), amt dbo.Money2, plain_amt decimal(12,3))",
            $"CREATE PROCEDURE dbo.reads_locked AS SELECT a FROM [{lockedDb}].dbo.locked_t",
        })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public class SqlServerExtractorAuditFixTests : IClassFixture<SqlServerAuditFixFixture>
{
    private readonly SqlServerAuditFixFixture _fx;
    public SqlServerExtractorAuditFixTests(SqlServerAuditFixFixture fx) => _fx = fx;

    [SkippableFact]
    public async Task ResultSetProbeTimeout_Propagates_InsteadOfEmptyResults()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        await using var blocker = new SqlConnection(_fx.LockedConnectionString);
        await blocker.OpenAsync();
        await using var tx = (SqlTransaction)await blocker.BeginTransactionAsync();
        await using (var cmd = blocker.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "ALTER TABLE dbo.locked_t REBUILD";
            await cmd.ExecuteNonQueryAsync();
        }

        var connectionString = new SqlConnectionStringBuilder(_fx.ConnectionString) { CommandTimeout = 2 }.ConnectionString;

        var ex = await Assert.ThrowsAsync<SqlException>(() => new SqlServerExtractor().ExtractAsync(connectionString));

        Assert.Equal(-2, ex.Number);
    }

    [SkippableFact]
    public async Task TableTypeMemberWithAliasType_GetsCharacterLengthAndBaseTypeFacets()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var schema = await new SqlServerExtractor().ExtractAsync(_fx.ConnectionString);

        var members = schema.UserTypes["NameList"].Members;
        var aliased = members.Find(m => m.Name == "aliased")!;
        var plain = members.Find(m => m.Name == "plain")!;
        var amt = members.Find(m => m.Name == "amt")!;
        var plainAmt = members.Find(m => m.Name == "plain_amt")!;

        Assert.Equal(50, aliased.MaxLength);
        Assert.Equal(plain.MaxLength, aliased.MaxLength);
        Assert.Equal(plain.DbType, aliased.DbType);
        Assert.Equal("ShortName", aliased.ResolvedFromUserType);
        Assert.Equal(plainAmt.Precision, amt.Precision);
        Assert.Equal(plainAmt.Scale, amt.Scale);
        Assert.Equal(12, amt.Precision);
        Assert.Equal(3, amt.Scale);
    }
}

using System.Linq;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.Schema.Extraction;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Extrode.JauntyQ.Schema.Extraction.Tests;

public sealed class SqlServerAliasMaxLengthFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public DatabaseSchema Schema { get; private set; } = new();

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.MsSql;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }
        var connectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_sqlserver_alias_maxlength");

        string[] batches =
        [
            @"CREATE TYPE dbo.stamp FROM datetime2 NULL;
              CREATE TYPE dbo.uid_t FROM uniqueidentifier NULL;
              CREATE TYPE dbo.bin_t FROM varbinary(16) NULL;
              CREATE TYPE dbo.nc_t FROM nchar(4) NULL;
              CREATE TYPE dbo.memo_t FROM text NULL;
              CREATE TYPE dbo.nmemo_t FROM ntext NULL;
              CREATE TYPE dbo.blob_t FROM image NULL;",
            @"CREATE TYPE dbo.row_tt AS TABLE (
                  placed_at datetime2 NULL,
                  ref uniqueidentifier NULL,
                  doc xml NULL,
                  code nchar(4) NULL);",
            @"CREATE TABLE dbo.orders (
                  id int NOT NULL PRIMARY KEY,
                  placed_at dbo.stamp,
                  ref dbo.uid_t,
                  hash dbo.bin_t,
                  code dbo.nc_t,
                  memo dbo.memo_t,
                  nmemo dbo.nmemo_t,
                  blob dbo.blob_t,
                  doc xml NULL,
                  plain_stamp datetime2 NULL,
                  plain_ref uniqueidentifier NULL,
                  plain_hash varbinary(16) NULL,
                  plain_code nchar(4) NULL,
                  plain_memo text NULL,
                  plain_nmemo ntext NULL,
                  plain_blob image NULL);"
        ];

        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync();
            foreach (var batch in batches)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = batch;
                await cmd.ExecuteNonQueryAsync();
            }
        }

        Schema = await new SqlServerExtractor().ExtractAsync(connectionString);
        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public class SqlServerAliasMaxLengthTests : IClassFixture<SqlServerAliasMaxLengthFixture>
{
    private readonly SqlServerAliasMaxLengthFixture _fx;
    public SqlServerAliasMaxLengthTests(SqlServerAliasMaxLengthFixture fx) => _fx = fx;

    [SkippableFact]
    public void AliasOverNonStringType_HasNoMaxLength()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        Assert.Null(_fx.Schema.UserTypes["stamp"].MaxLength);
        Assert.Null(_fx.Schema.UserTypes["uid_t"].MaxLength);
    }

    [SkippableTheory]
    [InlineData("placed_at", "plain_stamp")]
    [InlineData("ref", "plain_ref")]
    [InlineData("hash", "plain_hash")]
    [InlineData("code", "plain_code")]
    [InlineData("memo", "plain_memo")]
    [InlineData("nmemo", "plain_nmemo")]
    [InlineData("blob", "plain_blob")]
    public void AliasUserTypeMaxLength_MatchesInformationSchema(string aliased, string plain)
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var cols = _fx.Schema.Tables["orders"].Columns;
        var alias = _fx.Schema.UserTypes[cols[aliased].ResolvedFromUserType!];

        Assert.Equal(cols[plain].DbType, alias.UnderlyingDbType);
        Assert.Equal(cols[plain].MaxLength, alias.MaxLength);
        Assert.Equal(cols[plain].MaxLength, cols[aliased].MaxLength);
    }

    [SkippableFact]
    public void TableTypeMembers_MaxLength_MatchesInformationSchema()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);

        var cols = _fx.Schema.Tables["orders"].Columns;
        var members = _fx.Schema.UserTypes["row_tt"].Members.ToDictionary(m => m.Name);

        Assert.Equal(cols["plain_stamp"].MaxLength, members["placed_at"].MaxLength);
        Assert.Equal(cols["plain_ref"].MaxLength, members["ref"].MaxLength);
        Assert.Equal(cols["doc"].MaxLength, members["doc"].MaxLength);
        Assert.Equal(cols["plain_code"].MaxLength, members["code"].MaxLength);
        Assert.Null(members["placed_at"].MaxLength);
        Assert.Equal(4, members["code"].MaxLength);
    }
}

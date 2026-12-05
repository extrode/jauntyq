using Extrode.JauntyQ.Analysis.Migrations;
using Xunit;

namespace Extrode.JauntyQ.Analysis.Tests;

public class MigrationDropColumnModifiersTests
{
    [Fact]
    public void DropColumn_IfExists_IsAFlag_NotAColumnName()
    {
        var stmt = Assert.Single(MigrationParser.Parse("alter table t drop column if exists legacy"));

        Assert.Equal(MigrationStatementKind.DropColumn, stmt.Kind);
        Assert.True(stmt.IfExists);
        Assert.Equal("legacy", Assert.Single(stmt.ColumnNames));
    }

    [Theory]
    [InlineData("alter table t drop column legacy cascade")]
    [InlineData("alter table t drop column legacy restrict")]
    public void DropColumn_TrailingDependencyKeyword_IsNotAColumnName(string sql)
    {
        var stmt = Assert.Single(MigrationParser.Parse(sql));

        Assert.False(stmt.IfExists);
        Assert.Equal("legacy", Assert.Single(stmt.ColumnNames));
    }

    [Fact]
    public void DropColumn_UnquotedCascadeAsTheColumnName_IsKept()
    {
        var stmt = Assert.Single(MigrationParser.Parse("alter table t drop column cascade"));

        Assert.Equal(MigrationStatementKind.DropColumn, stmt.Kind);
        Assert.Equal("cascade", Assert.Single(stmt.ColumnNames));
    }

    [Fact]
    public void DropColumn_QuotedCascade_RemainsAColumnName()
    {
        var stmt = Assert.Single(MigrationParser.Parse("alter table t drop column \"cascade\""));

        Assert.Equal("cascade", Assert.Single(stmt.ColumnNames));
    }
}

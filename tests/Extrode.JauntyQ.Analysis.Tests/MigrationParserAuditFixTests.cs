using Extrode.JauntyQ.Analysis.Migrations;
using Xunit;

namespace Extrode.JauntyQ.Analysis.Tests;

public class MigrationParserAuditFixTests
{
    [Theory]
    [InlineData("CREATE TABLE IF NOT EXISTS users (id int PRIMARY KEY);")]
    [InlineData("create table if not exists users (id int primary key);")]
    public void CreateTable_IfNotExists_ParsesTableAndPrimaryKey(string sql)
    {
        var stmt = Assert.Single(MigrationParser.Parse(sql));

        Assert.Equal(MigrationStatementKind.CreateTable, stmt.Kind);
        Assert.Equal("users", stmt.TableName);
        var idCol = Assert.Single(stmt.Columns);
        Assert.Equal("id", idCol.Name);
        Assert.True(idCol.IsPrimaryKey);
        Assert.False(idCol.IsNullable);
    }

    [Fact]
    public void CreateTable_WithoutIfNotExists_Unchanged()
    {
        var stmt = Assert.Single(MigrationParser.Parse("CREATE TABLE users (id int);"));

        Assert.Equal(MigrationStatementKind.CreateTable, stmt.Kind);
        Assert.Equal("users", stmt.TableName);
        var idCol = Assert.Single(stmt.Columns);
        Assert.Equal("id", idCol.Name);
        Assert.True(idCol.IsNullable);
    }

    [Theory]
    [InlineData("ALTER TABLE users ADD COLUMN IF NOT EXISTS bio text;", "bio", true)]
    [InlineData("alter table users add column if not exists bio text;", "bio", true)]
    [InlineData("ALTER TABLE users ADD IF NOT EXISTS x int;", "x", true)]
    [InlineData("alter table users add if not exists x int not null;", "x", false)]
    public void AlterTableAdd_IfNotExists_WithOrWithoutColumn_ParsesColumn(string sql, string expectedColumn, bool expectedNullable)
    {
        var stmt = Assert.Single(MigrationParser.Parse(sql));

        Assert.Equal(MigrationStatementKind.AddColumn, stmt.Kind);
        Assert.Equal("users", stmt.TableName);
        var col = Assert.Single(stmt.Columns);
        Assert.Equal(expectedColumn, col.Name);
        Assert.Equal(expectedNullable, col.IsNullable);
    }

    [Fact]
    public void AlterTableAdd_WithoutIfNotExists_Unchanged()
    {
        var stmt = Assert.Single(MigrationParser.Parse("ALTER TABLE users ADD COLUMN bio text NOT NULL;"));

        Assert.Equal(MigrationStatementKind.AddColumn, stmt.Kind);
        var col = Assert.Single(stmt.Columns);
        Assert.Equal("bio", col.Name);
        Assert.False(col.IsNullable);
    }

    [Theory]
    [InlineData("CREATE TABLE t (x int NOT NULL DEFAULT CAST(NULL AS int));", false)]
    [InlineData("CREATE TABLE t (x int NOT NULL DEFAULT COALESCE(a, NULL));", false)]
    [InlineData("create table t (x int not null default cast(null as int));", false)]
    [InlineData("create table t (x int not null default coalesce(a, null));", false)]
    public void ColumnDefault_FunctionCallContainingNull_DoesNotMakeNotNullColumnNullable(string sql, bool expectedNullable)
    {
        var stmt = Assert.Single(MigrationParser.Parse(sql));

        Assert.Equal(MigrationStatementKind.CreateTable, stmt.Kind);
        var col = Assert.Single(stmt.Columns);
        Assert.Equal("x", col.Name);
        Assert.Equal(expectedNullable, col.IsNullable);
    }

    [Fact]
    public void ColumnDefault_LiteralNull_StillSetsNullableTrue()
    {
        var stmt = Assert.Single(MigrationParser.Parse("CREATE TABLE t (x int DEFAULT NULL);"));

        Assert.Equal(MigrationStatementKind.CreateTable, stmt.Kind);
        var col = Assert.Single(stmt.Columns);
        Assert.Equal("x", col.Name);
        Assert.True(col.IsNullable);
    }

    [Fact]
    public void QuotedGoTableName_DoesNotSplitStatement()
    {
        var stmt = Assert.Single(MigrationParser.Parse("CREATE TABLE \"go\" (id int);"));

        Assert.Equal(MigrationStatementKind.CreateTable, stmt.Kind);
        Assert.Equal("go", stmt.TableName);
        Assert.True(stmt.TableNameQuoted);
        Assert.Single(stmt.Columns);
    }

    [Theory]
    [InlineData("CREATE TABLE a (id int)\nGO\nCREATE TABLE b (id int)")]
    [InlineData("CREATE TABLE a (id int)\ngo\nCREATE TABLE b (id int)")]
    public void StandaloneGoBatchSeparator_StillSplitsBatches(string sql)
    {
        var stmts = MigrationParser.Parse(sql);

        Assert.Equal(2, stmts.Count);
        Assert.Equal(MigrationStatementKind.CreateTable, stmts[0].Kind);
        Assert.Equal("a", stmts[0].TableName);
        Assert.Equal(MigrationStatementKind.CreateTable, stmts[1].Kind);
        Assert.Equal("b", stmts[1].TableName);
    }

    [Theory]
    [InlineData("mysql", "'it\\'s'")]
    [InlineData("postgres", "E'it\\'s'")]
    public void BackslashEscapedQuote_InDialect_KeepsLaterColumnsAndStatements(string dialect, string literal)
    {
        var sql = $"CREATE TABLE notes (title varchar(20) DEFAULT {literal}, body text);\nALTER TABLE notes ADD COLUMN tag int;";

        var stmts = MigrationParser.Parse(sql, dialect);

        Assert.Equal(2, stmts.Count);
        Assert.Equal(MigrationStatementKind.CreateTable, stmts[0].Kind);
        Assert.Equal(new[] { "title", "body" }, stmts[0].Columns.Select(c => c.Name).ToArray());
        Assert.Equal(MigrationStatementKind.AddColumn, stmts[1].Kind);
        Assert.Equal("tag", Assert.Single(stmts[1].Columns).Name);
    }
}

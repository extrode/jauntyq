using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Xunit;

namespace Extrode.JauntyQ.SqlParser.Tests;

[Trait("Category", "AuditRegression")]
public class SqlParserAuditFixTests
{
    private static QueryModel ParseSql(string sql, string name = "TestQuery")
        => SqlParser.Parse(SqlTokenizer.Tokenize(sql), name);

    [Fact]
    public void ColumnEqualsFunctionCall_DetectsFunctionOnColumnWithoutBogusColumnComparison()
    {
        var model = ParseSql("SELECT a.id FROM a, b WHERE a.x = lower(b.y) AND a.z = @p");

        Assert.Contains(model.PerfHints, h =>
            h.Kind == PerfHintKind.FunctionOnColumn &&
            h.FunctionName == "lower" &&
            h.BoundTableAlias == "b" &&
            h.BoundColumnName == "y");
        Assert.DoesNotContain(model.PerfHints, h =>
            h.Kind == PerfHintKind.ColumnComparedToColumn &&
            h.BoundColumnName == "lower");
    }

    [Fact]
    public void ColumnEqualsColumn_Control_StillDetectsBothColumnComparisons()
    {
        var model = ParseSql("SELECT a.id FROM a, b WHERE a.x = b.y");

        Assert.Contains(model.PerfHints, h =>
            h.Kind == PerfHintKind.ColumnComparedToColumn &&
            h.BoundTableAlias == "a" &&
            h.BoundColumnName == "x");
        Assert.Contains(model.PerfHints, h =>
            h.Kind == PerfHintKind.ColumnComparedToColumn &&
            h.BoundTableAlias == "b" &&
            h.BoundColumnName == "y");
    }

    [Fact]
    public void StrayClosingParenBeforeSemicolonAndSecondStatement_IsDetectedAsMultiStatement()
    {
        var model = ParseSql("SELECT 1); SELECT 2;");

        Assert.Contains("MULTI_STATEMENT", model.UnsupportedConstructs);
    }

    [Fact]
    public void ParenthesizedSingleStatementWithTrailingSemicolon_Control_IsNotFlagged()
    {
        var model = ParseSql("SELECT (1); ");

        Assert.DoesNotContain("MULTI_STATEMENT", model.UnsupportedConstructs);
    }

    [Fact]
    public void MultiTupleInsertValues_BindsAllParametersAcrossTuplesWithWriteTarget()
    {
        var model = ParseSql("INSERT INTO users (id, name) VALUES (@id1, @name1), (@id2, @name2)");

        var pId1 = Assert.Single(model.Parameters, p => p.Name == "id1");
        var pName1 = Assert.Single(model.Parameters, p => p.Name == "name1");
        var pId2 = Assert.Single(model.Parameters, p => p.Name == "id2");
        var pName2 = Assert.Single(model.Parameters, p => p.Name == "name2");

        Assert.Equal("id", pId1.BoundColumnName);
        Assert.True(pId1.IsWriteTarget);
        Assert.Equal("name", pName1.BoundColumnName);
        Assert.True(pName1.IsWriteTarget);
        Assert.Equal("id", pId2.BoundColumnName);
        Assert.True(pId2.IsWriteTarget);
        Assert.Equal("name", pName2.BoundColumnName);
        Assert.True(pName2.IsWriteTarget);
    }

    [Fact]
    public void SingleTupleInsertValues_Control_BindsParametersWithWriteTarget()
    {
        var model = ParseSql("INSERT INTO users (id, name) VALUES (@id1, @name1)");

        var pId1 = Assert.Single(model.Parameters, p => p.Name == "id1");
        var pName1 = Assert.Single(model.Parameters, p => p.Name == "name1");

        Assert.Equal("id", pId1.BoundColumnName);
        Assert.True(pId1.IsWriteTarget);
        Assert.Equal("name", pName1.BoundColumnName);
        Assert.True(pName1.IsWriteTarget);
    }
    [Theory]
    [InlineData("SELECT id FROM orders WHERE EXTRACT(YEAR FROM o.created_at) = @y")]
    [InlineData("SELECT id FROM orders GROUP BY TRIM(LEADING '0' FROM code)")]
    [InlineData("SELECT id FROM orders o WHERE o.status IS DISTINCT FROM o.prev_status")]
    public void FromAfterSelectListInsideExpression_DoesNotAddTable(string sql)
    {
        var model = ParseSql(sql);

        var table = Assert.Single(model.Tables);
        Assert.Equal("orders", table.TableName);
    }

    [Fact]
    public void FromInsideDerivedTableWithCte_StartsFromClause()
    {
        var model = ParseSql("SELECT * FROM (WITH c AS (SELECT 1 x) SELECT x FROM t2) s");

        Assert.Contains(model.Tables, t => t.TableName == "t2");
        Assert.DoesNotContain(model.Columns, c => c.ExpressionSql.Contains("SELECT", StringComparison.Ordinal));
        Assert.DoesNotContain(model.ExpressionsMissingAlias, e => e.Contains(")", StringComparison.Ordinal));
    }

    [Fact]
    public void IsDistinctFromInSelectList_KeepsAliasAndSingleTable()
    {
        var model = ParseSql("SELECT a IS DISTINCT FROM b AS changed FROM t");

        var column = Assert.Single(model.Columns);
        Assert.Equal("changed", column.OutputAlias);
        Assert.Empty(model.ExpressionsMissingAlias);
        var table = Assert.Single(model.Tables);
        Assert.Equal("t", table.TableName);
    }

    [Fact]
    public void InsertSelectWithExtractFrom_DoesNotAddTable()
    {
        var model = ParseSql("INSERT INTO archive (id, y) SELECT id, EXTRACT(YEAR FROM o.created_at) AS y FROM orders o WHERE EXTRACT(YEAR FROM o.created_at) = @y");

        Assert.DoesNotContain(model.Tables, t => t.TableName == "created_at");
    }

    [Theory]
    [InlineData("SELECT nextval('order_seq') AS id;", "id")]
    [InlineData("SELECT CURRENT_TIMESTAMP AS now;", "now")]
    public void SelectWithoutFromEndingInSemicolon_HasOneAliasedColumn(string sql, string alias)
    {
        var model = ParseSql(sql);

        var column = Assert.Single(model.Columns);
        Assert.Equal(alias, column.OutputAlias);
        Assert.Empty(model.ExpressionsMissingAlias);
    }

    [Theory]
    [InlineData("WITH x AS MATERIALIZED (SELECT id FROM orders) SELECT id FROM x")]
    [InlineData("WITH x AS NOT MATERIALIZED (SELECT id FROM orders) SELECT id FROM x")]
    public void MaterializedCte_IsRecordedAsCte(string sql)
    {
        var model = ParseSql(sql);

        var cte = Assert.Single(model.Ctes);
        Assert.Equal("x", cte.Name);
        Assert.Equal("orders", Assert.Single(cte.Body.Tables).TableName);
        Assert.Equal("x", Assert.Single(model.Tables).TableName);
        Assert.DoesNotContain("SUBQUERY", model.UnsupportedConstructs);
    }
}

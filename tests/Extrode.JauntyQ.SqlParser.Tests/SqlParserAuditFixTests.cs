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
}

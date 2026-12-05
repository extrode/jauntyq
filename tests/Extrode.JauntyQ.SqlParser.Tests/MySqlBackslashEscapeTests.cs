using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.Tokens;
using Xunit;

namespace Extrode.JauntyQ.SqlParser.Tests;

public class MySqlBackslashEscapeTests
{
    private const string Sql = "SELECT 'p\\' AS x,\n1 AS y -- ' AS a";

    [Fact]
    public void MySql_BackslashQuote_DoesNotCloseLiteral_OneColumn()
    {
        var model = SqlParser.Parse(SqlTokenizer.Tokenize(Sql, "mysql"), "Q");

        var col = Assert.Single(model.Columns);
        Assert.Equal("a", col.OutputAlias);
    }

    [Fact]
    public void MySql_DialectMatch_IsCaseInsensitive()
    {
        var tokens = SqlTokenizer.Tokenize(Sql, "MySQL");

        var literal = Assert.Single(tokens, t => t.Type == TokenType.Literal);
        Assert.Equal("p\\' AS x,\n1 AS y -- ", literal.Value);
    }

    [Fact]
    public void MySql_BackslashInsideDoubleQuotes_DoesNotClose()
    {
        var tokens = SqlTokenizer.Tokenize("SELECT \"p\\\" AS x\" AS a", "mysql");

        Assert.Equal(TokenType.Identifier, tokens[1].Type);
        Assert.Equal("p\\\" AS x", tokens[1].Value);
        Assert.DoesNotContain(tokens, t => t.Type == TokenType.Unterminated);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("postgres")]
    [InlineData("sqlite")]
    [InlineData("sqlserver")]
    public void OtherDialects_BackslashIsLiteral_QuoteClosesAtSecondQuote(string? dialect)
    {
        var tokens = SqlTokenizer.Tokenize(Sql, dialect);

        var literal = Assert.Single(tokens, t => t.Type == TokenType.Literal);
        Assert.Equal("p\\", literal.Value);

        var model = SqlParser.Parse(tokens, "Q");
        Assert.Equal(2, model.Columns.Count);
        Assert.Equal("x", model.Columns[0].OutputAlias);
        Assert.Equal("y", model.Columns[1].OutputAlias);
    }
}

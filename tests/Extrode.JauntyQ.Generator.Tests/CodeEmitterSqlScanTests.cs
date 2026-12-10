using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class CodeEmitterSqlScanTests
{
    public static TheoryData<string, string[]> EachSplits() => new()
    {
        { "[x@Ids] in (@Ids)", new[] { "[x@Ids] in (", "@Ids", ")" } },
        { "@Ids [x", new[] { "@Ids", " [x" } },
        { "a [b@Ids] -1 or c in (@Ids)", new[] { "a [b@Ids] -1 or c in (", "@Ids", ")" } },
        { "-- @Ids\nin (@Ids)-", new[] { "-- @Ids\nin (", "@Ids", ")-" } },
        { "/* a*b @Ids */ x = a*b and c in (@Ids@Ids)", new[] { "/* a*b @Ids */ x = a*b and c in (", "@Ids", "@Ids", ")" } },
        { "/**/(@Ids) /* x", new[] { "/**/(", "@Ids", ") /* x" } },
        { "'' in (@Ids) 'x", new[] { "'' in (", "@Ids", ") 'x" } },
        { "in ('a''@Ids', \"b\"\"@Ids\", `c@Ids`, @Ids)", new[] { "in ('a''@Ids', \"b\"\"@Ids\", `c@Ids`, ", "@Ids", ")" } },
        { "in (@ids", new[] { "in (", "@Ids" } },
        { "@IdsX @Id @ @_Ids", new[] { "@IdsX @Id @ @_Ids" } },
        { "in (@Ids) -- x", new[] { "in (", "@Ids", ") -- x" } },
        { "in (@Ids) /", new[] { "in (", "@Ids", ") /" } },
        { "in (@Ids) /* x *", new[] { "in (", "@Ids", ") /* x *" } },
        { "[a]]@Ids] in (@Ids)", new[] { "[a]]@Ids] in (", "@Ids", ")" } },
        { "[a]]] in (@Ids)", new[] { "[a]]] in (", "@Ids", ")" } },
        { "in (@Ids) [a]]", new[] { "in (", "@Ids", ") [a]]" } },
        { "in (@Ids) [a]", new[] { "in (", "@Ids", ") [a]" } },
    };

    [Theory]
    [MemberData(nameof(EachSplits))]
    public void SplitSqlForEach_ExpandsOnlyWholeEachReferencesOutsideQuotesAndComments(string sql, string[] expected)
    {
        var segments = CodeEmitter.SplitSqlForEach(sql, new() { "Ids" });

        Assert.Equal(expected, segments.ConvertAll(s => s.IsEachRef ? "@" + s.Value : s.Value));
    }

    public static TheoryData<string?, string, string[]> DialectEachSplits() => new()
    {
        { "mysql", "note <> 'it\\'s' and id in (@Ids)", new[] { "note <> 'it\\'s' and id in (", "@Ids", ")" } },
        { "mysql", "note <> \"a\\\"@Ids\" and id in (@Ids)", new[] { "note <> \"a\\\"@Ids\" and id in (", "@Ids", ")" } },
        { "mysql", "note <> 'a\\\\' and id in (@Ids)", new[] { "note <> 'a\\\\' and id in (", "@Ids", ")" } },
        { "postgres", "note <> E'it\\'s' and id in (@Ids)", new[] { "note <> E'it\\'s' and id in (", "@Ids", ")" } },
        { "postgres", "note <> e'it\\'s' and id in (@Ids)", new[] { "note <> e'it\\'s' and id in (", "@Ids", ")" } },
        { "postgres", "note <> 'a\\' and id in (@Ids)", new[] { "note <> 'a\\' and id in (", "@Ids", ")" } },
        { "postgres", "type'a\\' and id in (@Ids)", new[] { "type'a\\' and id in (", "@Ids", ")" } },
        { "sqlserver", "note <> 'a\\' and id in (@Ids)", new[] { "note <> 'a\\' and id in (", "@Ids", ")" } },
        { null, "note <> E'a\\' and id in (@Ids)", new[] { "note <> E'a\\' and id in (", "@Ids", ")" } },
    };

    [Theory]
    [MemberData(nameof(DialectEachSplits))]
    public void SplitSqlForEach_FollowsDialectBackslashEscapes(string? dialect, string sql, string[] expected)
    {
        var segments = CodeEmitter.SplitSqlForEach(sql, new() { "Ids" }, dialect);

        Assert.Equal(expected, segments.ConvertAll(s => s.IsEachRef ? "@" + s.Value : s.Value));
    }

    [Theory]
    [InlineData("select 1", "select 1")]
    [InlineData("\nselect", "\n  select")]
    [InlineData("-- it's\nx", "-- it's\n  x")]
    [InlineData("-- c\n'a\nb'\nx", "-- c\n  'a\nb'\n  x")]
    [InlineData("/* a/b it's */\nx", "/* a/b it's */\n  x")]
    [InlineData("/* a * b\n */ 'x\ny'\nz", "/* a * b\n   */ 'x\ny'\n  z")]
    [InlineData("\n/* x *", "\n  /* x *")]
    [InlineData("\nx -", "\n  x -")]
    [InlineData("\nx /", "\n  x /")]
    [InlineData("x - 'a\nb'", "x - 'a\nb'")]
    [InlineData("x / 'a\nb'", "x / 'a\nb'")]
    [InlineData("[a]]\nb]\nc", "[a]]\nb]\n  c")]
    [InlineData("[a]\nb", "[a]\n  b")]
    [InlineData("\"a\"\"\nb\"\n`c\nd`\ne", "\"a\"\"\nb\"\n  `c\nd`\n  e")]
    public void IndentSqlContinuationLines_PadsOnlyNewlinesOutsideLiteralsAndIdentifiers(string sql, string expected)
    {
        Assert.Equal(expected, CodeEmitter.IndentSqlContinuationLines(sql, 2));
    }

    [Theory]
    [InlineData("mysql", "where x = 1 # don't @Ids\nand id in (@Ids)", new[] { "where x = 1 # don't @Ids\nand id in (", "@Ids", ")" })]
    [InlineData("postgres", "where x # @Ids\nand id in (@Ids)", new[] { "where x # ", "@Ids", "\nand id in (", "@Ids", ")" })]
    public void SplitSqlForEach_MySqlHashComment(string dialect, string sql, string[] expected)
    {
        var segments = CodeEmitter.SplitSqlForEach(sql, new() { "Ids" }, dialect);

        Assert.Equal(expected, segments.ConvertAll(s => s.IsEachRef ? "@" + s.Value : s.Value));
    }

    [Theory]
    [InlineData("mysql", "a # don't\nb\nc 'x\ny'", "a # don't\n  b\n  c 'x\ny'")]
    [InlineData("postgres", "a # b\nc", "a # b\n  c")]
    public void IndentSqlContinuationLines_MySqlHashComment(string dialect, string sql, string expected)
    {
        Assert.Equal(expected, CodeEmitter.IndentSqlContinuationLines(sql, 2, dialect));
    }
}

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class MySqlBackslashIndentTests
{
    private static string Schema(string dialect) => @"{
  ""dialect"": """ + dialect + @""",
  ""tables"": {
    ""products"": {
      ""name"": ""products"",
      ""columns"": {
        ""product_id"": { ""name"": ""product_id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""product_name"": { ""name"": ""product_name"", ""dbType"": ""varchar"", ""isNullable"": false }
      }
    }
  }
}";

    private static string RunAndCollectSources(string sql, string dialect)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText("");
        var runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Data.Common.DbConnection).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Collections.Generic.List<>).Assembly.Location),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Data.Common.dll")),
        };

        var compilation = CSharpCompilation.Create("MySqlBackslashIndentTestAssembly",
            new[] { syntaxTree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("db/Products/GetLabeled.sql", sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", Schema(dialect))))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        var result = driver.GetRunResult();
        return string.Join("\n\n", result.Results
            .SelectMany(r => r.GeneratedSources)
            .Select(s => s.SourceText.ToString()));
    }

    private static readonly string Pad = new string(' ', 36);

    [Fact]
    public void MySql_NewlineAfterBackslashQuote_InsideLiteral_NotPadded()
    {
        string sql = "-- @type labeled text\nselect concat(product_name, 'it\\'s\nfine') as labeled\nfrom products";
        string src = RunAndCollectSources(sql, "mysql");

        Assert.Contains("'it\\'s\nfine'", src);
        Assert.DoesNotContain("'it\\'s\n" + Pad + "fine'", src);
        Assert.Contains("\n" + Pad + "from products", src);
    }

    [Fact]
    public void Postgres_BackslashQuote_ClosesLiteral_NextLinePadded()
    {
        string sql = "-- @type labeled text\nselect concat(product_name, 'p\\'\n, 'q') as labeled\nfrom products";
        string src = RunAndCollectSources(sql, "postgres");

        Assert.Contains("'p\\'\n" + Pad + ", 'q'", src);
        Assert.Contains("\n" + Pad + "from products", src);
    }

    [Theory]
    [InlineData("mysql", "'a\\'\nb'\nc", "'a\\'\nb'\n  c")]
    [InlineData("MySQL", "\"a\\\"\nb\"\nc", "\"a\\\"\nb\"\n  c")]
    [InlineData("mysql", "'a\\\\'\nb", "'a\\\\'\n  b")]
    [InlineData("mysql", "`a\\`\nb", "`a\\`\n  b")]
    [InlineData("postgres", "'a\\'\nb'\nc", "'a\\'\n  b'\nc")]
    [InlineData("sqlite", "'a\\'\nb'\nc", "'a\\'\n  b'\nc")]
    [InlineData("sqlserver", "'a\\'\nb'\nc", "'a\\'\n  b'\nc")]
    [InlineData(null, "'a\\'\nb'\nc", "'a\\'\n  b'\nc")]
    public void IndentSqlContinuationLines_BackslashEscapes_MySqlOnly(string? dialect, string sql, string expected)
    {
        Assert.Equal(expected, CodeEmitter.IndentSqlContinuationLines(sql, 2, dialect));
    }

    [Fact]
    public void Postgres_NewlineInLiteralAfterEscapeString_NotPadded()
    {
        string sql = "select product_id\nfrom products\nwhere product_name = E'it\\'s' and product_name <> 'x\ny'";
        string src = RunAndCollectSources(sql, "postgres");

        Assert.Contains("'x\ny'", src);
        Assert.DoesNotContain("'x\n" + Pad + "y'", src);
        Assert.Contains("\n" + Pad + "from products", src);
    }

    [Theory]
    [InlineData("postgres", "E'a\\'\nb'\nc", "E'a\\'\nb'\n  c")]
    [InlineData("postgres", "e'a\\'\nb'\nc", "e'a\\'\nb'\n  c")]
    [InlineData("postgres", "x = E'a\\'s' and y <> 'p\nq'\nz", "x = E'a\\'s' and y <> 'p\nq'\n  z")]
    [InlineData("postgres", "E'a\\\\'\nb", "E'a\\\\'\n  b")]
    [InlineData("postgres", "type'a\\'\nb'\nc", "type'a\\'\n  b'\nc")]
    [InlineData("postgres", "E\"a\\\"\nb", "E\"a\\\"\n  b")]
    [InlineData("mysql", "E'a\\'\nb'\nc", "E'a\\'\nb'\n  c")]
    [InlineData("sqlserver", "E'a\\'\nb'\nc", "E'a\\'\n  b'\nc")]
    [InlineData(null, "E'a\\'\nb'\nc", "E'a\\'\n  b'\nc")]
    public void IndentSqlContinuationLines_PostgresEscapeString(string? dialect, string sql, string expected)
    {
        Assert.Equal(expected, CodeEmitter.IndentSqlContinuationLines(sql, 2, dialect));
    }

    [Fact]
    public void MySql_HashComment_IsIgnored()
    {
        string sql = "select product_id,\n       product_name   # don't show\nfrom products\nwhere product_id = @Id # scoped";
        string src = RunAndCollectSources(sql, "mysql");

        Assert.Contains("# don't show\n" + Pad + "from products", src);
        Assert.Contains("ProductName", src);
    }
}

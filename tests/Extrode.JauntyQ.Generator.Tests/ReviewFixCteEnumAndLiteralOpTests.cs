using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class ReviewFixCteEnumAndLiteralOpTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""postgres"",
  ""enums"": {
    ""order_status"": {
      ""name"": ""order_status"",
      ""members"": [
        { ""value"": ""pending"", ""csharpName"": ""Pending"" },
        { ""value"": ""shipped"", ""csharpName"": ""Shipped"" }
      ]
    }
  },
  ""tables"": {
    ""users"": {
      ""name"": ""users"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true }
      }
    },
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""user_id"": { ""name"": ""user_id"", ""dbType"": ""int"", ""isNullable"": false },
        ""status"": { ""name"": ""status"", ""dbType"": ""order_status"", ""isNullable"": false, ""enumName"": ""order_status"" },
        ""amount"": { ""name"": ""amount"", ""dbType"": ""numeric"", ""isNullable"": false, ""precision"": 10, ""scale"": 2 },
        ""qty"": { ""name"": ""qty"", ""dbType"": ""int"", ""isNullable"": false }
      }
    }
  }
}";

    private static GeneratorDriverRunResult Run(string sql)
    {
        var compilation = CSharpCompilation.Create("ReviewFixTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("db/Review/Q.sql", sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", SchemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    [Fact]
    public void CteLeftJoin_EnumAndDecimalColumn_KeepEnumTypeAndScale()
    {
        var result = Run(
            "with c as (select u.id, o.status, o.amount from users u left join orders o on o.user_id = u.id) " +
            "select c.status, c.amount from c");

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT2007");
        var source = string.Join("\n", result.GeneratedTrees.Select(t => t.GetText().ToString()));
        Assert.Contains("OrderStatus? Status", source);
        Assert.Contains("decimal? Amount", source);
    }

    [Theory]
    [InlineData("qty > 0.5")]
    [InlineData("qty < 1.5")]
    [InlineData("qty <> 2.5")]
    public void IntegerColumn_NonEqualityFractionalLiteral_NoJNT5002(string predicate)
    {
        var result = Run("select orders.id from orders where orders." + predicate);

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT5002");
    }

    [Theory]
    [InlineData("amount > 0.125")]
    [InlineData("amount < 0.125")]
    public void DecimalColumn_NonEqualityExcessScaleLiteral_NoJNT5002(string predicate)
    {
        var result = Run("select orders.id from orders where orders." + predicate);

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT5002");
    }

    [Fact]
    public void DecimalColumn_EqualityExcessScaleLiteral_StillJNT5002()
    {
        var result = Run("select orders.id from orders where orders.amount = 0.125");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT5002");
    }

    [Fact]
    public void IntegerColumn_EqualityFractionalLiteral_StillJNT5002()
    {
        var result = Run("select orders.id from orders where orders.qty = 1.5");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT5002");
    }
}

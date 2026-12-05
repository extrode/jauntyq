using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class QueryValidatorAuditFixTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""memberships"": {
      ""name"": ""memberships"",
      ""columns"": {
        ""tenant_id"": { ""name"": ""tenant_id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""user_id"": { ""name"": ""user_id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""role"": { ""name"": ""role"", ""dbType"": ""varchar"", ""isNullable"": false, ""maxLength"": 50 }
      },
      ""indexes"": []
    },
    ""users"": {
      ""name"": ""users"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""name"": { ""name"": ""name"", ""dbType"": ""varchar"", ""isNullable"": false, ""maxLength"": 100 }
      },
      ""indexes"": []
    },
    ""items"": {
      ""name"": ""items"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""a"": { ""name"": ""a"", ""dbType"": ""int"", ""isNullable"": false },
        ""b"": { ""name"": ""b"", ""dbType"": ""int"", ""isNullable"": false },
        ""code"": { ""name"": ""code"", ""dbType"": ""varchar"", ""isNullable"": false, ""maxLength"": 50 }
      },
      ""indexes"": [
        { ""name"": ""ix_items_ab"", ""columns"": [""a"", ""b""], ""isUnique"": false },
        { ""name"": ""ix_items_code_b"", ""columns"": [""code"", ""b""], ""isUnique"": false }
      ]
    }
  }
}";

    private static GeneratorDriverRunResult Run(string sql)
    {
        var compilation = CSharpCompilation.Create("QueryValidatorAuditFixTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("db/Audit/TestQuery.sql", sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", SchemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    [Fact]
    public void CompositePk_NonLeadingColumnFilter_RaisesJNT8004()
    {
        var result = Run(
            "select memberships.tenant_id, memberships.role\n" +
            "from memberships\n" +
            "where memberships.user_id = @uid");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT8004");
    }

    [Fact]
    public void CompositePk_NonLeadingColumnOrderBy_RaisesJNT8007()
    {
        var result = Run(
            "select memberships.tenant_id, memberships.role\n" +
            "from memberships\n" +
            "order by memberships.user_id");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT8007");
    }

    [Fact]
    public void SingleColumnPk_Filter_IsSilent()
    {
        var result = Run(
            "select users.id, users.name\n" +
            "from users\n" +
            "where users.id = @id");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT8004");
    }

    [Fact]
    public void CompositeIndex_RangeOnLeadingColumn_DoesNotCoverSecondColumnFilter()
    {
        var result = Run(
            "select items.id\n" +
            "from items\n" +
            "where items.a > @x and items.b = @y");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT8004");
    }

    [Fact]
    public void CompositeIndex_LikeOnLeadingColumn_DoesNotCoverSecondColumnOrderBy()
    {
        var result = Run(
            "select items.id\n" +
            "from items\n" +
            "where items.code like @p\n" +
            "order by items.b");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT8007");
    }

    [Fact]
    public void CompositeIndex_EqualityOnLeadingColumn_IsSilent()
    {
        var result = Run(
            "select items.id\n" +
            "from items\n" +
            "where items.a = @x");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT8004");
    }

    [Fact]
    public void CompositeIndex_RangeAfterEqualityPrefix_IsSilent()
    {
        var result = Run(
            "select items.id\n" +
            "from items\n" +
            "where items.a = @x and items.b > @y");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT8004");
    }

    [Fact]
    public void IntegerColumn_FractionalLiteral_RaisesJNT5002()
    {
        var result = Run(
            "select items.id\n" +
            "from items\n" +
            "where items.a = 1.5");

        Assert.Contains(result.Diagnostics, d => d.Id == "JNT5002");
    }

    [Fact]
    public void IntegerColumn_IntegralLiteral_IsSilent()
    {
        var result = Run(
            "select items.id\n" +
            "from items\n" +
            "where items.a = 5");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT5002");
    }
}

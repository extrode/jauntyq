using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class ParameterFacetResolutionTests
{
    private const string MySqlUsersSchemaJson = @"{
  ""dialect"": ""mysql"",
  ""tables"": {
    ""users"": {
      ""name"": ""users"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""nickname"": { ""name"": ""nickname"", ""dbType"": ""varchar"", ""isNullable"": false, ""maxLength"": 20, ""isUnicode"": true }
      }
    }
  }
}";

    private const string PostgresDocsSchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""docs"": {
      ""name"": ""docs"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""integer"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""body"": { ""name"": ""body"", ""dbType"": ""jsonb"", ""isNullable"": false }
      }
    }
  }
}";

    private static string Generate(string schemaJson, string sql, string path, string hintName)
    {
        var compilation = CSharpCompilation.Create("ParameterFacetTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText(path, sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", schemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult().Results[0].GeneratedSources
            .Single(s => s.HintName == hintName)
            .SourceText.ToString();
    }

    [Fact]
    public void MySqlUpdate_TargetAliasQualifiedParameter_KeepsColumnFacets()
    {
        string aliased = Generate(MySqlUsersSchemaJson,
            "update users u set u.nickname = @nick where u.id = @id",
            "db/Users/Rename.sql", "Users.Rename.g.cs");
        string unaliased = Generate(MySqlUsersSchemaJson,
            "update users set nickname = @nick where id = @id",
            "db/Users/Rename.sql", "Users.Rename.g.cs");

        Assert.Contains("exceeds users.nickname max length (20).", unaliased);
        Assert.Contains("exceeds users.nickname max length (20).", aliased);
        Assert.Contains("UTF32.GetByteCount(nick) / 4 > 20", aliased);
    }

    [Fact]
    public void PostgresDelete_TargetAliasQualifiedParameter_BindsAsJsonb()
    {
        string source = Generate(PostgresDocsSchemaJson,
            "delete from docs d where d.body = @b",
            "db/Docs/DeleteByBody.sql", "Docs.DeleteByBody.g.cs");

        Assert.Contains(".NpgsqlDbType = NpgsqlDbType.Jsonb;", source);
    }
}

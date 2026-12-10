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

    private const string SqlServerOrdersSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""legacy_at"": { ""name"": ""legacy_at"", ""dbType"": ""datetime"", ""isNullable"": false }
      }
    }
  }
}";

    private const string SqlServerTwoStampsSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {
    ""legacy"": {
      ""name"": ""legacy"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""stamp"": { ""name"": ""stamp"", ""dbType"": ""datetime"", ""isNullable"": false }
      }
    },
    ""modern"": {
      ""name"": ""modern"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""stamp"": { ""name"": ""stamp"", ""dbType"": ""datetime2"", ""isNullable"": false }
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

    [Theory]
    [InlineData("with r as (select id, legacy_at from orders) select id from r where legacy_at = @at")]
    [InlineData("with r as (select id, legacy_at from orders) select id from r where r.legacy_at = @at")]
    [InlineData("with r (rid, stamp) as (select id, legacy_at from orders) select rid from r where stamp = @at")]
    public void SqlServerDateTimeParameter_ComparedThroughCte_KeepsLegacyDateTime(string sql)
    {
        string source = Generate(SqlServerOrdersSchemaJson, sql,
            "db/Orders/ByLegacy.sql", "Orders.ByLegacy.g.cs");

        Assert.Contains("__p0.DbType = DbType.DateTime;", source);
        Assert.DoesNotContain("DbType.DateTime2", source);
    }

    [Fact]
    public void SqlServerEachDateTimeParameter_ComparedThroughCte_KeepsLegacyDateTime()
    {
        string source = Generate(SqlServerOrdersSchemaJson,
            "-- @each ats\nwith r as (select id, legacy_at from orders) select id from r where legacy_at in (@ats)",
            "db/Orders/ByLegacy.sql", "Orders.ByLegacy.g.cs");

        Assert.Contains("DbType.DateTime;", source);
        Assert.DoesNotContain("DbType.DateTime2", source);
    }

    [Fact]
    public void UnqualifiedParameter_ExposedByTwoCtes_DoesNotTakeTheFirstCte()
    {
        string legacyFirst = Generate(SqlServerTwoStampsSchemaJson,
            "with l as (select stamp from legacy), m as (select stamp from modern) select l.stamp as seen from l cross join m where stamp = @at",
            "db/Legacy/ByStamp.sql", "Legacy.ByStamp.g.cs");
        string modernFirst = Generate(SqlServerTwoStampsSchemaJson,
            "with m as (select stamp from modern), l as (select stamp from legacy) select l.stamp as seen from m cross join l where stamp = @at",
            "db/Legacy/ByStamp.sql", "Legacy.ByStamp.g.cs");

        Assert.Contains("__p0.DbType = DbType.DateTime2;", legacyFirst);
        Assert.DoesNotContain("__p0.DbType = DbType.DateTime;", legacyFirst);
        Assert.Contains("__p0.DbType = DbType.DateTime2;", modernFirst);
        Assert.DoesNotContain("__p0.DbType = DbType.DateTime;", modernFirst);
    }

    [Fact]
    public void UnqualifiedParameter_ExposedByOneCte_ResolvesThroughIt()
    {
        string source = Generate(SqlServerTwoStampsSchemaJson,
            "with l as (select stamp from legacy), m as (select id from modern) select l.stamp as seen from l cross join m where stamp = @at",
            "db/Legacy/ByStamp.sql", "Legacy.ByStamp.g.cs");

        Assert.Contains("__p0.DbType = DbType.DateTime;", source);
    }
}

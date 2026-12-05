using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

[Trait("Category", "AuditRegression")]
public class ProjectionAuditFixTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""users"": {
      ""name"": ""users"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""username"": { ""name"": ""username"", ""dbType"": ""varchar"", ""isNullable"": false },
        ""first_name"": { ""name"": ""first_name"", ""dbType"": ""varchar"", ""isNullable"": false },
        ""hashed_passphrase"": { ""name"": ""hashed_passphrase"", ""dbType"": ""varchar"", ""isNullable"": true },
        ""disabled_at"": { ""name"": ""disabled_at"", ""dbType"": ""timestamp"", ""isNullable"": true },
        ""created_at"": { ""name"": ""created_at"", ""dbType"": ""timestamp"", ""isNullable"": false }
      }
    },
    ""email_addresses"": {
      ""name"": ""email_addresses"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""user_id"": { ""name"": ""user_id"", ""dbType"": ""int"", ""isNullable"": false },
        ""value"": { ""name"": ""value"", ""dbType"": ""varchar"", ""isNullable"": false },
        ""created_at"": { ""name"": ""created_at"", ""dbType"": ""timestamp"", ""isNullable"": false }
      }
    }
  }
}";

    private static (GeneratorDriverRunResult result, Compilation compilation) Run(
        string sql, string sqlFilePath, string schemaJson = SchemaJson)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText("");
        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Data.Common.DbConnection).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Collections.Generic.List<>).Assembly.Location),
        };
        var runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var additionalRefs = new[]
        {
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Data.Common.dll")),
        };

        var compilation = CSharpCompilation.Create("TestAssembly",
            new[] { syntaxTree },
            references.Concat(additionalRefs),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new JauntyQGenerator();
        var driver = CSharpGeneratorDriver.Create(generator)
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText(sqlFilePath, sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", schemaJson)
            ))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);
        return (driver.GetRunResult(), outputCompilation);
    }

    private static string GetSource(GeneratorDriverRunResult result, string hintSubstring)
    {
        foreach (var tree in result.GeneratedTrees)
            if (tree.FilePath.Contains(hintSubstring))
                return tree.GetText().ToString();
        throw new System.Exception("No generated tree matching '" + hintSubstring + "'. Available: " +
            string.Join(", ", result.GeneratedTrees.Select(t => t.FilePath)));
    }

    private static void AssertNoErrors(GeneratorDriverRunResult result) =>
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

    [Fact]
    public void CteBodyLeftJoin_OptionalSideColumn_IsNullable()
    {
        var sql =
            "with c as (select u.id, e.value from users u left join email_addresses e on e.user_id = u.id) " +
            "select c.id, c.value from c";
        var (result, _) = Run(sql, "db/Users/GetWithOptionalEmail.sql");

        AssertNoErrors(result);
        var source = GetSource(result, "Users.GetWithOptionalEmail.g.cs");
        Assert.Contains("int Id", source);
        Assert.Contains("string? Value", source);
        Assert.DoesNotContain("string Value", source);
    }

    [Fact]
    public void CteBodyInnerJoin_ColumnStaysNonNullable()
    {
        var sql =
            "with c as (select u.id, e.value from users u inner join email_addresses e on e.user_id = u.id) " +
            "select c.id, c.value from c";
        var (result, _) = Run(sql, "db/Users/GetWithRequiredEmail.sql");

        AssertNoErrors(result);
        var source = GetSource(result, "Users.GetWithRequiredEmail.g.cs");
        Assert.Contains("int Id", source);
        Assert.Contains("string Value", source);
        Assert.DoesNotContain("string? Value", source);
    }

    [Fact]
    public void NestedCte_RespectsTableAlias_WhenTwoCtesShareColumnName()
    {
        var sql =
            "with a as (select id as x from users), " +
            "b as (select username as x from users), " +
            "c as (select b.x from a inner join b on a.x = 1) " +
            "select c.x from c";
        var (result, _) = Run(sql, "db/Users/GetDisambiguatedCte.sql");

        AssertNoErrors(result);
        var source = GetSource(result, "Users.GetDisambiguatedCte.g.cs");
        Assert.Contains("string X", source);
        Assert.DoesNotContain("int X", source);
    }

    [Fact]
    public void SingleNestedCte_StillResolves()
    {
        var sql =
            "with a as (select id from users), " +
            "b as (select id from a) " +
            "select b.id from b where b.id = @id";
        var (result, _) = Run(sql, "db/Users/GetSingleNestedCte.sql");

        AssertNoErrors(result);
        var source = GetSource(result, "Users.GetSingleNestedCte.g.cs");
        Assert.Contains("int Id", source);
        Assert.DoesNotContain("object Id", source);
    }

    [Fact]
    public void ExpressionColumnAliasedToTableColumn_DoesNotUseCanonicalRowType()
    {
        var sql =
            "-- @type id varchar\n" +
            "select (id) as id, user_id, value, created_at from email_addresses where id = @id";
        var (result, _) = Run(sql, "db/Emails/GetCastRow.sql");

        AssertNoErrors(result);
        var source = GetSource(result, "Emails.GetCastRow.g.cs");
        Assert.Contains("string? Id", source);
        Assert.DoesNotMatch(@"\bEmailAddress\b", source);
    }

    [Fact]
    public void PlainFullTableProjection_StillUsesCanonicalRowType()
    {
        var sql =
            "select id, user_id, value, created_at from email_addresses where id = @id";
        var (result, _) = Run(sql, "db/Emails/GetRow.sql");

        AssertNoErrors(result);
        var source = GetSource(result, "Emails.GetRow.g.cs");
        Assert.Matches(@"\bEmailAddress\b", source);
    }
}

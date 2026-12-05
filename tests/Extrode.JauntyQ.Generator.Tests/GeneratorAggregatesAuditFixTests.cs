using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

[Trait("Category", "AuditRegression")]
public class GeneratorAggregatesAuditFixTests
{
    private static (GeneratorDriverRunResult result, Compilation compilation) Run(
        string schemaJson,
        bool autoCrud = false,
        params (string path, string content)[] sqlFiles)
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
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.Tasks.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(typeof(Microsoft.Data.SqlClient.SqlConnection).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(MySqlConnector.MySqlConnection).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Collections.NonGeneric.dll")),
        };

        var compilation = CSharpCompilation.Create("GeneratorAggregatesAuditFixAssembly",
            new[] { syntaxTree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var texts = new List<AdditionalText>
        {
            new InMemoryAdditionalText("schema/jaunty.schema.json", schemaJson)
        };
        foreach (var (path, content) in sqlFiles)
            texts.Add(new InMemoryAdditionalText(path, content));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.CreateRange(texts))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: autoCrud));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);
        return (driver.GetRunResult(), outputCompilation);
    }

    private static string? TryGetSource(GeneratorDriverRunResult result, string hintSuffix)
    {
        foreach (var tree in result.GeneratedTrees)
        {
            if (tree.FilePath.EndsWith(hintSuffix, StringComparison.OrdinalIgnoreCase))
                return tree.ToString();
        }
        return null;
    }

    private static void AssertCompiles(Compilation compilation) =>
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

    [Fact]
    public void FunctionsOnlySchema_WithAutoCrudOffAndNoSqlFiles_EmitsJauntyDbWithFunctions()
    {
        string schemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {},
  ""foreignKeys"": [],
  ""functions"": {
    ""calc_tax(decimal,decimal)"": {
      ""name"": ""calc_tax"",
      ""schema"": ""dbo"",
      ""params"": [
        { ""name"": ""amount"", ""dbType"": ""decimal"", ""isNullable"": false },
        { ""name"": ""rate"", ""dbType"": ""decimal"", ""isNullable"": false }
      ],
      ""returnType"": { ""dbType"": ""decimal"", ""isNullable"": true }
    }
  }
}";

        var (result, compilation) = Run(schemaJson, autoCrud: false);

        var db = TryGetSource(result, "JauntyDb.g.cs");
        Assert.NotNull(db);
        Assert.Contains("public FunctionAccessor Functions =>", db);
        Assert.Contains("public sealed class FunctionAccessor", db);
        AssertCompiles(compilation);
    }

    [Fact]
    public void EmptySchema_WithAutoCrudOffAndNoSqlFiles_EmitsNoJauntyDb()
    {
        string schemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {},
  ""foreignKeys"": [],
  ""functions"": {}
}";

        var (result, compilation) = Run(schemaJson, autoCrud: false);

        Assert.Null(TryGetSource(result, "JauntyDb.g.cs"));
        AssertCompiles(compilation);
    }

    [Fact]
    public void EnumCollidingWithSqlFolderEntityName_ReportsJnt2017()
    {
        string schemaJson = @"{
  ""dialect"": ""postgres"",
  ""enums"": {
    ""reporting"": {
      ""name"": ""reporting"",
      ""members"": [
        { ""value"": ""pending"", ""csharpName"": ""Pending"" }
      ]
    }
  },
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""status"": { ""name"": ""status"", ""dbType"": ""reporting"", ""isNullable"": false, ""enumName"": ""reporting"" }
      }
    }
  }
}";

        var (result, _) = Run(schemaJson, autoCrud: false, ("db/Reporting/GetSummary.sql", "SELECT o.id FROM orders o"));

        var diag = Assert.Single(result.Diagnostics, d => d.Id == "JNT2017");
        Assert.Equal(DiagnosticSeverity.Error, diag.Severity);
        Assert.Contains("Reporting", diag.GetMessage());
    }

    [Fact]
    public void EnumCollidingWithReservedGeneratedTypeName_ReportsJnt2017()
    {
        string schemaJson = @"{
  ""dialect"": ""postgres"",
  ""enums"": {
    ""db_command"": {
      ""name"": ""db_command"",
      ""members"": [
        { ""value"": ""text"", ""csharpName"": ""Text"" }
      ]
    }
  },
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""cmd"": { ""name"": ""cmd"", ""dbType"": ""db_command"", ""isNullable"": false, ""enumName"": ""db_command"" }
      }
    }
  }
}";

        var (result, _) = Run(schemaJson, autoCrud: false);

        var diag = Assert.Single(result.Diagnostics, d => d.Id == "JNT2017");
        Assert.Equal(DiagnosticSeverity.Error, diag.Severity);
        Assert.Contains("DbCommand", diag.GetMessage());
    }

    [Fact]
    public void NonCollidingEnumWithSqlFolderAndReservedNamesPresent_NoJnt2017()
    {
        string schemaJson = @"{
  ""dialect"": ""postgres"",
  ""enums"": {
    ""order_status"": {
      ""name"": ""order_status"",
      ""members"": [
        { ""value"": ""pending"", ""csharpName"": ""Pending"" }
      ]
    }
  },
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""status"": { ""name"": ""status"", ""dbType"": ""order_status"", ""isNullable"": false, ""enumName"": ""order_status"" }
      }
    }
  }
}";

        var (result, compilation) = Run(schemaJson, autoCrud: false, ("db/Reporting/GetSummary.sql", "SELECT o.id FROM orders o"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT2017");
        AssertCompiles(compilation);
    }
}

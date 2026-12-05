using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

/// <summary>
/// A trailing nullable-column parameter gets `= default` only when its C# type
/// is itself nullable (`int?`); a non-nullable reference type (`string`) gets
/// none, since `string x = default` is CS8625 under Nullable enable.
/// </summary>
public class NullableDefaultParamTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""items"": {
      ""name"": ""items"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""integer"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""label"": { ""name"": ""label"", ""dbType"": ""text"", ""isNullable"": true },
        ""qty"": { ""name"": ""qty"", ""dbType"": ""integer"", ""isNullable"": true }
      }
    }
  }
}";

    private const string Sql = "-- @params label:string, qty:int?\ninsert into items (label, qty) values (@label, @qty)";

    [Fact]
    public void TrailingNullableTextAndInt_NoCS8625_AndTextStaysRequired()
    {
        var compilation = CSharpCompilation.Create("NullableDefaultParamSeed",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("db/Items/Add.sql", Sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", SchemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        var sources = driver.GetRunResult().Results[0].GeneratedSources;

        string all = string.Join("\n", sources.Select(s => s.SourceText.ToString()));
        Assert.Contains("public int Add(string label, int? qty = default)", all);
        Assert.DoesNotContain("string label = default", all);

        string runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var refs = new[] { "System.Runtime.dll", "System.Data.Common.dll", "System.Collections.dll", "System.Linq.dll",
                "System.Threading.dll", "System.ComponentModel.Primitives.dll", "System.Net.Primitives.dll", "netstandard.dll" }
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, f)))
            .Append(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location));
        var emitted = CSharpCompilation.Create("NullableDefaultParamEmitted",
            sources.Select(s => CSharpSyntaxTree.ParseText(s.SourceText.ToString())),
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var bad = emitted.GetDiagnostics().Where(d => d.Id == "CS8625" || d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(bad.Count == 0, string.Join("\n", bad.Select(e => e.ToString())));
    }
}

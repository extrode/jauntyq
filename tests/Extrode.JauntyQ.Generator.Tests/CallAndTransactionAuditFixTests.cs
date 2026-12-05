using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

[Trait("Category", "AuditRegression")]
public class CallAndTransactionAuditFixTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {},
  ""procedures"": {
    ""GetOrdersByCustomer"": {
      ""name"": ""GetOrdersByCustomer"",
      ""params"": [ { ""name"": ""CustomerId"", ""dbType"": ""nchar"", ""direction"": ""In"", ""isNullable"": false, ""maxLength"": 5 } ],
      ""results"": [
        { ""name"": ""OrderId"", ""dbType"": ""int"", ""isNullable"": false }
      ]
    }
  }
}";

    private static GeneratorDriverRunResult Run(string sql, string path)
    {
        var compilation = CSharpCompilation.Create("CallAuditFixTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText(path, sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", SchemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    [Theory]
    [InlineData("-- @allow-unindexed legacy scan\n", "@allow-unindexed")]
    [InlineData("-- @allow-sort small table\n", "@allow-sort")]
    [InlineData("-- @unscoped admin query\n", "@unscoped")]
    [InlineData("-- @mirrors Orders.GetOrdersByCustomer\n", "@mirrors")]
    [InlineData("-- @allow-n-plus-one bounded loop\n", "@allow-n-plus-one")]
    public void Call_CombinedWithAuditDirectives_ReportsJNT3003NamingDirective(string directiveLine, string expectedDirectiveName)
    {
        var result = Run(
            "-- @call GetOrdersByCustomer\n" + directiveLine,
            "db/Orders/ConflictAuditDirective.sql");

        var diag = Assert.Single(result.Results[0].Diagnostics, d => d.Id == "JNT3003");
        Assert.Contains(expectedDirectiveName, diag.GetMessage());
        Assert.DoesNotContain(result.Results[0].GeneratedSources,
            s => s.HintName.Contains("ConflictAuditDirective"));
    }

    [Fact]
    public void Call_Alone_ReportsNoJNT3003()
    {
        var result = Run(
            "-- @call GetOrdersByCustomer\n",
            "db/Orders/GetOrdersByCustomer.sql");

        Assert.DoesNotContain(result.Results[0].Diagnostics, d => d.Id == "JNT3003");
        Assert.Contains(result.Results[0].GeneratedSources,
            s => s.HintName == "Orders.GetOrdersByCustomer.g.cs");
    }

    [Fact]
    public void EmitJauntyDb_TransactionEnd_DisposesInsideTryAndCleansUpInFinally()
    {
        string source = CodeEmitter.EmitJauntyDb(Array.Empty<string>());

        Assert.Matches(
            new Regex(
                @"private\s+void\s+End\s*\(\s*\)\s*\{\s*try\s*\{\s*_inner!\.Dispose\(\);\s*\}\s*finally\s*\{\s*_inner\s*=\s*null;\s*_db\.EndTransaction\(\);\s*\}\s*\}",
                RegexOptions.Singleline),
            source);
    }

    [Fact]
    public void EmitJauntyDb_WithTryFinallyInTransactionEnd_CompilesCleanly()
    {
        string source = CodeEmitter.EmitJauntyDb(Array.Empty<string>());
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Data.Common.DbConnection).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Collections.Generic.List<>).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Data.Common.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Threading.Tasks.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
        };

        var compilation = CSharpCompilation.Create(
            "JauntyDbTryFinallyCompileCheck",
            new[] { CSharpSyntaxTree.ParseText(source) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var ms = new MemoryStream();
        var emitResult = compilation.Emit(ms);
        Assert.True(emitResult.Success, string.Join("\n", emitResult.Diagnostics));
    }
}

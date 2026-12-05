using System.Collections.Immutable;
using System.Linq;
using Extrode.JauntyQ.Generator;
using Extrode.JauntyQ.Schema;
using Extrode.JauntyQ.SqlParser;
using Extrode.JauntyQ.SqlParser.IR;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

[Trait("Category", "AuditRegression")]
public class EmitterValidatorAuditFixTests
{
    private const string PrecisionSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {},
  ""procedures"": {
    ""GetOversizedPrecision"": {
      ""name"": ""GetOversizedPrecision"",
      ""params"": [
        { ""name"": ""OrderId"", ""dbType"": ""int"", ""direction"": ""In"", ""isNullable"": false },
        { ""name"": ""Amount"", ""dbType"": ""decimal"", ""direction"": ""Out"", ""isNullable"": false, ""precision"": 300, ""scale"": 2 }
      ],
      ""results"": []
    },
    ""GetStandardPrecision"": {
      ""name"": ""GetStandardPrecision"",
      ""params"": [
        { ""name"": ""OrderId"", ""dbType"": ""int"", ""direction"": ""In"", ""isNullable"": false },
        { ""name"": ""Amount"", ""dbType"": ""decimal"", ""direction"": ""Out"", ""isNullable"": false, ""precision"": 18, ""scale"": 2 }
      ],
      ""results"": []
    },
    ""GetOrdersWithoutCommandTypeParam"": {
      ""name"": ""GetOrdersWithoutCommandTypeParam"",
      ""params"": [
        { ""name"": ""OrderId"", ""dbType"": ""int"", ""direction"": ""In"", ""isNullable"": false }
      ],
      ""results"": [
        { ""name"": ""OrderId"", ""dbType"": ""int"", ""isNullable"": false }
      ]
    }
  }
}";

    private const string OrdersSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""status"": { ""name"": ""status"", ""dbType"": ""int"", ""isNullable"": false }
      }
    }
  },
  ""procedures"": {}
}";

    private static DatabaseSchema CreateTestSchema()
    {
        return new DatabaseSchema
        {
            Tables = new Dictionary<string, TableSchema>
            {
                ["users"] = new TableSchema
                {
                    Name = "users",
                    Columns = new Dictionary<string, ColumnSchema>
                    {
                        ["id"] = new ColumnSchema { Name = "id", DbType = "int", IsNullable = false },
                        ["user_id"] = new ColumnSchema { Name = "user_id", DbType = "int", IsNullable = false }
                    }
                }
            }
        };
    }

    private static QueryModel ParseSql(string sql, string name = "TestQuery")
    {
        var tokens = SqlTokenizer.Tokenize(sql);
        return SqlParser.SqlParser.Parse(tokens, name);
    }

    private static GeneratorDriverRunResult RunProc(string sql, string path, string schemaJson = PrecisionSchemaJson)
    {
        var compilation = CSharpCompilation.Create("EmitterValidatorAuditFixTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText(path, sql),
                new InMemoryAdditionalText("schema/jaunty.schema.json", schemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    private static string AllSources(GeneratorDriverRunResult result) =>
        string.Join("\n\n", result.Results[0].GeneratedSources.Select(s => s.SourceText.ToString()));

    private static readonly System.Collections.Generic.List<MetadataReference> BaseReferences = BuildBaseReferences();

    private static System.Collections.Generic.List<MetadataReference> BuildBaseReferences()
    {
        string runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return new()
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Data.Common.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Linq.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.Tasks.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "netstandard.dll")),
        };
    }

    [Fact]
    public void DuplicateParameterCaseInsensitive_JNT4004()
    {
        var query = ParseSql("select id from users where id = @id and user_id = @Id");

        var errors = QueryValidator.Validate(query, CreateTestSchema());

        Assert.Contains(errors, e => e.Code == "JNT4004");
    }

    [Fact]
    public void DistinctParametersCaseInsensitive_NoJNT4004()
    {
        var query = ParseSql("select id from users where id = @id and user_id = @userId");

        var errors = QueryValidator.Validate(query, CreateTestSchema());

        Assert.DoesNotContain(errors, e => e.Code == "JNT4004");
    }

    [Fact]
    public void OutParamPrecisionOutOfByteRange_OmitsPrecisionAndKeepsScale()
    {
        var result = RunProc("-- @call GetOversizedPrecision\n", "db/Orders/GetOversizedPrecision.sql");
        string src = AllSources(result);

        Assert.DoesNotContain(".Precision = 300;", src);
        Assert.Contains(".Scale = 2;", src);
    }

    [Fact]
    public void OutParamPrecisionInByteRange_EmitsPrecisionAndScale()
    {
        var result = RunProc("-- @call GetStandardPrecision\n", "db/Orders/GetStandardPrecision.sql");
        string src = AllSources(result);

        Assert.Contains(".Precision = 18;", src);
        Assert.Contains(".Scale = 2;", src);
    }

    private static void AssertProcQueryCompiles(string sql, string path, string assemblyName)
    {
        var result = RunProc(sql, path, OrdersSchemaJson);
        string src = AllSources(result);

        Assert.Contains(".StoredProcedure;", src);

        var allTrees = result.Results[0].GeneratedSources
            .Select(s => CSharpSyntaxTree.ParseText(s.SourceText.ToString()))
            .ToList();
        var compilation = CSharpCompilation.Create(assemblyName,
            allTrees,
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0,
            "generated @proc code with CommandType parameter failed to compile:\n" +
            string.Join("\n", errors.Select(e => e.ToString())));
    }

    [Fact]
    public void ProcSelectWithCommandTypeParam_CompilesAndQualifiesCommandType()
    {
        AssertProcQueryCompiles(
            "-- @proc\nSELECT id FROM orders WHERE status = @CommandType",
            "db/Orders/GetByStatus.sql",
            "ProcSelectCommandTypeCollisionEmittedCode");
    }

    [Fact]
    public void ProcUpdateWithCommandTypeParam_CompilesAndQualifiesCommandType()
    {
        AssertProcQueryCompiles(
            "-- @proc\nUPDATE orders SET status = @CommandType WHERE id = @id",
            "db/Orders/SetStatus.sql",
            "ProcUpdateCommandTypeCollisionEmittedCode");
    }

    [Fact]
    public void ProcWithoutCommandTypeParam_KeepsBareCommandTypeStoredProcedure()
    {
        var result = RunProc("-- @call GetOrdersWithoutCommandTypeParam\n", "db/Orders/GetOrdersWithoutCommandTypeParam.sql");
        string src = AllSources(result);

        Assert.Contains("__cmd.CommandType = CommandType.StoredProcedure;", src);
    }
}

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

/// <summary>
/// Tier 5: PostgreSQL emits NpgsqlParameter&lt;T&gt;.TypedValue - the value
/// stays strongly typed through the ADO.NET boundary (no per-parameter
/// boxing). The generated output is COMPILED against the real Npgsql
/// assembly to prove the emitted API surface exists.
/// </summary>
public class NpgsqlTypedParamTests
{
    private const string PostgresSchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""products"": {
      ""name"": ""products"",
      ""columns"": {
        ""product_id"": { ""name"": ""product_id"", ""dbType"": ""integer"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""product_name"": { ""name"": ""product_name"", ""dbType"": ""character varying"", ""isNullable"": false, ""maxLength"": 40, ""isUnicode"": true },
        ""unit_price"": { ""name"": ""unit_price"", ""dbType"": ""numeric"", ""isNullable"": true, ""precision"": 10, ""scale"": 2 }
      }
    }
  }
}";

    private static GeneratorDriverRunResult Run(string schemaJson, string sql, string path = "db/Products/TestQuery.sql")
    {
        var compilation = CSharpCompilation.Create("NpgsqlTypedTestAssembly",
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

    private static string QuerySource(GeneratorDriverRunResult result, string hintName = "Products.TestQuery.g.cs") =>
        result.Results[0].GeneratedSources
            .Single(s => s.HintName == hintName)
            .SourceText.ToString();

    [Fact]
    public void PostgresDialect_EmitsTypedParameters_NoBoxing()
    {
        var result = Run(PostgresSchemaJson,
            "select product_id, product_name\nfrom products\nwhere products.product_id = @product_id and products.unit_price > @unit_price");
        string source = QuerySource(result);

        // non-nullable value types keep the fast generic TypedValue path (no boxing)
        Assert.Contains("new NpgsqlParameter<int> { ParameterName = \"@product_id\", TypedValue = product_id }", source);

        // nullable params use a plain NpgsqlParameter with a pinned DbType so a
        // null value still resolves a wire type; the value coalesces to DBNull
        // (NpgsqlParameter<T> cannot carry a null typed value - Npgsql throws
        // "must have either its DbType ... or its Value set")
        Assert.Contains(".Value = (object?)unit_price ?? DBNull.Value;", source);
        Assert.Contains(".DbType = DbType.Decimal;", source);
        Assert.DoesNotContain("NpgsqlParameter<decimal?>", source);

        // the classic ADO CreateParameter/Size path stays out of the postgres output
        Assert.DoesNotContain("cmd.CreateParameter()", source);
        Assert.DoesNotContain(".Size =", source); // OID-typed protocol: no plan-cache-by-length concern
    }

    [Fact]
    public void PostgresNullableStringParam_CoalescesToDBNull()
    {
        // Repro of the live epass bug: a nullable string param bound null threw
        // "Parameter '@...' must have either its DbType ... or its Value set".
        var result = Run(PostgresSchemaJson,
            "insert into products (product_name, unit_price)\nvalues (@product_name, @unit_price)");
        string source = QuerySource(result);

        // product_name (nullable-capable reference type) must not use the generic
        // typed path and must coalesce null to DBNull with a resolved DbType
        Assert.DoesNotContain("NpgsqlParameter<string>", source);
        Assert.Contains(".Value = (object?)product_name ?? DBNull.Value;", source);
        Assert.Contains(".DbType = DbType.String;", source);
    }

    [Fact]
    public void PostgresCrud_TypedParameters_GuardsStillEmitted()
    {
        var result = Run(PostgresSchemaJson,
            "insert into products (product_name, unit_price)\nvalues (@product_name, @unit_price)");
        string source = QuerySource(result);

        // string params take the null-safe plain-parameter path (a null typed
        // value on NpgsqlParameter<T> has no resolved wire type), but a resolved
        // DbType is still pinned so non-null and null values both bind
        Assert.Contains(".DbType = DbType.String;", source);
        Assert.DoesNotContain("NpgsqlParameter<string>", source);
        // value safety is dialect-independent; postgres counts code points
        Assert.Contains("if (product_name.Length > 40 && global::System.Text.Encoding.UTF32.GetByteCount(product_name) / 4 > 40)", source);
    }

    [Fact]
    public void GeneratedPostgresCode_CompilesAgainstRealNpgsql()
    {
        var result = Run(PostgresSchemaJson,
            "insert into products (product_name, unit_price)\nvalues (@product_name, @unit_price)");
        string source = QuerySource(result);

        string runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Data.Common.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "netstandard.dll")),
            MetadataReference.CreateFromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
        };

        // entity core supplies _conn/_db; shape guard supplies the validator type
        var extraSources = result.Results[0].GeneratedSources
            .Where(s => s.HintName is "Products.Core.g.cs" or "JauntyDb.g.cs" or "JauntyQShapeGuard.g.cs")
            .Select(s => CSharpSyntaxTree.ParseText(s.SourceText.ToString()))
            .ToList();
        extraSources.Add(CSharpSyntaxTree.ParseText(source));

        var compilation = CSharpCompilation.Create("NpgsqlEmittedCode",
            extraSources,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        Assert.True(errors.Count == 0,
            "generated postgres code failed to compile against Npgsql:\n" +
            string.Join("\n", errors.Select(e => e.ToString())));
    }

    // "time with time zone" maps to System.DateTimeOffset (task #26/#30).
    // IsNonNullableValueType/MapCSharpTypeToAdoDbType (CodeEmitter.Part4.cs)
    // didn't know DateTimeOffset: a non-nullable timetz parameter missed the
    // NpgsqlParameter<T> TypedValue fast path (perf regression, not a compile
    // error), and a nullable one silently skipped the DbType pin, which would
    // throw "Parameter '@...' must have either its DbType ... or its Value
    // set" at runtime the moment the parameter is bound null.
    private const string PostgresDateTimeOffsetSchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""events"": {
      ""name"": ""events"",
      ""columns"": {
        ""event_id"": { ""name"": ""event_id"", ""dbType"": ""integer"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""observed_at"": { ""name"": ""observed_at"", ""dbType"": ""time with time zone"", ""isNullable"": false },
        ""resolved_at"": { ""name"": ""resolved_at"", ""dbType"": ""time with time zone"", ""isNullable"": true }
      }
    }
  }
}";

    [Fact]
    public void PostgresDateTimeOffsetParam_NonNullable_UsesTypedValueFastPath_Nullable_PinsDbType()
    {
        var result = Run(PostgresDateTimeOffsetSchemaJson,
            "insert into events (observed_at, resolved_at)\nvalues (@observed_at, @resolved_at)",
            "db/Events/Insert.sql");
        string source = QuerySource(result, "Events.Insert.g.cs");

        Assert.Contains("new NpgsqlParameter<DateTimeOffset> { ParameterName = \"@observed_at\", TypedValue = observed_at }", source);

        Assert.DoesNotContain("NpgsqlParameter<DateTimeOffset?>", source);
        Assert.Contains(".Value = (object?)resolved_at ?? DBNull.Value;", source);
        Assert.Contains(".DbType = DbType.DateTimeOffset;", source);
    }

    [Fact]
    public void GeneratedPostgresDateTimeOffsetCode_CompilesAgainstRealNpgsql()
    {
        var result = Run(PostgresDateTimeOffsetSchemaJson,
            "insert into events (observed_at, resolved_at)\nvalues (@observed_at, @resolved_at)",
            "db/Events/Insert.sql");
        string source = QuerySource(result, "Events.Insert.g.cs");

        string runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Data.Common.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "netstandard.dll")),
            MetadataReference.CreateFromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
        };

        var extraSources = result.Results[0].GeneratedSources
            .Where(s => s.HintName is "Events.Core.g.cs" or "JauntyDb.g.cs" or "JauntyQShapeGuard.g.cs")
            .Select(s => CSharpSyntaxTree.ParseText(s.SourceText.ToString()))
            .ToList();
        extraSources.Add(CSharpSyntaxTree.ParseText(source));

        var compilation = CSharpCompilation.Create("NpgsqlDateTimeOffsetEmittedCode",
            extraSources,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        Assert.True(errors.Count == 0,
            "generated postgres code with a DateTimeOffset parameter failed to compile against Npgsql:\n" +
            string.Join("\n", errors.Select(e => e.ToString())));
    }

    private const string PostgresJsonSchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""order_id"": { ""name"": ""order_id"", ""dbType"": ""integer"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""metadata"": { ""name"": ""metadata"", ""dbType"": ""jsonb"", ""isNullable"": false },
        ""extra"": { ""name"": ""extra"", ""dbType"": ""json"", ""isNullable"": true }
      }
    }
  }
}";

    [Fact]
    public void PostgresJsonColumns_BindAsJsonNotText()
    {
        var result = Run(PostgresJsonSchemaJson,
            "insert into orders (metadata, extra)\nvalues (@metadata, @extra)",
            "db/Orders/Insert.sql");
        string source = QuerySource(result, "Orders.Insert.g.cs");

        Assert.Contains(".NpgsqlDbType = NpgsqlDbType.Jsonb;", source);
        Assert.Contains(".NpgsqlDbType = NpgsqlDbType.Json;", source);
        Assert.DoesNotContain(".DbType = DbType.String;", source);
    }

    [Fact]
    public void SqlServerDateTime2Column_BindsAsDateTime2_LegacyDateTimeColumnKeepsDateTime()
    {
        const string sqlServerSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""order_id"": { ""name"": ""order_id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""created_at"": { ""name"": ""created_at"", ""dbType"": ""datetime2"", ""isNullable"": false },
        ""legacy_at"": { ""name"": ""legacy_at"", ""dbType"": ""datetime"", ""isNullable"": true }
      }
    }
  }
}";
        var result = Run(sqlServerSchemaJson,
            "insert into orders (created_at, legacy_at)\nvalues (@created_at, @legacy_at)",
            "db/Orders/Insert.sql");
        string source = QuerySource(result, "Orders.Insert.g.cs");

        Assert.Contains("__p0.DbType = DbType.DateTime2;", source);
        Assert.Contains("__p1.DbType = DbType.DateTime;", source);
    }

    [Fact]
    public void SqlServerDialect_KeepsUntypedPathWithSizing()
    {
        const string sqlServerSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {
    ""products"": {
      ""name"": ""products"",
      ""columns"": {
        ""product_id"": { ""name"": ""product_id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""product_name"": { ""name"": ""product_name"", ""dbType"": ""nvarchar"", ""isNullable"": false, ""maxLength"": 40, ""isUnicode"": true }
      }
    }
  }
}";
        var result = Run(sqlServerSchemaJson,
            "select product_id\nfrom products\nwhere products.product_name = @product_name");
        string source = QuerySource(result);

        Assert.Contains("cmd.CreateParameter()", source);
        Assert.Contains(".DbType = DbType.String", source);
        Assert.Contains(".Size = product_name.Length > 40 ? product_name.Length : 40;", source);
        Assert.DoesNotContain("NpgsqlParameter", source);
    }
}

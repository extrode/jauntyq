using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class ResultDirectiveTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""products"": {
      ""name"": ""products"",
      ""columns"": {
        ""product_id"": { ""name"": ""product_id"", ""dbType"": ""integer"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""product_name"": { ""name"": ""product_name"", ""dbType"": ""text"", ""isNullable"": false },
        ""price"": { ""name"": ""price"", ""dbType"": ""numeric"", ""isNullable"": false },
        ""added_at"": { ""name"": ""added_at"", ""dbType"": ""timestamp"", ""isNullable"": true }
      }
    }
  }
}";

    private const string SqlServerSchemaJson = @"{
  ""dialect"": ""sqlserver"",
  ""tables"": {
    ""products"": {
      ""name"": ""products"",
      ""columns"": {
        ""product_id"": { ""name"": ""product_id"", ""dbType"": ""int"", ""isNullable"": false, ""isPrimaryKey"": true, ""isIdentity"": true },
        ""product_name"": { ""name"": ""product_name"", ""dbType"": ""nvarchar"", ""isNullable"": false, ""maxLength"": 40 }
      }
    }
  }
}";

    private const string UserTypes = @"namespace MyApp.Dto
{
    public class ProductCard
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = """";
    }
}";

    private static GeneratorDriverRunResult Run(params (string Path, string Sql)[] files)
        => RunWith(SchemaJson, files);

    private static GeneratorDriverRunResult RunWith(string schemaJson, params (string Path, string Sql)[] files)
    {
        var compilation = CSharpCompilation.Create("ResultDirectiveTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var texts = files.Select(f => (AdditionalText)new InMemoryAdditionalText(f.Path, f.Sql))
            .Append(new InMemoryAdditionalText("schema/jaunty.schema.json", schemaJson))
            .ToImmutableArray();

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(texts)
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    private static string? Source(GeneratorDriverRunResult result, string hintName) =>
        result.Results[0].GeneratedSources.FirstOrDefault(s => s.HintName == hintName).SourceText?.ToString();

    private static string? Message(GeneratorDriverRunResult result, string id) =>
        result.Results[0].Diagnostics.FirstOrDefault(d => d.Id == id)?.GetMessage();

    [Theory]
    [InlineData("-- @result void\nselect product_id from products")]
    [InlineData("-- @result void\ninsert into products (product_name, price) values (@productName, @price) returning product_id")]
    [InlineData("-- @result void\n-- @identity\ninsert into products (product_name, price) values (@productName, @price)")]
    [InlineData("-- @result void\n-- @first\nupdate products set product_name = @productName where product_id = @productId")]
    [InlineData("-- @result void\n-- @stream\nupdate products set product_name = @productName where product_id = @productId")]
    public void Void_OnRowReturningStatement_ReportsJNT3003(string sql)
    {
        var result = Run(("db/Products/Q.sql", sql));

        Assert.Contains("-- @result void", Message(result, "JNT3003"));
        Assert.Null(Source(result, "Products.Q.g.cs"));
    }

    [Fact]
    public void Void_OnSqlServerOutputClause_ReportsJNT3003()
    {
        var result = RunWith(SqlServerSchemaJson, ("db/Products/Q.sql",
            "-- @result void\nupdate products set product_name = @productName output inserted.product_id where product_id = @productId"));

        Assert.Contains("-- @result void", Message(result, "JNT3003"));
    }

    [Theory]
    [InlineData("-- @result MyApp.Dto.ProductCard\nupdate products set product_name = @productName where product_id = @productId")]
    [InlineData("-- @result (int ProductId)\nupdate products set product_name = @productName where product_id = @productId")]
    [InlineData("-- @result (int ProductId)\ndelete from products where product_id = @productId")]
    [InlineData("-- @result (int ProductId)\n-- @identity\ninsert into products (product_name, price) values (@productName, @price)")]
    public void TypeNameOrInline_OnPlainCrud_ReportsJNT3003(string sql)
    {
        var result = Run(("db/Products/Rename.sql", sql));

        Assert.Contains("-- @result", Message(result, "JNT3003"));
        Assert.Null(Source(result, "Products.Rename.g.cs"));
    }

    [Fact]
    public void Void_OnPlainUpdate_ReturnsRowsAffected()
    {
        var result = Run(("db/Products/Rename.sql",
            "-- @result void\nupdate products set product_name = @productName where product_id = @productId"));

        string source = Source(result, "Products.Rename.g.cs")!;
        Assert.Contains("public int Rename(", source);
        Assert.Contains("ExecuteNonQuery", source);
        Assert.DoesNotContain("class Result", source);
        Assert.DoesNotContain(result.Results[0].Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void TypeName_MaterializesIntoTheNamedTypeWithoutAResultType()
    {
        var result = Run(("db/Products/Cards.sql",
            "-- @result MyApp.Dto.ProductCard\nselect product_id, product_name from products"));

        string source = Source(result, "Products.Cards.g.cs")!;
        Assert.DoesNotContain("class Result", source);
        Assert.Contains("private static MyApp.Dto.ProductCard __MapCards(DbDataReader reader) => new MyApp.Dto.ProductCard", source);
        Assert.Contains("ProductId = reader.GetInt32(0),", source);
        Assert.Contains("ProductName = reader.IsDBNull(1) ? null! : reader.GetString(1)", source);
        Assert.Contains("List<MyApp.Dto.ProductCard> Cards(", source);
    }

    [Fact]
    public void TypeName_WithFirst_ReturnsOneNullableRow()
    {
        var result = Run(("db/Products/Card.sql",
            "-- @result MyApp.Dto.ProductCard\n-- @first\nselect product_id, product_name from products where product_id = @productId"));

        Assert.Contains("public MyApp.Dto.ProductCard? Card(", Source(result, "Products.Card.g.cs")!);
    }

    [Fact]
    public void TypeName_WithStream_YieldsTheNamedType()
    {
        var result = Run(("db/Products/CardStream.sql",
            "-- @result MyApp.Dto.ProductCard\n-- @stream\nselect product_id, product_name from products"));

        Assert.Contains("IEnumerable<MyApp.Dto.ProductCard> CardStream(", Source(result, "Products.CardStream.g.cs")!);
    }

    [Theory]
    [InlineData("-- @result Foo;Bar")]
    [InlineData("-- @result Foo{}")]
    [InlineData("-- @result 1Foo")]
    public void TypeName_NotATypeName_ReportsJNT2004(string directive)
    {
        var result = Run(("db/Products/Bad.sql", directive + "\nselect product_id from products"));

        Assert.Contains("-- @result", Message(result, "JNT2004"));
        Assert.Null(Source(result, "Products.Bad.g.cs"));
    }

    [Fact]
    public void Inline_GeneratesTheDeclaredDtoAndReadsTheDeclaredTypes()
    {
        var result = Run(("db/Products/Prices.sql",
            "-- @result (int Id, decimal Amount, DateTime? Seen)\nselect product_id as id, price as amount, added_at as seen from products"));

        string source = Source(result, "Products.Prices.g.cs")!;
        Assert.Contains(
            "            public class Prices\n" +
            "            {\n" +
            "                public required int Id { get; set; }\n" +
            "                public required decimal Amount { get; set; }\n" +
            "                public required DateTime? Seen { get; set; }\n" +
            "            }", source.Replace("\r\n", "\n"));
        Assert.Contains("Id = reader.GetInt32(0),", source);
        Assert.Contains("Amount = reader.GetDecimal(1),", source);
        Assert.Contains("Seen = reader.IsDBNull(2) ? default(System.DateTime?) : reader.GetDateTime(2)", source);
    }

    [Fact]
    public void Inline_OnReturning_ReadsTheDeclaredType()
    {
        var result = Run(("db/Products/Add.sql",
            "-- @result (int ProductId)\ninsert into products (product_name, price) values (@productName, @price) returning product_id"));

        string source = Source(result, "Products.Add.g.cs")!;
        Assert.Contains("public required int ProductId { get; set; }", source);
        Assert.Contains("ProductId = reader.GetInt32(0)", source);
    }

    [Fact]
    public void Inline_NamesMatchAfterPascalCaseIgnoringCase()
    {
        var result = Run(("db/Products/Names.sql",
            "-- @result (int productID, string PRODUCTNAME)\nselect product_id, product_name from products"));

        string source = Source(result, "Products.Names.g.cs")!;
        Assert.Contains("public required int productID { get; set; }", source);
        Assert.Contains("public required string PRODUCTNAME { get; set; }", source);
    }

    [Fact]
    public void Inline_WiderTypeOnSqlServer_ReportsJNT3012()
    {
        var result = RunWith(SqlServerSchemaJson, ("db/Products/Ids.sql",
            "-- @result (long ProductId)\nselect product_id from products"));

        string message = Message(result, "JNT3012")!;
        Assert.Contains("'long ProductId'", message);
        Assert.Contains("'int'", message);
        Assert.Null(Source(result, "Products.Ids.g.cs"));
    }

    [Theory]
    [InlineData("-- @result (DateTime Seen)\nselect added_at as seen from products")]
    [InlineData("-- @result (string Id)\nselect product_id as id from products")]
    [InlineData("-- @result (double Price)\nselect price from products")]
    public void Inline_TypeDiffersFromColumn_ReportsJNT3012(string sql)
    {
        var result = Run(("db/Products/Typed.sql", sql));

        Assert.Contains("reads as", Message(result, "JNT3012"));
        Assert.Null(Source(result, "Products.Typed.g.cs"));
    }

    [Fact]
    public void Inline_NullableFormOfNotNullColumn_IsAccepted()
    {
        var result = RunWith(SqlServerSchemaJson, ("db/Products/Ids.sql",
            "-- @result (int? ProductId)\nselect product_id from products"));

        Assert.Null(Message(result, "JNT3012"));
        Assert.Contains("ProductId = reader.IsDBNull(0) ? default(int?) : reader.GetInt32(0)", Source(result, "Products.Ids.g.cs")!);
    }

    [Fact]
    public void Inline_GlobalAndBclSpellings_MatchTheKeywordSpelling()
    {
        const string schema = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""events"": {
      ""name"": ""events"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""bigint"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""created_at"": { ""name"": ""created_at"", ""dbType"": ""timestamp"", ""isNullable"": false }
      }
    }
  }
}";
        var bcl = RunWith(schema, ("db/Events/Recent.sql",
            "-- @result (global::System.DateTime CreatedAt, System.Int64 Id)\nselect created_at, id from events"));
        var keyword = RunWith(schema, ("db/Events/Recent.sql",
            "-- @result (DateTime CreatedAt, long Id)\nselect created_at, id from events"));

        Assert.Null(Message(bcl, "JNT3012"));
        string source = Source(bcl, "Events.Recent.g.cs")!;
        Assert.Contains("CreatedAt = reader.GetDateTime(0)", source);
        Assert.Contains("Id = reader.GetInt64(1)", source);
        Assert.Equal(Source(keyword, "Events.Recent.g.cs"), source);
    }

    [Theory]
    [InlineData("-- @result (int ProductId)\ninsert into products (product_name) output inserted.product_id values (@productName)")]
    [InlineData("-- @first\ninsert into products (product_name) output inserted.product_id values (@productName)")]
    public void ResultOrFirst_OnSqlServerOutputClause_ReportsJNT3003WithoutReturning(string sql)
    {
        var result = RunWith(SqlServerSchemaJson, ("db/Products/Add.sql", sql));

        string message = Message(result, "JNT3003")!;
        Assert.Contains("OUTPUT", message);
        Assert.DoesNotContain("RETURNING", message);
        Assert.Null(Source(result, "Products.Add.g.cs"));
    }

    [Fact]
    public void Inline_MissingColumn_ReportsJNT3012NamingIt()
    {
        var result = Run(("db/Products/Missing.sql",
            "-- @result (int ProductId, string Sku)\nselect product_id, product_name from products"));

        string message = Message(result, "JNT3012")!;
        Assert.Contains("'Sku'", message);
        Assert.Contains("'product_name'", message);
        Assert.Null(Source(result, "Products.Missing.g.cs"));
    }

    [Fact]
    public void Inline_ExtraSelectColumn_ReportsJNT3012NamingIt()
    {
        var result = Run(("db/Products/Extra.sql",
            "-- @result (int ProductId)\nselect product_id, price from products"));

        Assert.Contains("'price'", Message(result, "JNT3012"));
    }

    [Fact]
    public void Inline_OutOfSelectOrder_KeepsDeclaredOrderAndReadsSelectOrdinals()
    {
        var result = Run(("db/Products/Order.sql",
            "-- @result (string ProductName, int ProductId)\nselect product_id, product_name from products"));

        string source = Source(result, "Products.Order.g.cs")!;
        Assert.DoesNotContain(result.Results[0].Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(
            "                public required string ProductName { get; set; }\n" +
            "                public required int ProductId { get; set; }\n", source.Replace("\r\n", "\n"));
        Assert.Contains("ProductName = reader.IsDBNull(1) ? null! : reader.GetString(1)", source);
        Assert.Contains("ProductId = reader.GetInt32(0)", source);
        Assert.Contains("__OrderColumns = { \"product_id\", \"product_name\" };", source);
    }

    [Theory]
    [InlineData("-- @result (int Product;Id)")]
    [InlineData("-- @result (int} ProductId)")]
    public void Inline_NotAnIdentifierOrType_ReportsJNT2004(string directive)
    {
        var result = Run(("db/Products/BadInline.sql", directive + "\nselect product_id from products"));

        Assert.Contains("-- @result", Message(result, "JNT2004"));
    }

    [Fact]
    public void AllThreeForms_Compile()
    {
        var result = Run(
            ("db/Products/Cards.sql", "-- @result MyApp.Dto.ProductCard\nselect product_id, product_name from products"),
            ("db/Products/Card.sql", "-- @result MyApp.Dto.ProductCard\n-- @first\nselect product_id, product_name from products where product_id = @productId"),
            ("db/Products/CardStream.sql", "-- @result MyApp.Dto.ProductCard\n-- @stream\nselect product_id, product_name from products"),
            ("db/Products/Prices.sql", "-- @result (int Id, decimal Amount, DateTime? Seen)\nselect product_id as id, price as amount, added_at as seen from products"),
            ("db/Products/Add.sql", "-- @result (int ProductId)\ninsert into products (product_name, price) values (@productName, @price) returning product_id"),
            ("db/Products/Rename.sql", "-- @result void\nupdate products set product_name = @productName where product_id = @productId"));

        Assert.DoesNotContain(result.Results[0].Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        string runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Data.Common.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Linq.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.Threading.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
            MetadataReference.CreateFromFile(System.IO.Path.Combine(runtimeDir, "netstandard.dll")),
            MetadataReference.CreateFromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
        };

        var trees = result.Results[0].GeneratedSources
            .Select(s => CSharpSyntaxTree.ParseText(s.SourceText.ToString()))
            .Append(CSharpSyntaxTree.ParseText(UserTypes))
            .ToList();

        var compilation = CSharpCompilation.Create("ResultDirectiveEmittedCode",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        Assert.True(errors.Count == 0,
            "generated -- @result code failed to compile:\n" +
            string.Join("\n", errors.Select(e => e.ToString())));
    }
}

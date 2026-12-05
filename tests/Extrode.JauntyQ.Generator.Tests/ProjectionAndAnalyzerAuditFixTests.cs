using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Extrode.JauntyQ.Generator;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

[Trait("Category", "AuditRegression")]
public class ProjectionAndAnalyzerAuditFixTests
{
    private const string SchemaJson = @"{
  ""dialect"": ""postgres"",
  ""tables"": {
    ""users"": {
      ""name"": ""users"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""bigint"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""email"": { ""name"": ""email"", ""dbType"": ""text"", ""isNullable"": false },
        ""name"": { ""name"": ""name"", ""dbType"": ""text"", ""isNullable"": false }
      },
      ""indexes"": []
    },
    ""orders"": {
      ""name"": ""orders"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""bigint"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""user_id"": { ""name"": ""user_id"", ""dbType"": ""bigint"", ""isNullable"": false },
        ""total"": { ""name"": ""total"", ""dbType"": ""integer"", ""isNullable"": false }
      },
      ""indexes"": [
        { ""name"": ""ix_orders_user"", ""columns"": [""user_id""], ""isUnique"": false }
      ]
    },
    ""order_items"": {
      ""name"": ""order_items"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""bigint"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""order_id"": { ""name"": ""order_id"", ""dbType"": ""bigint"", ""isNullable"": false },
        ""sku"": { ""name"": ""sku"", ""dbType"": ""text"", ""isNullable"": false }
      },
      ""indexes"": [
        { ""name"": ""ix_order_items_order"", ""columns"": [""order_id""], ""isUnique"": false }
      ]
    },
    ""audit_log"": {
      ""name"": ""audit_log"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""bigint"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""note"": { ""name"": ""note"", ""dbType"": ""text"", ""isNullable"": false }
      },
      ""indexes"": []
    },
    ""staging"": {
      ""name"": ""staging"",
      ""columns"": {
        ""id"": { ""name"": ""id"", ""dbType"": ""bigint"", ""isNullable"": false, ""isPrimaryKey"": true },
        ""note"": { ""name"": ""note"", ""dbType"": ""text"", ""isNullable"": false },
        ""batch_code"": { ""name"": ""batch_code"", ""dbType"": ""text"", ""isNullable"": false }
      },
      ""indexes"": []
    }
  },
  ""foreignKeys"": [
    { ""fromTable"": ""orders"", ""fromColumn"": ""user_id"", ""toTable"": ""users"", ""toColumn"": ""id"" },
    { ""fromTable"": ""order_items"", ""fromColumn"": ""order_id"", ""toTable"": ""orders"", ""toColumn"": ""id"" }
  ]
}";

    private const string ChildItemsByOrder =
        "select order_items.id, order_items.sku\nfrom order_items\nwhere order_items.order_id = @orderId\n";

    private static GeneratorDriverRunResult Run(params (string Path, string Text)[] files)
    {
        var compilation = CSharpCompilation.Create("ProjectionAndAnalyzerAuditFixTestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var texts = new List<AdditionalText> { new InMemoryAdditionalText("schema/jaunty.schema.json", SchemaJson) };
        foreach (var (path, text) in files)
            texts.Add(new InMemoryAdditionalText(path, text));

        var driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(texts.ToImmutableArray())
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: false));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    private static string Source(GeneratorDriverRunResult result, string hintName)
        => Assert.Single(result.Results[0].GeneratedSources, s => s.HintName == hintName).SourceText.ToString();

    [Fact]
    public void InsertSelectReturningStar_ProjectsOnlyTargetColumns()
    {
        var result = Run(("db/AuditLog/CopyFromStaging.sql",
            "insert into audit_log (id, note)\nselect s.id, s.note from staging s where s.batch_code = @batchCode\nreturning *\n"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        string code = Source(result, "AuditLog.CopyFromStaging.g.cs");
        Assert.Contains("Note", code);
        Assert.DoesNotContain("BatchCode", code);
    }

    [Fact]
    public void InsertSelectReturningQualifiedStar_ProjectsOnlyTargetColumns()
    {
        var result = Run(("db/AuditLog/CopyFromStaging.sql",
            "insert into audit_log (id, note)\nselect s.id, s.note from staging s where s.batch_code = @batchCode\nreturning audit_log.*\n"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        string code = Source(result, "AuditLog.CopyFromStaging.g.cs");
        Assert.Contains("Note", code);
        Assert.DoesNotContain("BatchCode", code);
    }

    [Fact]
    public void InsertValuesReturningStar_ProjectsTargetColumns()
    {
        var result = Run(("db/AuditLog/Add.sql",
            "insert into audit_log (id, note) values (@id, @note)\nreturning *\n"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        string code = Source(result, "AuditLog.Add.g.cs");
        Assert.Contains("Note", code);
        Assert.Contains("Id", code);
        Assert.DoesNotContain("BatchCode", code);
    }

    [Fact]
    public void ParentJoinPinnedOnlyOnOneSide_IsCollection_JNT8008()
    {
        var result = Run(
            ("db/Orders/ListForUser.sql",
                "select o.id, o.total\nfrom orders o\njoin users u on o.user_id = u.id\nwhere u.id = @userId\n"),
            ("db/OrderItems/ListForOrder.sql", ChildItemsByOrder));

        var diag = Assert.Single(result.Diagnostics, d => d.Id == "JNT8008");
        Assert.Contains("ListForUser", diag.GetMessage());
    }

    [Fact]
    public void ParentPinnedByPrimaryKey_NoJNT8008()
    {
        var result = Run(
            ("db/Orders/GetById.sql",
                "select orders.id, orders.total\nfrom orders\nwhere orders.id = @id\n"),
            ("db/OrderItems/ListForOrder.sql", ChildItemsByOrder));

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT8008");
    }

    [Fact]
    public void ParentPinnedWithManyToOneJoin_NoJNT8008()
    {
        var result = Run(
            ("db/Orders/GetWithUser.sql",
                "select o.id, o.total, u.name\nfrom orders o\njoin users u on o.user_id = u.id\nwhere o.id = @id\n"),
            ("db/OrderItems/ListForOrder.sql", ChildItemsByOrder));

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT8008");
    }

    [Fact]
    public void ParenthesizedPredicate_QualifiedVersusBare_NoJNT8011()
    {
        var result = Run(
            ("db/Users/ListPage.sql",
                "select u.id, u.name\nfrom users u\nwhere (u.id = @id)\n"),
            ("db/Users/CountForPage.sql",
                "-- @mirrors ListPage\nselect count(*) as total\nfrom users\nwhere (id = @id)\n"));

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT8011" || d.Id == "JNT3010");
    }

    [Fact]
    public void ParenthesizedPredicate_RealDrift_JNT8011()
    {
        var result = Run(
            ("db/Users/ListPage.sql",
                "select u.id, u.name\nfrom users u\nwhere (u.id = @id)\n"),
            ("db/Users/CountForPage.sql",
                "-- @mirrors ListPage\nselect count(*) as total\nfrom users u\nwhere (u.email = @id)\n"));

        Assert.Single(result.Diagnostics, d => d.Id == "JNT8011");
    }
}

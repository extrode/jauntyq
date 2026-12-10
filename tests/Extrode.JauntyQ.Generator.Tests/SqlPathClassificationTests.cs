using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Extrode.JauntyQ.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class SqlPathClassificationTests
{
    [Theory]
    [InlineData("/home/ann/migrations/shop/db/Orders/Get.sql", "/home/ann/migrations/shop/", "Query")]
    [InlineData("/home/ann/ddl/shop/db/Orders/Get.sql", "/home/ann/ddl/shop", "Query")]
    [InlineData("/work/migrations/db/Orders/Get.sql", "/work/migrations/", "Query")]
    [InlineData("/p/shop/db/migrations/0001_init.sql", "/p/shop/", "Migration")]
    [InlineData("/p/shop/db/migrations/2026/0001_init.sql", "/p/shop/", "Migration")]
    [InlineData("/p/shop/db/ddl/tables/users.sql", "/p/shop/", "Ddl")]
    [InlineData("/p/shop/db/migrations/ddl/x.sql", "/p/shop/", "Ddl")]
    [InlineData("/p/shop/db/ddl/migrations/x.sql", "/p/shop/", "Migration")]
    [InlineData("/p/shop/db/migrations.sql", "/p/shop/", "Query")]
    [InlineData(@"C:\Work\DDL\Shop\db\Orders\Get.sql", @"c:\work\ddl\shop\", "Query")]
    [InlineData(@"C:\Work\Shop\db\Migrations\0001.sql", @"C:\Work\Shop\", "Migration")]
    [InlineData("/p/shared/db/migrations/0001.sql", "/p/shop/", "Migration")]
    [InlineData("/p/migrations/shared/db/Orders/Get.sql", "/p/shop/", "Migration")]
    [InlineData("/p/shared/migrations/db/x.sql", "/p/shop/", "Migration")]
    [InlineData("/p/shared/db/migrations/2026/0001.sql", "/p/shop/", "Migration")]
    [InlineData("/p/shared/db/ddl/tables/users.sql", "/p/shop/", "Ddl")]
    [InlineData("/home/ann/migrations/shared/db/Orders/Get.sql", "/home/ann/migrations/shop/", "Query")]
    [InlineData("/p/shopping/db/migrations/0001.sql", "/p/shop", "Migration")]
    [InlineData("db/migrations/2026/0001.sql", "/p/shop/", "Migration")]
    [InlineData("db/Orders/Get.sql", "/p/shop/", "Query")]
    [InlineData(@"D:\shared\db\migrations\0001.sql", @"C:\Work\Shop\", "Migration")]
    [InlineData("db/migrations/0001.sql", null, "Migration")]
    [InlineData("db/migrations/ddl/x.sql", null, "Ddl")]
    [InlineData("db/Orders/Get.sql", null, "Query")]
    [InlineData("/x/ddl/q.sql", "", "Ddl")]
    public void ClassifySqlPath_ClassifiesExpectedKind(string path, string? projectDir, string expected)
    {
        var actual = JauntyQGenerator.ClassifySqlPath(path, projectDir);
        Assert.Equal(expected, actual.ToString());
    }

    [Fact]
    public void Generator_WithProjectDirAboveMigrations_EmitsGetProductsWithoutErrors()
    {
        const string schemaJson = """
            { "dialect": "sqlserver", "tables": { "products": { "name": "products", "columns": {
              "product_id": { "name": "product_id", "dbType": "int", "isNullable": false },
              "product_name": { "name": "product_name", "dbType": "varchar", "isNullable": false } } } }, "foreignKeys": [] }
            """;

        AdditionalText sqlFile = new InMemoryAdditionalText(
            "/home/ann/migrations/shop/db/Products/GetProducts.sql",
            "SELECT product_id, product_name FROM products");

        AdditionalText schemaFile = new InMemoryAdditionalText(
            "/home/ann/migrations/shop/db/schema/jaunty.schema.json",
            schemaJson);

        var optionsProvider = new FixedProjectDirOptionsProvider("/home/ann/migrations/shop/");

        GeneratorRunResult result = RunGenerator(
            ImmutableArray.Create(sqlFile, schemaFile),
            optionsProvider);

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("GetProducts", StringComparison.Ordinal));
    }

    [Fact]
    public void Generator_WithoutProjectDir_TreatsPathUnderMigrationsAncestorAsMigration()
    {
        const string schemaJson = """
            { "dialect": "sqlserver", "tables": { "products": { "name": "products", "columns": {
              "product_id": { "name": "product_id", "dbType": "int", "isNullable": false },
              "product_name": { "name": "product_name", "dbType": "varchar", "isNullable": false } } } }, "foreignKeys": [] }
            """;

        AdditionalText sqlFile = new InMemoryAdditionalText(
            "/home/ann/migrations/shop/db/Products/GetProducts.sql",
            "SELECT product_id, product_name FROM products");

        AdditionalText schemaFile = new InMemoryAdditionalText(
            "/home/ann/migrations/shop/db/schema/jaunty.schema.json",
            schemaJson);

        AdditionalText controlFile = new InMemoryAdditionalText(
            "db/Products/ListProducts.sql",
            "SELECT product_id, product_name FROM products");

        var optionsProvider = new FixedProjectDirOptionsProvider(null);

        GeneratorRunResult result = RunGenerator(
            ImmutableArray.Create(sqlFile, schemaFile, controlFile),
            optionsProvider);

        Assert.Null(result.Exception);
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("ListProducts", StringComparison.Ordinal));
        Assert.DoesNotContain(result.GeneratedSources, s => s.SourceText.ToString().Contains("GetProducts", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/p/shop/")]
    [InlineData(@"C:\p\shop\")]
    public void Generator_WithProjectDir_AbsoluteRootLevelFileBesideEntityFolders_KeepsEntityNames(string projectDir)
    {
        const string schemaJson = """
            { "dialect": "sqlserver", "tables": { "products": { "name": "products", "columns": {
              "product_id": { "name": "product_id", "dbType": "int", "isNullable": false } } } }, "foreignKeys": [] }
            """;
        string root = projectDir.Replace('\\', '/');

        GeneratorRunResult result = RunGenerator(
            ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText(root + "db/Products/GetAll.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText(root + "db/Orders/GetAll.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText(root + "db/Ping.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText(root + "db/schema/jaunty.schema.json", schemaJson)),
            new FixedProjectDirOptionsProvider(projectDir));

        var hints = result.GeneratedSources.Select(s => s.HintName).ToList();
        Assert.Contains("Products.GetAll.g.cs", hints);
        Assert.Contains("Orders.GetAll.g.cs", hints);
        Assert.Contains("Queries.Ping.g.cs", hints);
    }

    [Fact]
    public void Generator_WithProjectDir_AbsoluteFilesAllAtRoot_UseQueriesCatchAll()
    {
        const string schemaJson = """
            { "dialect": "sqlserver", "tables": { "products": { "name": "products", "columns": {
              "product_id": { "name": "product_id", "dbType": "int", "isNullable": false } } } }, "foreignKeys": [] }
            """;

        GeneratorRunResult result = RunGenerator(
            ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("/p/shop/A.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText("/p/shop/B.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText("/p/shop/schema/jaunty.schema.json", schemaJson)),
            new FixedProjectDirOptionsProvider("/p/shop/"));

        var hints = result.GeneratedSources.Select(s => s.HintName).ToList();
        Assert.Contains("Queries.A.g.cs", hints);
        Assert.Contains("Queries.B.g.cs", hints);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Generator_WithProjectDir_SingleEntityFolderDirectlyUnderProjectDir_KeepsEntityName(bool withSiblingFolder)
    {
        const string schemaJson = """
            { "dialect": "sqlserver", "tables": { "products": { "name": "products", "columns": {
              "product_id": { "name": "product_id", "dbType": "int", "isNullable": false } } } }, "foreignKeys": [] }
            """;

        var texts = new List<AdditionalText>
        {
            new InMemoryAdditionalText("/p/shop/Products/GetAll.sql", "SELECT product_id FROM products"),
            new InMemoryAdditionalText("/p/shop/Products/GetById.sql", "SELECT product_id FROM products"),
            new InMemoryAdditionalText("/p/shop/schema/jaunty.schema.json", schemaJson),
        };
        if (withSiblingFolder)
            texts.Add(new InMemoryAdditionalText("/p/shop/Orders/Get.sql", "SELECT product_id FROM products"));

        GeneratorRunResult result = RunGenerator(texts.ToImmutableArray(), new FixedProjectDirOptionsProvider("/p/shop/"));

        var hints = result.GeneratedSources.Select(s => s.HintName).ToList();
        Assert.Contains("Products.GetAll.g.cs", hints);
        Assert.Contains("Products.GetById.g.cs", hints);
        Assert.DoesNotContain("Queries.GetAll.g.cs", hints);
    }

    [Fact]
    public void Generator_WithProjectDir_EntityFoldersDirectlyUnderProjectDir_KeepsEntityNames()
    {
        const string schemaJson = """
            { "dialect": "sqlserver", "tables": { "products": { "name": "products", "columns": {
              "product_id": { "name": "product_id", "dbType": "int", "isNullable": false } } } }, "foreignKeys": [] }
            """;

        GeneratorRunResult result = RunGenerator(
            ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("/p/shop/Products/GetAll.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText("/p/shop/Orders/GetAll.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText("/p/shop/Orders/GetById.sql", "SELECT product_id FROM products"),
                new InMemoryAdditionalText("/p/shop/schema/jaunty.schema.json", schemaJson)),
            new FixedProjectDirOptionsProvider("/p/shop/"));

        var hints = result.GeneratedSources.Select(s => s.HintName).ToList();
        Assert.Contains("Products.GetAll.g.cs", hints);
        Assert.Contains("Orders.GetAll.g.cs", hints);
        Assert.Contains("Orders.GetById.g.cs", hints);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "JNT2008");
    }

    private static GeneratorRunResult RunGenerator(
        ImmutableArray<AdditionalText> additionalTexts,
        AnalyzerConfigOptionsProvider optionsProvider)
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            new[] { CSharpSyntaxTree.ParseText("") },
            new[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Data.Common.DbConnection).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Data.Common.dll"))
            },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(additionalTexts)
            .WithUpdatedAnalyzerConfigOptions(optionsProvider);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult().Results[0];
    }

    private sealed class FixedProjectDirOptionsProvider : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _globalOptions;
        private readonly AnalyzerConfigOptions _emptyOptions = new EmptyAnalyzerConfigOptions();

        public FixedProjectDirOptionsProvider(string? projectDir)
        {
            _globalOptions = new FixedGlobalOptions(projectDir);
        }

        public override AnalyzerConfigOptions GlobalOptions => _globalOptions;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _emptyOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _emptyOptions;
    }

    private sealed class FixedGlobalOptions : AnalyzerConfigOptions
    {
        private readonly string? _projectDir;

        public FixedGlobalOptions(string? projectDir)
        {
            _projectDir = projectDir;
        }

        public override bool TryGetValue(string key, out string value)
        {
            if (string.Equals(key, "build_property.ProjectDir", StringComparison.Ordinal) && _projectDir != null)
            {
                value = _projectDir;
                return true;
            }

            if (string.Equals(key, "build_property.JauntyQAutoCrud", StringComparison.Ordinal))
            {
                value = "false";
                return true;
            }

            value = string.Empty;
            return false;
        }
    }

    private sealed class EmptyAnalyzerConfigOptions : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = string.Empty;
            return false;
        }
    }
}

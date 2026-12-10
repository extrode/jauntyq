using System.Collections.Immutable;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Npgsql;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public sealed class PostgresBulkInsertTemporalFixture : IAsyncLifetime
{
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var engine = await EngineContainers.Postgres;
        if (!engine.Available)
        {
            SkipReason = engine.SkipReason;
            return;
        }

        ConnectionString = await EngineContainers.CreateDatabaseAsync(engine, "fx_bulk_temporal");

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE shipments (
                id serial PRIMARY KEY,
                ship_date date NOT NULL,
                due_date date NULL,
                ship_time time NOT NULL,
                due_time time NULL,
                ship_tz timetz NOT NULL,
                due_tz timetz(6) NULL
            );";
        await cmd.ExecuteNonQueryAsync();

        Available = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public class PostgresBulkInsertTemporalLiveTests : IClassFixture<PostgresBulkInsertTemporalFixture>
{
    private readonly PostgresBulkInsertTemporalFixture _fx;
    public PostgresBulkInsertTemporalLiveTests(PostgresBulkInsertTemporalFixture fx) => _fx = fx;

    private static readonly DateTime ShipDate = new(2026, 12, 10);
    private static readonly DateTime DueDate = new(2027, 1, 31);
    private static readonly TimeSpan ShipTime = new(13, 45, 30);
    private static readonly TimeSpan DueTime = new(23, 59, 59);
    private static readonly DateTimeOffset ShipTz = new(1, 1, 2, 8, 15, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset DueTz = new(1, 1, 2, 17, 30, 0, TimeSpan.FromHours(-5));

    [SkippableFact]
    public async Task BulkInsert_WritesDateTimeAndTimeTzThroughBinaryCopy()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);
        var asm = Generate();

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await Truncate(conn);

        object rows = Rows(asm);
        int count = (int)Op(asm, "BulkInsert", 3).Invoke(null, new object?[] { conn, rows, null })!;

        Assert.Equal(2, count);
        await AssertRoundTrip(conn);
    }

    [SkippableFact]
    public async Task BulkInsertAsync_WritesDateTimeAndTimeTzThroughBinaryCopy()
    {
        Skip.IfNot(_fx.Available, _fx.SkipReason);
        var asm = Generate();

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await Truncate(conn);

        object rows = Rows(asm);
        var task = (Task<int>)Op(asm, "BulkInsertAsync", 4)
            .Invoke(null, new object?[] { conn, rows, null, CancellationToken.None })!;

        Assert.Equal(2, await task);
        await AssertRoundTrip(conn);
    }

    private static async Task AssertRoundTrip(NpgsqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ship_date, due_date, ship_time, due_time, ship_tz, due_tz FROM shipments ORDER BY id";
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(ShipDate, reader.GetFieldValue<DateTime>(0));
        Assert.Equal(DueDate, reader.GetFieldValue<DateTime>(1));
        Assert.Equal(ShipTime, reader.GetFieldValue<TimeSpan>(2));
        Assert.Equal(DueTime, reader.GetFieldValue<TimeSpan>(3));
        Assert.Equal(ShipTz.TimeOfDay, reader.GetFieldValue<DateTimeOffset>(4).TimeOfDay);
        Assert.Equal(ShipTz.Offset, reader.GetFieldValue<DateTimeOffset>(4).Offset);
        Assert.Equal(DueTz.TimeOfDay, reader.GetFieldValue<DateTimeOffset>(5).TimeOfDay);
        Assert.Equal(DueTz.Offset, reader.GetFieldValue<DateTimeOffset>(5).Offset);

        Assert.True(await reader.ReadAsync());
        Assert.Equal(ShipDate, reader.GetFieldValue<DateTime>(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal(ShipTime, reader.GetFieldValue<TimeSpan>(2));
        Assert.True(reader.IsDBNull(3));
        Assert.Equal(ShipTz.TimeOfDay, reader.GetFieldValue<DateTimeOffset>(4).TimeOfDay);
        Assert.True(reader.IsDBNull(5));

        Assert.False(await reader.ReadAsync());
    }

    private static object Rows(Assembly asm)
    {
        Type rowType = asm.GetType("Extrode.JauntyQ.Generated.Shipment")!;
        var list = (System.Collections.IList)Activator.CreateInstance(
            typeof(System.Collections.Generic.List<>).MakeGenericType(rowType))!;
        list.Add(Row(rowType, DueDate, DueTime, DueTz));
        list.Add(Row(rowType, null, null, null));
        return list;
    }

    private static object Row(Type rowType, DateTime? dueDate, TimeSpan? dueTime, DateTimeOffset? dueTz)
    {
        object row = Activator.CreateInstance(rowType)!;
        rowType.GetProperty("ShipDate")!.SetValue(row, ShipDate);
        rowType.GetProperty("DueDate")!.SetValue(row, dueDate);
        rowType.GetProperty("ShipTime")!.SetValue(row, ShipTime);
        rowType.GetProperty("DueTime")!.SetValue(row, dueTime);
        rowType.GetProperty("ShipTz")!.SetValue(row, ShipTz);
        rowType.GetProperty("DueTz")!.SetValue(row, dueTz);
        return row;
    }

    private static MethodInfo Op(Assembly asm, string name, int argCount)
        => asm.GetType("Extrode.JauntyQ.Generated.Shipments")!
              .GetMethods(BindingFlags.Public | BindingFlags.Static)
              .Single(m => m.Name == name
                        && m.GetParameters().Length == argCount
                        && m.GetParameters()[0].ParameterType == typeof(DbConnection));

    private static async Task Truncate(NpgsqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "TRUNCATE shipments RESTART IDENTITY;";
        await cmd.ExecuteNonQueryAsync();
    }

    private static Assembly Generate()
    {
        var compilation = CSharpCompilation.Create("BulkTemporalInput",
            new[] { CSharpSyntaxTree.ParseText("") },
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JauntyQGenerator())
            .AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(
                new InMemoryAdditionalText("schema/jaunty.schema.json", BulkInsertTests.PostgresTemporalSchemaJson)))
            .WithUpdatedAnalyzerConfigOptions(new TestAnalyzerConfigOptionsProvider(autoCrud: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);

        var generated = driver.GetRunResult().Results[0].GeneratedSources
            .Select(s => CSharpSyntaxTree.ParseText(s.SourceText.ToString()))
            .ToArray();

        var output = CSharpCompilation.Create("BulkTemporalGenerated", generated, References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var ms = new MemoryStream();
        var emit = output.Emit(ms);
        Assert.True(emit.Success, string.Join("\n",
            emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        return Assembly.Load(ms.ToArray());
    }

    private static MetadataReference[] References()
    {
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(DbConnection).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Collections.Generic.List<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(NpgsqlConnection).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Data.Common.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Threading.Tasks.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.ComponentModel.Primitives.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Linq.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "netstandard.dll")),
        };
    }
}

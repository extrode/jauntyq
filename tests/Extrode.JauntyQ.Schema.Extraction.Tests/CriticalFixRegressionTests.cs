using System;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Threading.Tasks;
using Extrode.JauntyQ.Schema.Extraction;
using Xunit;

namespace Extrode.JauntyQ.Schema.Extraction.Tests;

public class CriticalFixRegressionTests
{
    [Theory]
    [InlineData("{\"allowUnindexed\": null}")]
    [InlineData("{\"allowUnindexed\": [null]}")]
    public void AcceptanceLoader_NullListOrElement_ThrowsJsonException(string json)
    {
        Assert.Throws<JsonException>(() => AcceptanceLoader.Load(json));
    }

    [Fact]
    public void AcceptanceLoader_ValidFile_Loads()
    {
        Assert.Empty(AcceptanceLoader.Load("{\"allowUnindexed\": []}").AllowUnindexed);
        Assert.Empty(AcceptanceLoader.Load("{}").AllowUnindexed);
    }

    private static DbDataReader ReaderOver(object value)
    {
        var table = new DataTable();
        table.Columns.Add("c", value is DBNull ? typeof(string) : value.GetType());
        table.Rows.Add(value);
        var reader = table.CreateDataReader();
        reader.Read();
        return reader;
    }

    [Fact]
    public async Task ClampedInt64_InRange_ReturnsValue()
    {
        using var reader = ReaderOver(42L);
        Assert.Equal(42L, await MySqlExtractor.ClampedInt64Async(reader, 0));
    }

    [Fact]
    public async Task ClampedInt64_AboveLong_ClampsToMax()
    {
        using var reader = ReaderOver(ulong.MaxValue);
        Assert.Equal(long.MaxValue, await MySqlExtractor.ClampedInt64Async(reader, 0));
    }

    [Fact]
    public async Task ClampedInt64_Null_IsNull()
    {
        using var reader = ReaderOver(DBNull.Value);
        Assert.Null(await MySqlExtractor.ClampedInt64Async(reader, 0));
    }

    [Fact]
    public void CaptureInlineEnum_NameCollision_KeepsBothEnums()
    {
        var schema = new DatabaseSchema();

        string first = MySqlExtractor.CaptureInlineEnum(schema, "order_items", "status", "enum", "enum('a','b')")!;
        string second = MySqlExtractor.CaptureInlineEnum(schema, "order", "items_status", "enum", "enum('x','y')")!;

        Assert.NotEqual(first, second);
        Assert.Equal("a", schema.Enums[first].Members[0].Value);
        Assert.Equal("x", schema.Enums[second].Members[0].Value);
    }
}

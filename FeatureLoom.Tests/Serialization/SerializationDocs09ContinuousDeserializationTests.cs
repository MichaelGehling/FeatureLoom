using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and statements of FeatureLoom.Core/Serialization/docs/09-continuous-deserialization.md.
/// </summary>
public class SerializationDocs09ContinuousDeserializationTests : SerializationDocsTestBase
{
    public class LogEntry { public int Id; public string Text; }

    static JsonDeserializer.Settings ReadSettings() => new() { logCatchedExceptions = false };

    static Stream Utf8Stream(string text, int chunkSize = 3) => new JsonDeserializerCoverageHelpers.ChunkedStream(text, chunkSize);

    [Fact]
    public void ReadingASequence_FromStream_ReadsAllValues()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("{\"Sku\":\"A\",\"Quantity\":1} {\"Sku\":\"B\",\"Quantity\":2}\n\t{\"Sku\":\"C\",\"Quantity\":3}{\"Sku\":\"D\",\"Quantity\":4}  "));

        var skus = new List<string>();
        while (deserializer.IsAnyDataLeft())
        {
            if (!deserializer.TryDeserialize(out OrderItem item)) break;
            skus.Add(item.Sku);
        }

        Assert.Equal(new[] { "A", "B", "C", "D" }, skus);
        Assert.False(deserializer.IsAnyDataLeft());
    }

    [Fact]
    public void BackToBackValues_WithoutWhitespace_AreRead()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource("{\"a\":1}[2]\"s\"");

        Assert.True(deserializer.TryDeserialize(out Dictionary<string, int> dict));
        Assert.Equal(1, dict["a"]);
        Assert.True(deserializer.TryDeserialize(out List<int> list));
        Assert.Equal(new[] { 2 }, list);
        Assert.True(deserializer.TryDeserialize(out string text));
        Assert.Equal("s", text);
        Assert.False(deserializer.IsAnyDataLeft());
    }

    [Fact]
    public void ShortcutOverload_ReadsFirstValue_FurtherValuesWithSourceLessOverloads()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());

        Assert.True(deserializer.TryDeserialize("1 2 3", out int first));
        Assert.True(deserializer.TryDeserialize(out int second));
        Assert.True(deserializer.TryDeserialize(typeof(int), out object third));
        Assert.Equal((1, 2, 3), (first, second, (int)third));
        Assert.False(deserializer.IsAnyDataLeft());
        Assert.False(deserializer.TryDeserialize(out int _));
    }

    [Fact]
    public void JsonLines_ResynchronizesAfterBrokenRecord()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings
        {
            logCatchedExceptions = false,
            inputFormat = JsonDeserializer.Settings.InputFormat.JsonLines
        });
        deserializer.SetDataSource(Utf8Stream("{\"Id\":1,\"Text\":\"a\"}\n{\"Id\":2,\"Text\":broken}\n{\"Id\":3,\"Text\":\"c\"}\n"));

        var ids = new List<int>();
        int failures = 0;
        while (deserializer.IsAnyDataLeft())
        {
            if (deserializer.TryDeserialize(out LogEntry entry)) ids.Add(entry.Id);
            else failures++;
        }

        Assert.Equal(new[] { 1, 3 }, ids);
        Assert.Equal(1, failures);
    }

    [Fact]
    public void JsonLinesSerializerOutput_IsReadBack()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer(s => s.formatting = JsonSerializer.JsonFormatting.JsonLines);
        string json = serializer.Serialize(new LogEntry { Id = 1, Text = "a" }) + serializer.Serialize("plain") + serializer.Serialize(new LogEntry { Id = 2, Text = "b" });
        Assert.Equal("{\"Id\":1,\"Text\":\"a\"}\n\"plain\"\n{\"Id\":2,\"Text\":\"b\"}\n", json);

        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { inputFormat = JsonDeserializer.Settings.InputFormat.JsonLines });
        deserializer.SetDataSource(json);
        Assert.True(deserializer.TryDeserialize(out LogEntry first));
        Assert.True(deserializer.TryDeserialize(out string text));
        Assert.True(deserializer.TryDeserialize(out LogEntry second));
        Assert.Equal((1, "plain", 2), (first.Id, text, second.Id));
        Assert.False(deserializer.IsAnyDataLeft());
    }

    [Fact]
    public void ManualResync_WithSkipBufferUntil()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("{\"Id\":1,\"Text\":\"a\"}\n{\"Id\":2,\"Text\":broken, more garbage}\n{\"Id\":3,\"Text\":\"c\"}", chunkSize: 2));

        var ids = new List<int>();
        while (deserializer.IsAnyDataLeft())
        {
            if (deserializer.TryDeserialize(out LogEntry entry))
            {
                ids.Add(entry.Id);
                continue;
            }

            deserializer.SkipBufferUntil("\n", alsoSkipDelimiter: true, out bool found);
            if (!found) break;
        }

        Assert.Equal(new[] { 1, 3 }, ids);
    }

    [Fact]
    public void SkipBufferUntil_SkipsPrefix()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource("prefix::42");
        deserializer.SkipBufferUntil("::", alsoSkipDelimiter: true, out bool found);
        Assert.True(found);
        Assert.True(deserializer.TryDeserialize(out int value));
        Assert.Equal(42, value);
    }

    [Fact]
    public void SkipBufferUntil_WithoutSkippingDelimiter_StaysOnIt()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("garbage{\"a\":1}", chunkSize: 2));
        deserializer.SkipBufferUntil("{", alsoSkipDelimiter: false, out bool found);
        Assert.True(found);
        Assert.True(deserializer.TryDeserialize(out Dictionary<string, int> dict));
        Assert.Equal(1, dict["a"]);
    }

    [Fact]
    public void SkipBufferUntil_MissingDelimiter_ReportsNotFound()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("no delimiter here"));
        deserializer.SkipBufferUntil("::", alsoSkipDelimiter: true, out bool found);
        Assert.False(found);
    }

    [Fact]
    public async Task AsyncReading_LoopReadsAllValues()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("{\"Id\":1,\"Text\":\"a\"}\n{\"Id\":2,\"Text\":\"b\"}\n"));

        var ids = new List<int>();
        while (await deserializer.IsAnyDataLeftAsync())
        {
            var (success, entry) = await deserializer.TryDeserializeAsync<LogEntry>();
            if (success) ids.Add(entry.Id);
        }

        Assert.Equal(new[] { 1, 2 }, ids);
    }

    [Fact]
    public async Task AsyncReading_EnsureFullValue_ThenSyncRead()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("{\"Id\":1,\"Text\":\"a\"} {\"Id\":2,\"Text\":\"b\"}"));

        var ids = new List<int>();
        while (await deserializer.IsAnyDataLeftAsync(ensureFullValue: true))
        {
            if (deserializer.TryDeserialize(out LogEntry entry)) ids.Add(entry.Id);
        }

        Assert.Equal(new[] { 1, 2 }, ids);
    }

    [Fact]
    public async Task AsyncReading_RootPrimitivesAndMixingWithSync_KeepOrder()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("42 true{\"a\":1}[2]\"s\" 7", chunkSize: 1));

        Assert.Equal((true, 42), await deserializer.TryDeserializeAsync<int>());
        Assert.True(deserializer.TryDeserialize(out bool flag));
        Assert.True(flag);
        var (dictOk, dict) = await deserializer.TryDeserializeAsync<Dictionary<string, int>>();
        Assert.True(dictOk);
        Assert.Equal(1, dict["a"]);
        Assert.True(deserializer.TryDeserialize(out List<int> list));
        Assert.Equal(new[] { 2 }, list);
        Assert.Equal((true, "s"), await deserializer.TryDeserializeAsync<string>());
        Assert.Equal((true, 7), await deserializer.TryDeserializeAsync<int>());
        Assert.False(await deserializer.IsAnyDataLeftAsync());
    }

    [Fact]
    public async Task IsAnyDataLeftAsync_IncompleteValueAtStreamEnd_ReturnsTrue_ThenReadFails()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource(Utf8Stream("{\"Id\":1,\"Text\":"));

        Assert.True(await deserializer.IsAnyDataLeftAsync(ensureFullValue: true));
        Assert.False(deserializer.TryDeserialize(out LogEntry _));
    }

    [Fact]
    public void SkippingValues_WithJsonFragmentAndObject()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        deserializer.SetDataSource("{\"skip\":[1,{\"x\":2}]} {\"Id\":5} [1,\"a\"]");

        Assert.True(deserializer.TryDeserialize(out JsonFragment fragment));
        Assert.Equal("{\"skip\":[1,{\"x\":2}]}", fragment.JsonString);
        Assert.True(deserializer.TryDeserialize(out object record));
        Assert.Equal(5, Assert.IsType<Dictionary<string, object>>(record)["Id"]);
        Assert.True(deserializer.TryDeserialize(out object list));
        Assert.Equal(new IComparable[] { 1, "a" }, Assert.IsType<IComparable[]>(list));
    }

    [Fact]
    public void BufferGrowth_ValueLargerThanInitialBuffer_IsRead()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string text = new('x', 20_000);
        string json = "{\"Id\":1,\"Text\":\"" + text + "\"} {\"Id\":2,\"Text\":\"b\"}";
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { logCatchedExceptions = false, initialBufferSize = 1024 });
        deserializer.SetDataSource(Utf8Stream(json, chunkSize: 700));

        Assert.True(deserializer.TryDeserialize(out LogEntry first));
        Assert.Equal(text, first.Text);
        Assert.True(deserializer.TryDeserialize(out LogEntry second));
        Assert.Equal(2, second.Id);
    }

    [Fact]
    public void FailedReads_ReturnFalse_OrRethrow()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.False(new JsonDeserializer(ReadSettings()).TryDeserialize("{\"Id\":x}", out LogEntry _));
        Assert.ThrowsAny<Exception>(() => new JsonDeserializer(new JsonDeserializer.Settings { rethrowExceptions = true, logCatchedExceptions = false })
            .TryDeserialize("{\"Id\":x}", out LogEntry _));
    }

    [Fact]
    public void InMemorySources_AllOverloadsRead()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        byte[] bytes = Encoding.UTF8.GetBytes("xx[1,2]xx");

        deserializer.SetDataSource(bytes, 2, 5);
        Assert.True(deserializer.TryDeserialize(out int[] fromSlice));
        Assert.Equal(new[] { 1, 2 }, fromSlice);
        Assert.False(deserializer.IsAnyDataLeft());

        deserializer.SetDataSource(Encoding.UTF8.GetBytes("3"));
        Assert.True(deserializer.TryDeserialize(out int fromBytes));
        Assert.Equal(3, fromBytes);
    }
}

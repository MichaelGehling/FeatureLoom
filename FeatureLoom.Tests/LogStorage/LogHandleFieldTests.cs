using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogHandleFieldTests : IDisposable
{
    public class Msg
    {
        public int Id { get; set; }
        public string Path { get; set; }
    }

    private const int PathField = 1;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogHandleFieldTests", Guid.NewGuid().ToString("N"));
    private string TableFile => Path.Combine(directory, LogHandleTableFile.FileName);

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static LogIndexSchema CreateSchema(int pathSize = 2, LogHeaderMode headerMode = LogHeaderMode.Full, LogFieldKind pathKind = LogFieldKind.Handle) => new LogIndexSchema(
        fields: new[] { new LogFieldDefinition("id", LogFieldKind.Raw, 4), new LogFieldDefinition("path", pathKind, pathSize) },
        typeIdSize: 1,
        headerMode: headerMode);

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Field("id", m => (ulong)m.Id).Field("path", m => m.Path));
        return registry;
    }

    private LogWriter CreateWriter(LogIndexSchema schema, int zoneMapBlockSize = 0) =>
        new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema, ZoneMapBlockSize = zoneMapBlockSize, Flush = new LogFlushPolicy { FlushToDisk = false } }, CreateRegistry(schema));

    private LogReader CreateReader(LogIndexSchema schema) => new LogReader(directory, CreateRegistry(schema));

    private static async Task AssertQuery(LogReader reader, List<Msg> written, LogFieldFilter filter, Func<string, bool> expected)
    {
        var query = new LogQuery { FieldFilters = new[] { filter } };
        var result = await reader.QueryAsync<Msg>(query);
        Assert.Equal(written.Where(m => expected(m.Path ?? "")).Select(m => m.Id), result.Select(e => e.Payload.Id));
        Assert.Equal(result.Count, await reader.CountAsync(query));
    }

    private static long ValueCount(LogReader reader, ulong handle) =>
        reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(PathField, handle) } }).Result;

    /// <summary>Value entries of the table file: (field slot, handle, value).</summary>
    private List<(ushort slot, ulong handle, string value)> ReadTableValues()
    {
        var bytes = File.ReadAllBytes(TableFile);
        Assert.True(LogHandleTableFile.TryParseHeader(bytes, bytes.Length, out _));
        var result = new List<(ushort, ulong, string)>();
        int pos = LogHandleTableFile.HeaderSize, length;
        while ((length = LogHandleTableFile.GetValidEntryLength(bytes, pos, bytes.Length - pos)) > 0)
        {
            if (bytes[pos + 4] == LogHandleTableFile.ValueEntryKind)
            {
                result.Add((LittleEndian.ReadUInt16(bytes, pos + 5), LittleEndian.ReadUInt64(bytes, pos + 7), Encoding.UTF8.GetString(bytes, pos + 15, length - 19)));
            }
            pos += length;
        }
        Assert.Equal(bytes.Length, pos);
        return result;
    }

    private static List<Msg> Append(LogWriter writer, List<Msg> written, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var msg = new Msg { Id = written.Count, Path = path };
            writer.Append(msg);
            written.Add(msg);
        }
        return written;
    }

    private static IEnumerable<string> Paths(int distinct, int count, int seed)
    {
        var random = new Random(seed);
        for (int i = 0; i < count; i++)
        {
            int n = random.Next(distinct + 2);
            yield return n == distinct ? null : n == distinct + 1 ? "" : $"/p{n % 3}/v{n}";
        }
    }

    [Theory]
    [InlineData(LogHeaderMode.Full)]
    [InlineData(LogHeaderMode.FullReadable)]
    public async Task Query_SourceFiltersMatchReference(LogHeaderMode headerMode)
    {
        var schema = CreateSchema(headerMode: headerMode);
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema))
        {
            Append(writer, written, Paths(20, 300, 1));
            await writer.RolloverAsync();
            Append(writer, written, Paths(25, 300, 2));
        }

        using var reader = CreateReader(schema);
        Assert.Equal(written.Select(m => m.Path), (await reader.QueryAsync<Msg>(new LogQuery())).Select(e => e.Payload.Path));
        foreach (var path in written.Select(m => m.Path ?? "").Distinct().Concat(new[] { "/unknown" }))
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p.StartsWith("/p1/")), p => p.StartsWith("/p1/"));
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p.Length == 0 || p.EndsWith("3")), p => p.Length == 0 || p.EndsWith("3"));
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => false), p => false);

        // Each distinct non-empty value is stored once, with sequential handles from 1; null and empty sources are stored as 0.
        var values = ReadTableValues();
        Assert.Equal(written.Where(m => !string.IsNullOrEmpty(m.Path)).Select(m => m.Path).Distinct(), values.Select(v => v.value));
        Assert.Equal(Enumerable.Range(1, values.Count).Select(i => (ulong)i), values.Select(v => v.handle));
        Assert.Equal(written.Count(m => string.IsNullOrEmpty(m.Path)), ValueCount(reader, 0));
    }

    [Fact]
    public async Task Overflow_ValuesBeyondFieldCapacityAreVerifiedViaHeader()
    {
        // A 1-byte field holds handles 1..254; 255 is the overflow handle.
        var schema = CreateSchema(pathSize: 1);
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema, zoneMapBlockSize: 16))
        {
            Append(writer, written, Enumerable.Range(0, 300).Select(i => $"v{i}"));
            Append(writer, written, Enumerable.Range(0, 300).Select(i => $"v{299 - i}"));
        }

        using var reader = CreateReader(schema);
        Assert.Equal(254, ReadTableValues().Count);
        Assert.Equal(92, ValueCount(reader, 255));
        foreach (var path in new[] { "v0", "v253", "v254", "v299" })
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p.EndsWith("7")), p => p.EndsWith("7"));
    }

    [Fact]
    public async Task SchemaGrowth_OverflowedValuesGetHandles()
    {
        var small = CreateSchema(pathSize: 1);
        var written = new List<Msg>();
        using (var writer = CreateWriter(small))
        {
            Append(writer, written, Enumerable.Range(0, 260).Select(i => $"v{i}"));
        }
        var large = CreateSchema(pathSize: 2);
        using (var writer = CreateWriter(large))
        {
            Append(writer, written, Enumerable.Range(250, 20).Select(i => $"v{i}"));
        }

        using var reader = CreateReader(large);
        var values = ReadTableValues();
        // v0..v253 from the first writer, v254..v269 from the second (v254..v259 were overflow before).
        Assert.Equal(270, values.Count);
        Assert.Equal(255ul, values.Single(v => v.value == "v254").handle);
        foreach (var path in new[] { "v250", "v254", "v259", "v269" })
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p.StartsWith("v25")), p => p.StartsWith("v25"));

        // Shrinking again: handles beyond 254 are stored as overflow.
        using (var writer = CreateWriter(small))
        {
            Append(writer, written, new[] { "v1", "v258", "new" });
        }
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "v258"), p => p == "v258");
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "new"), p => p == "new");
        Assert.Equal(270, ReadTableValues().Count);
    }

    [Fact]
    public async Task Reopen_KeepsHandles()
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "a", "b" });
        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "b", "a", "c" });

        Assert.Equal(new[] { ("a", 1ul), ("b", 2ul), ("c", 3ul) }, ReadTableValues().Select(v => (v.value, v.handle)));
        using var reader = CreateReader(schema);
        Assert.Equal(2, ValueCount(reader, 1));
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "b"), p => p == "b");
    }

    [Fact]
    public async Task TornTableTail_IsTruncated()
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "a", "b" });
        long length = new FileInfo(TableFile).Length;
        using (var stream = new FileStream(TableFile, FileMode.Append)) stream.Write(new byte[] { 30, 0, 0, 0, 2, 0 }, 0, 6);

        using (var writer = CreateWriter(schema))
        {
            Assert.Equal(length, new FileInfo(TableFile).Length);
            Append(writer, written, new[] { "c", "a" });
        }
        Assert.Equal(new[] { "a", "b", "c" }, ReadTableValues().Select(v => v.value));
        using var reader = CreateReader(schema);
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "c"), p => p == "c");
    }

    [Fact]
    public async Task LostTableEntries_AreRestoredFromRecordHeaders()
    {
        // Simulates a power loss that persisted index records but not the table entries they reference.
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "a", "b", "c", "b", "d" });
        var bytes = File.ReadAllBytes(TableFile);
        int pos = LogHandleTableFile.HeaderSize;
        for (int i = 0; i < 2; i++) pos += LogHandleTableFile.GetValidEntryLength(bytes, pos, bytes.Length - pos);
        File.WriteAllBytes(TableFile, bytes.Take(pos).ToArray());

        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "e", "c" });

        Assert.Equal(new[] { ("a", 1ul), ("b", 2ul), ("c", 3ul), ("d", 4ul), ("e", 5ul) }, ReadTableValues().Select(v => (v.value, v.handle)));
        using var reader = CreateReader(schema);
        foreach (var path in new[] { "a", "b", "c", "d", "e" })
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
    }

    [Fact]
    public async Task LostTableEntry_ThatCantBeRestored_IsNeverReassigned()
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "a", "b", "c" });
        // Lose the entry of "c" and damage its record (checksum mismatch), so its source can't be restored.
        var bytes = File.ReadAllBytes(TableFile);
        int pos = LogHandleTableFile.HeaderSize;
        for (int i = 0; i < 3; i++) pos += LogHandleTableFile.GetValidEntryLength(bytes, pos, bytes.Length - pos);
        File.WriteAllBytes(TableFile, bytes.Take(pos).ToArray());
        string segmentFile = Assert.Single(Directory.GetFiles(directory, "*" + LogSegmentFiles.SegmentExtension));
        var segment = File.ReadAllBytes(segmentFile);
        segment[segment.Length - 1] ^= 0xFF;
        File.WriteAllBytes(segmentFile, segment);
        written.RemoveAt(2);

        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "d" });

        Assert.Equal(new[] { ("a", 1ul), ("b", 2ul), ("d", 4ul) }, ReadTableValues().Select(v => (v.value, v.handle)));
        using var reader = CreateReader(schema);
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "d"), p => p == "d");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corruptHeader")]
    [InlineData("foreignLog")]
    public async Task InvalidTable_IsRebuiltFromAllSegments(string damage)
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema))
        {
            Append(writer, written, new[] { "a", "b" });
            await writer.RolloverAsync();
            Append(writer, written, new[] { "c", "a" });
        }
        if (damage == "missing") File.Delete(TableFile);
        else
        {
            var bytes = File.ReadAllBytes(TableFile);
            if (damage == "foreignLog") Array.Copy(LogHandleTableFile.CreateHeader(Guid.NewGuid()), bytes, LogHandleTableFile.HeaderSize);
            else bytes[5] ^= 0xFF;
            File.WriteAllBytes(TableFile, bytes);
        }

        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "d", "b" });

        Assert.Equal(new[] { ("a", 1ul), ("b", 2ul), ("c", 3ul), ("d", 4ul) }, ReadTableValues().Select(v => (v.value, v.handle)));
        using var reader = CreateReader(schema);
        foreach (var path in new[] { "a", "b", "c", "d" })
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
    }

    [Fact]
    public async Task MissingTable_IsRebuiltFromCompressedSegments()
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema))
        {
            Append(writer, written, new[] { "a", "b" });
            await writer.RolloverAsync();
            Append(writer, written, new[] { "c", "a" });
        }
        string firstIndex = Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(1)).Single();
        LogCompressedSegment.CompressSegment(firstIndex);
        Assert.False(File.Exists(Path.ChangeExtension(firstIndex, LogSegmentFiles.SegmentExtension)));
        File.Delete(TableFile);

        using (var writer = CreateWriter(schema)) Append(writer, written, new[] { "d", "b" });

        Assert.Equal(new[] { ("a", 1ul), ("b", 2ul), ("c", 3ul), ("d", 4ul) }, ReadTableValues().Select(v => (v.value, v.handle)));
        using var reader = CreateReader(schema);
        foreach (var path in new[] { "a", "b", "c", "d" })
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
    }

    [Fact]
    public async Task OpenReader_SeesValuesAddedLater()
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using var writer = CreateWriter(schema);
        using var reader = CreateReader(schema);
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "a"), p => p == "a");

        Append(writer, written, new[] { "a", "b" });
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "a"), p => p == "a");
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p != ""), p => p != "");

        Append(writer, written, new[] { "c", "b" });
        await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, "c"), p => p == "c");
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p != "a"), p => p != "a");
    }

    [Fact]
    public async Task ZoneMapsAndSummaries_KeepResults()
    {
        var schema = CreateSchema();
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema, zoneMapBlockSize: 16))
        {
            // Values are clustered per segment, so zone maps and segment summaries can skip.
            for (int s = 0; s < 4; s++)
            {
                Append(writer, written, Enumerable.Range(0, 100).Select(i => $"s{s}/v{i % 10}"));
                await writer.RolloverAsync();
            }
            Append(writer, written, Enumerable.Range(0, 50).Select(i => i % 7 == 0 ? null : $"s1/v{i % 10}"));
        }

        using var reader = CreateReader(schema);
        foreach (var path in new[] { "s0/v1", "s1/v9", "s3/v0", "", "none" })
        {
            await AssertQuery(reader, written, LogFieldFilter.SourceEquals(PathField, path), p => p == path);
        }
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p.StartsWith("s2/") || p.EndsWith("v3")), p => p.StartsWith("s2/") || p.EndsWith("v3"));
    }

    [Fact]
    public async Task SourceMatches_OnHashFieldVerifiesEveryRecord()
    {
        var schema = CreateSchema(pathSize: 4, pathKind: LogFieldKind.Hash);
        var written = new List<Msg>();
        using (var writer = CreateWriter(schema)) Append(writer, written, Paths(10, 100, 3));

        using var reader = CreateReader(schema);
        await AssertQuery(reader, written, LogFieldFilter.SourceMatches(PathField, p => p.StartsWith("/p2/") || p == ""), p => p.StartsWith("/p2/") || p == "");
        Assert.False(File.Exists(TableFile));
    }

    [Fact]
    public async Task SourceFilters_OnRawFieldThrow()
    {
        var schema = CreateSchema();
        using (var writer = CreateWriter(schema)) writer.Append(new Msg { Id = 1, Path = "a" });
        using var reader = CreateReader(schema);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceMatches(0, p => true) } }));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(0, "a") } }));
    }
}

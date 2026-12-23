using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogCompressedIndexTests : IDisposable
{
    public sealed class Tiny
    {
        public int Value { get; set; }
    }

    private const int SeqField = 0;
    private const int LevelField = 1;
    private const int SrcField = 2;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogCompressedIndexTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static LogIndexSchema CreateSchema(LogPositionSize positionSize) => new LogIndexSchema(
        flagNames: new[] { "odd" },
        fields: new[]
        {
            new LogFieldDefinition("seq", LogFieldKind.Ascending, 4),
            new LogFieldDefinition("level", LogFieldKind.Raw, 1),
            new LogFieldDefinition("src", LogFieldKind.Handle, 2),
        },
        positionSize: positionSize,
        headerMode: LogHeaderMode.Full);

    private LogPositionSize positionSize = LogPositionSize.Bytes4;
    private LogIndexSchema schema;
    private LogIndexSchema Schema => schema ??= CreateSchema(positionSize);

    // Tiny payloads (4 bytes): the index is larger than the payloads, the case index compression is meant for.
    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Tiny>(
            (t, stream) => stream.Write(BitConverter.GetBytes(t.Value), 0, 4),
            segment => { var a = segment.AsArraySegment; return new Tiny { Value = BitConverter.ToInt32(a.Array, a.Offset) }; },
            name: "tiny")
            .Field("seq", t => (ulong)t.Value)
            .Field("level", t => (ulong)(t.Value % 5))
            .Field("src", t => "s" + (t.Value % 3))
            .Flag("odd", t => (t.Value & 1) != 0));
        return registry;
    }

    private LogWriter CreateWriter(TimeSpan? compressAfter = null, bool compressIndex = false, bool secureDelete = false) =>
        new LogWriter(new LogStorageOptions
        {
            Directory = directory,
            Schema = Schema,
            MonotonicFieldViolation = LogMonotonicFieldViolation.Reject,
            Maintenance = { CompressAfter = compressAfter, AutoRun = false, CompressIndex = compressIndex, SecureDelete = secureDelete },
        }, CreateRegistry());

    private LogReader CreateReader() => new LogReader(directory, CreateRegistry());

    private string IndexFile(uint sequence) => Assert.Single(Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(sequence)));

    private static LogIndexFileHeader ReadHeader(string indexFile, out long headerSize)
    {
        using var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = LogIndexFileHeader.Read(stream);
        headerSize = stream.Position;
        return header;
    }

    private bool IsIndexCompressed(uint sequence) => ReadHeader(IndexFile(sequence), out _).CompressedRecords;

    private int nextValue;

    // Segments 1..segmentCount-1 are closed (all of them with trailingRollover); short pauses spread the timestamps for time range queries.
    private List<LogEntryId> Fill(LogWriter writer, int segmentCount, int entriesPerSegment, bool trailingRollover = false, bool spreadTimes = true)
    {
        var ids = new List<LogEntryId>();
        for (int s = 1; s <= segmentCount; s++)
        {
            for (int i = 0; i < entriesPerSegment; i++)
            {
                if (spreadTimes && nextValue % 16 == 0) Thread.Sleep(1);
                ids.Add(writer.Append(new Tiny { Value = nextValue++ }));
            }
            if (s < segmentCount || trailingRollover) writer.RolloverAsync().Wait();
        }
        writer.FlushAsync().Wait();
        return ids;
    }

    private static string Format(IEnumerable<LogEntry<Tiny>> entries) =>
        string.Join(",", entries.Select(e => $"{e.Info.Id}/{e.Info.Timestamp.Ticks}/{e.Info.Flags}/{e.Payload.Value}"));

    // Results of queries that use all index access paths: scans, time and monotonic field binary searches, filters and point reads.
    private async Task<List<string>> Snapshot(LogReader reader, IReadOnlyList<LogEntryId> ids)
    {
        var result = new List<string>();
        var all = await reader.QueryAsync<Tiny>(new LogQuery { ExcludedFlags = 0 });
        result.Add("all: " + Format(all));
        result.Add("live: " + Format(await reader.QueryAsync<Tiny>(new LogQuery())));
        result.Add("reverse: " + Format(await reader.QueryAsync<Tiny>(new LogQuery { Reverse = true, Limit = 50 })));
        result.Add("count: " + await reader.CountAsync(new LogQuery()));

        var times = all.Select(e => e.Info.Timestamp).Distinct().OrderBy(t => t).ToList();
        int step = Math.Max(1, times.Count / 6);
        for (int i = 0; i < times.Count; i += step)
        {
            for (int j = i; j < times.Count; j += step)
            {
                result.Add($"time {i}-{j}: " + Format(await reader.QueryAsync<Tiny>(new LogQuery { From = times[i], To = times[j] })));
                result.Add($"time {i}-{j} reverse: " + Format(await reader.QueryAsync<Tiny>(new LogQuery { From = times[i], To = times[j], Reverse = true })));
            }
        }

        int max = all.Count == 0 ? 0 : all.Max(e => e.Payload.Value);
        for (int min = 0; min <= max + 1; min += Math.Max(1, max / 5))
        {
            ulong upper = (ulong)(min + Math.Max(1, max / 7));
            result.Add($"seq {min}-{upper}: " + Format(await reader.QueryAsync<Tiny>(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(SeqField, (ulong)min, upper) } })));
        }
        result.Add("level: " + Format(await reader.QueryAsync<Tiny>(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(LevelField, 2) } })));
        result.Add("src: " + Format(await reader.QueryAsync<Tiny>(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(SrcField, "s1") } })));

        foreach (var id in ids)
        {
            var (found, entry) = await reader.TryReadAsync<Tiny>(id);
            result.Add($"read {id}: " + (found ? $"{entry.Info.Timestamp.Ticks}/{entry.Info.Flags}/{entry.Payload.Value}" : "-"));
        }
        // Beyond the end of the closed segments.
        foreach (uint sequence in ids.Select(id => id.SegmentSequence).Distinct())
        {
            uint count = (uint)ids.Count(id => id.SegmentSequence == sequence);
            var (found, _) = await reader.TryReadAsync<Tiny>(new LogEntryId(sequence, count));
            result.Add($"read {sequence}/{count}: {found}");
        }
        return result;
    }

    private async Task<List<string>> Snapshot(IReadOnlyList<LogEntryId> ids)
    {
        using var reader = CreateReader();
        return await Snapshot(reader, ids);
    }

    private static async Task<List<int>> LiveValues(LogReader reader) => (await reader.QueryAsync<Tiny>(new LogQuery())).Select(e => e.Payload.Value).ToList();

    [Theory]
    [InlineData(1, LogPositionSize.Bytes4)]
    [InlineData(8, LogPositionSize.Bytes4)]
    [InlineData(0, LogPositionSize.Bytes4)]
    [InlineData(8, LogPositionSize.Bytes8)]
    public async Task CompressIndex_KeepsAllQueryResults(int recordsPerBlock, LogPositionSize positions)
    {
        positionSize = positions;
        List<LogEntryId> ids;
        using (var writer = CreateWriter())
        {
            ids = Fill(writer, 3, 101);
            Assert.True(await writer.TryDeleteAsync(ids[3]));
            Assert.True(await writer.TryDeleteAsync(ids[150]));
            Assert.True(await writer.TryDeleteAsync(ids[201]));
        }
        var before = await Snapshot(ids);

        Assert.True(LogCompressedIndex.CompressIndex(IndexFile(1), recordsPerBlock: recordsPerBlock));
        Assert.True(LogCompressedIndex.CompressIndex(IndexFile(2), recordsPerBlock: recordsPerBlock));
        Assert.True(IsIndexCompressed(1));
        Assert.True(IsIndexCompressed(2));
        Assert.False(IsIndexCompressed(3));
        // Already compressed: unchanged.
        Assert.False(LogCompressedIndex.CompressIndex(IndexFile(1), recordsPerBlock: recordsPerBlock));
        Assert.Throws<InvalidOperationException>(() => LogCompressedIndex.CompressIndex(IndexFile(3)));

        Assert.Equal(before, await Snapshot(ids));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(LogCompressedIndex.MaxRecordsPerBlock * 2)]
    public void CompressIndex_RejectsInvalidRecordsPerBlock(int recordsPerBlock)
    {
        using (var writer = CreateWriter()) Fill(writer, 2, 10, spreadTimes: false);
        Assert.Throws<ArgumentOutOfRangeException>(() => LogCompressedIndex.CompressIndex(IndexFile(1), recordsPerBlock: recordsPerBlock));
        Assert.False(IsIndexCompressed(1));
    }

    [Fact]
    public void CompressIndex_ShrinksIndexOfTinyEntries()
    {
        using (var writer = CreateWriter()) Fill(writer, 2, 5000, spreadTimes: false);
        long before = new FileInfo(IndexFile(1)).Length;
        Assert.True(LogCompressedIndex.CompressIndex(IndexFile(1)));
        long after = new FileInfo(IndexFile(1)).Length;
        Assert.True(after * 3 < before, $"Compressed index has {after} bytes, uncompressed {before}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Maintenance_CompressesIndexes_DeletesReachOpenReaders(bool secureDelete)
    {
        using var writer = CreateWriter(TimeSpan.Zero, compressIndex: true, secureDelete: secureDelete);
        var ids = Fill(writer, 3, 100);
        using var reader = CreateReader();
        var expected = await LiveValues(reader);
        // Opens handles of all segments, so the reader holds the uncompressed indexes.
        foreach (var id in ids) Assert.True((await reader.TryReadAsync<Tiny>(id)).found);

        var result = await writer.RunMaintenanceAsync();
        Assert.Equal(2, result.CompressedSegments);
        Assert.Equal(2, result.CompressedIndexes);
        Assert.True(IsIndexCompressed(1));
        Assert.True(IsIndexCompressed(2));
        Assert.False(IsIndexCompressed(3));

        // Deleted after the index files were replaced: the reader must not keep serving them from its old handles.
        Assert.True(await writer.TryDeleteAsync(ids[5]));
        Assert.False(await writer.TryDeleteAsync(ids[5]));
        Assert.True(await writer.TryDeleteAsync(ids[199]));
        Assert.True(await writer.TryDeleteAsync(ids[250]));
        Assert.False((await reader.TryReadAsync<Tiny>(ids[5])).found);
        Assert.False((await reader.TryReadAsync<Tiny>(ids[199])).found);
        Assert.True((await reader.TryReadAsync<Tiny>(ids[6])).found);
        expected.RemoveAll(v => v == 5 || v == 199 || v == 250);
        Assert.Equal(expected, await LiveValues(reader));

        result = await writer.RunMaintenanceAsync();
        Assert.Equal(0, result.CompressedSegments);
        Assert.Equal(0, result.CompressedIndexes);

        writer.Dispose();
        Assert.False(File.Exists(Path.Combine(directory, LogWriter.ZeroingJournalFileName)));
        using var reopened = CreateWriter(TimeSpan.Zero, compressIndex: true, secureDelete: secureDelete);
        Assert.False(await reopened.TryDeleteAsync(ids[199]));
        Assert.True(await reopened.TryDeleteAsync(ids[0]));
        expected.Remove(0);
        using var newReader = CreateReader();
        Assert.Equal(expected, await LiveValues(newReader));
        Assert.Equal(expected, await LiveValues(reader));
    }

    [Fact]
    public async Task Maintenance_CatchesUpOnCompressedSegments_AndRemovesLeftoverTempFiles()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero))
        {
            ids = Fill(writer, 3, 50);
            var result = await writer.RunMaintenanceAsync();
            Assert.Equal(2, result.CompressedSegments);
            Assert.Equal(0, result.CompressedIndexes);
        }
        Assert.False(IsIndexCompressed(1));
        var before = await Snapshot(ids);

        // Leftover of an interrupted index compression.
        string tempFile = IndexFile(1) + LogCompressedSegment.TempExtension;
        File.WriteAllBytes(tempFile, new byte[] { 1, 2, 3 });
        using (var writer = CreateWriter(TimeSpan.Zero, compressIndex: true))
        {
            Assert.False(File.Exists(tempFile));
            var result = await writer.RunMaintenanceAsync();
            Assert.Equal(0, result.CompressedSegments);
            Assert.Equal(2, result.CompressedIndexes);
            result = await writer.RunMaintenanceAsync();
            Assert.Equal(0, result.CompressedIndexes);
        }
        Assert.True(IsIndexCompressed(1));
        Assert.True(IsIndexCompressed(2));
        Assert.Equal(before, await Snapshot(ids));
    }

    [Fact]
    public async Task Writer_ReopensWithCompressedIndexes_RestoresMonotonicValuesAndHandles()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter())
        {
            // The active segment stays empty, so the writer restores the monotonic values from the previous (compressed) index.
            ids = Fill(writer, 3, 60, trailingRollover: true);
        }
        for (uint s = 1; s <= 3; s++) Assert.True(LogCompressedIndex.CompressIndex(IndexFile(s), recordsPerBlock: 8));
        var before = await Snapshot(ids);
        // Rebuilt from the record headers of all segments on open.
        File.Delete(Path.Combine(directory, LogHandleTableFile.FileName));

        using (var writer = CreateWriter())
        {
            Assert.Throws<ArgumentException>(() => writer.Append(new Tiny { Value = 10 }));
            writer.Append(new Tiny { Value = 180 });
            writer.Append(new Tiny { Value = 181 });
            await writer.FlushAsync();
        }
        static bool IsRead(string line) => line.StartsWith("read ");
        Assert.Equal(before.Where(IsRead), (await Snapshot(ids)).Where(IsRead));
        // Source lookups resolve the handles of the compressed segments through the rebuilt table.
        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(0, 182).Where(v => v % 3 == 1),
            (await reader.QueryAsync<Tiny>(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(SrcField, "s1") } })).Select(e => e.Payload.Value));
    }

    [Fact]
    public async Task DamagedDescriptor_IsRejected()
    {
        using (var writer = CreateWriter()) Fill(writer, 2, 20, spreadTimes: false);
        string indexFile = IndexFile(1);
        Assert.True(LogCompressedIndex.CompressIndex(indexFile));
        ReadHeader(indexFile, out long headerSize);
        var bytes = File.ReadAllBytes(indexFile);
        bytes[headerSize + 8] ^= 0x01;
        File.WriteAllBytes(indexFile, bytes);

        using var reader = CreateReader();
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.QueryAsync<Tiny>(new LogQuery()));
    }

    [Fact]
    public async Task DamagedBlockTable_IsRejected()
    {
        using (var writer = CreateWriter()) Fill(writer, 2, 20, spreadTimes: false);
        string indexFile = IndexFile(1);
        Assert.True(LogCompressedIndex.CompressIndex(indexFile, recordsPerBlock: 4));
        var bytes = File.ReadAllBytes(indexFile);
        bytes[bytes.Length - 3] ^= 0x01;
        File.WriteAllBytes(indexFile, bytes);

        using var reader = CreateReader();
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.QueryAsync<Tiny>(new LogQuery()));
    }
}

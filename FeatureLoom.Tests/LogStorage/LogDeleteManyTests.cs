using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>Deleting several entries with one call (<see cref="LogWriter.TryDeleteManyAsync"/>) and its crash and error handling.</summary>
public class LogDeleteManyTests : LogStorageTestBase
{
    public class Item
    {
        public string Key { get; set; }
        public string Text { get; set; }
    }

    private const int EntriesPerSegment = 20;

    // Handle field, so it can be used as key of the key state.
    private static readonly LogIndexSchema Schema = new LogIndexSchema(
        fields: new[] { new LogFieldDefinition("key", LogFieldKind.Handle, 2) },
        typeIdSize: 1,
        headerMode: LogHeaderMode.Full);

    // Payloads are stored as plain UTF-8, so their presence can be checked in the segment bytes.
    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Item>(
            (item, stream) => { var bytes = Encoding.UTF8.GetBytes(item.Text); stream.Write(bytes, 0, bytes.Length); },
            segment => { var a = segment.AsArraySegment; return new Item { Text = Encoding.UTF8.GetString(a.Array, a.Offset, a.Count) }; },
            name: "item")
            .Field("key", item => item.Key));
        return registry;
    }

    private LogWriter CreateWriter(bool secureDelete = false, bool compress = false, bool compressIndex = false, Action<LogStorageOptions> configure = null)
    {
        var options = new LogStorageOptions
        {
            Directory = directory,
            Schema = Schema,
            Maintenance =
            {
                AutoRun = false, SecureDelete = secureDelete, CompressAfter = compress ? TimeSpan.Zero : (TimeSpan?)null, CompressIndex = compressIndex,
                // Small blocks: segments span several blocks.
                CompressionBlockSize = 128
            }
        };
        configure?.Invoke(options);
        return new LogWriter(options, CreateRegistry());
    }

    private static string Text(LogEntryId id) => $"<{id.SegmentSequence}-{id.EntryIndex}>" + new string((char)('a' + id.EntryIndex % 26), 20);

    // Segments 1..segmentCount-1 are closed, the last one is active.
    private static async Task<List<LogEntryId>> Fill(LogWriter writer, int segmentCount)
    {
        var ids = new List<LogEntryId>();
        for (uint s = 1; s <= segmentCount; s++)
        {
            for (uint i = 0; i < EntriesPerSegment; i++)
            {
                var id = writer.Append(new Item { Key = "k" + i % 5, Text = Text(new LogEntryId(s, i)) });
                Assert.Equal(new LogEntryId(s, i), id);
                ids.Add(id);
            }
            if (s < segmentCount) await writer.RolloverAsync();
        }
        return ids;
    }

    private async Task AssertLive(IEnumerable<LogEntryId> expected)
    {
        using var reader = new LogReader(directory, CreateRegistry());
        var entries = await reader.QueryAsync<Item>(new LogQuery());
        Assert.Equal(expected.OrderBy(id => id), entries.Select(e => e.Info.Id));
        foreach (var entry in entries) Assert.Equal(Text(entry.Info.Id), entry.Payload.Text);
    }

    private string JournalFile => Path.Combine(directory, LogWriter.ZeroingJournalFileName);

    private string CompressedFile(uint sequence) => SegmentFile(sequence) + LogSegmentCompressions.Default.FileExtension;

    // Uncompressed content of a segment, whether it is compressed or not.
    private byte[] ReadSegment(uint sequence)
    {
        if (File.Exists(SegmentFile(sequence))) return ReadShared(SegmentFile(sequence));
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(ReadShared(CompressedFile(sequence))));
        var data = new byte[reader.Length];
        Assert.Equal(data.Length, reader.Read(0, data, 0, data.Length));
        return data;
    }

    // State after the deleted flags were persisted but before the records were zeroed (crash or IO error).
    private void SetDeletedFlags(params LogEntryId[] ids)
    {
        foreach (var id in ids)
        {
            using var stream = new FileStream(IndexFile(id.SegmentSequence), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var header = LogIndexFileHeader.Read(stream);
            long offset = stream.Position + (long)id.EntryIndex * header.Schema.RecordSize;
            var record = new byte[header.Schema.RecordSize];
            stream.Position = offset;
            Assert.Equal(record.Length, stream.Read(record, 0, record.Length));
            LogIndexRecordCodec.WriteFlags(header.Schema, record, 0, LogIndexRecordCodec.ReadFlags(header.Schema, record, 0) | LogReservedFlags.Deleted);
            stream.Position = offset;
            stream.Write(record, 0, record.Length);
        }
    }

    private void WriteJournal(params LogEntryId[] ids)
    {
        using var stream = new FileStream(JournalFile, FileMode.Create);
        foreach (var id in ids) stream.Write(BitConverter.GetBytes(id.Value), 0, 8);
        // Torn tail of a further id.
        stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task DeletesEntriesOfAllSegments_IgnoresUnknownDeletedAndDuplicateIds(bool secureDelete, bool compress, bool compressIndex)
    {
        List<LogEntryId> live;
        var deleted = new List<LogEntryId>();
        using (var writer = CreateWriter(secureDelete, compress, compressIndex))
        {
            live = await Fill(writer, 4);
            if (compress) Assert.Equal(3, (await writer.RunMaintenanceAsync()).CompressedSegments);
            var earlier = new LogEntryId(1, 7);
            Assert.True(await writer.TryDeleteAsync(earlier));
            live.Remove(earlier);

            // Adjacent and scattered entries, including the first and last of a closed segment (3) and of the active one (4); none of segment 2.
            foreach (uint s in new uint[] { 1, 3, 4 }) deleted.AddRange(new uint[] { 0, 1, 2, 9, 11, 19 }.Select(i => new LogEntryId(s, i)));
            var random = new Random(1);
            var ids = deleted.Concat(deleted.Take(5))
                .Concat(new[] { earlier, new LogEntryId(1, EntriesPerSegment), new LogEntryId(4, EntriesPerSegment), new LogEntryId(5, 0), new LogEntryId(99, 1), new LogEntryId(0, 0) })
                .OrderBy(_ => random.Next()).ToList();

            Assert.Equal(deleted.Count, await writer.TryDeleteManyAsync(ids));
            Assert.Equal(0, await writer.TryDeleteManyAsync(ids));

            live.RemoveAll(deleted.Contains);
            await AssertLive(live);
            Assert.False(File.Exists(JournalFile));
            // Appends continue behind the deleted entries.
            var next = new LogEntryId(4, EntriesPerSegment);
            Assert.Equal(next, writer.Append(new Item { Key = "k", Text = Text(next) }));
            live.Add(next);
            await AssertLive(live);
        }

        foreach (uint s in new uint[] { 1, 2, 3, 4 })
        {
            var data = ReadSegment(s);
            foreach (var id in live.Where(id => id.SegmentSequence == s)) Assert.True(Contains(data, Text(id)), $"{id} is damaged.");
            foreach (var id in deleted.Where(id => id.SegmentSequence == s)) Assert.Equal(!secureDelete, Contains(data, Text(id)));
        }
        using (CreateWriter(secureDelete)) await AssertLive(live);
    }

    [Fact]
    public async Task DeletedAfterCompaction_AreRecompactedTogether()
    {
        using var writer = CreateWriter(compress: true, configure: o => o.Maintenance.RecompactThreshold = 0);
        var live = await Fill(writer, 3);
        Assert.Equal(2, (await writer.RunMaintenanceAsync()).CompressedSegments);
        var deleted = new[] { new LogEntryId(1, 3), new LogEntryId(1, 15), new LogEntryId(2, 4) };

        Assert.Equal(3, await writer.TryDeleteManyAsync(deleted));
        Assert.Equal(3 * 8, new FileInfo(Path.Combine(directory, LogWriter.CompactionJournalFileName)).Length);
        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RecompactedSegments);

        foreach (var id in deleted) Assert.False(Contains(ReadSegment(id.SegmentSequence), Text(id)));
        live.RemoveAll(deleted.Contains);
        await AssertLive(live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletesRetiredValuesOfRemovedSegments(bool secureDelete)
    {
        using var writer = CreateWriter(secureDelete, configure: o =>
        {
            o.KeyState = new LogKeyStatePolicy { KeyFields = new[] { "key" } };
            o.Retention.MaxSegmentCount = 0;
        });
        var a = writer.Append(new Item { Key = "a", Text = "value-a" });
        await writer.RolloverAsync();
        var b = writer.Append(new Item { Key = "b", Text = "value-b" });
        var c = writer.Append(new Item { Key = "c", Text = "value-c" });
        await writer.RolloverAsync();
        var d = writer.Append(new Item { Key = "d", Text = "value-d" });
        var e = writer.Append(new Item { Key = "e", Text = "value-e" });
        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);

        // Retired values of two removed segments and an entry of the active one; (1, 5) never existed.
        Assert.Equal(3, await writer.TryDeleteManyAsync(new[] { c, d, a, new LogEntryId(1, 5) }));
        Assert.Equal(0, await writer.TryDeleteManyAsync(new[] { a, c, d }));

        using var reader = new LogReader(directory, CreateRegistry());
        Assert.Equal(new[] { b, e }, (await reader.QueryLatestAsync<Item>(new LogQuery())).Select(entry => entry.Info.Id));
        var retired = File.ReadAllBytes(Path.Combine(directory, "keys.retired"));
        Assert.True(Contains(retired, "value-b"));
        Assert.False(Contains(retired, "value-a"));
        Assert.False(Contains(retired, "value-c"));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task SecureDelete_KeepsJournalOfEarlierFailedDelete(uint nextDeleteSegment)
    {
        var failed = new LogEntryId(1, 5);
        List<LogEntryId> live;
        using (var writer = CreateWriter(secureDelete: true))
        {
            live = await Fill(writer, 2);
            // A delete that failed after setting the flag, e.g. because the segment file could not be opened. It leaves its journal.
            SetDeletedFlags(failed);
            WriteJournal(failed);
            var next = new LogEntryId(nextDeleteSegment, 8);

            Assert.True(await writer.TryDeleteAsync(next));

            Assert.False(Contains(ReadSegment(nextDeleteSegment), Text(next)));
            Assert.True(Contains(ReadSegment(1), Text(failed)));
            // The torn tail is overwritten, so both ids stay readable.
            Assert.Equal(new[] { failed.Value, next.Value }, new[] { 0, 8 }.Select(i => BitConverter.ToUInt64(File.ReadAllBytes(JournalFile), i)));
            Assert.Equal(16, new FileInfo(JournalFile).Length);
            live.Remove(failed);
            live.Remove(next);
        }

        using (CreateWriter(secureDelete: true)) Assert.False(File.Exists(JournalFile));
        Assert.False(Contains(ReadSegment(1), Text(failed)));
        await AssertLive(live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedSecureDelete_IsCompletedOnOpen(bool compress)
    {
        List<LogEntryId> live;
        using (var writer = CreateWriter(secureDelete: true, compress: compress))
        {
            live = await Fill(writer, 3);
            await writer.RunMaintenanceAsync();
        }
        var deleted = new[] { new LogEntryId(3, 4), new LogEntryId(1, 19), new LogEntryId(1, 2), new LogEntryId(2, 0), new LogEntryId(3, 5) };
        SetDeletedFlags(deleted);
        // Also names an entry whose flag was not written before the crash: it stays intact.
        WriteJournal(deleted.Concat(new[] { new LogEntryId(1, 3), deleted[0] }).ToArray());

        using (CreateWriter(secureDelete: true, compress: compress)) Assert.False(File.Exists(JournalFile));

        foreach (var id in deleted) Assert.False(Contains(ReadSegment(id.SegmentSequence), Text(id)), $"{id} is not zeroed.");
        live.RemoveAll(deleted.Contains);
        await AssertLive(live);
    }

    [Fact]
    public async Task InterruptedSecureDelete_ZeroesIntactBlocks_IfAnotherOneIsDamaged()
    {
        using (var writer = CreateWriter(secureDelete: true, compress: true))
        {
            await Fill(writer, 2);
            await writer.RunMaintenanceAsync();
        }
        var damagedId = new LogEntryId(1, 0);
        var intactId = new LogEntryId(1, 19);
        SetDeletedFlags(damagedId, intactId);
        WriteJournal(damagedId, intactId);
        // The first block starts at the beginning of the file.
        string file = CompressedFile(1);
        var bytes = File.ReadAllBytes(file);
        int firstBlockLength;
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(bytes))) firstBlockLength = reader.GetCompressedBlockLength(0);
        bytes[firstBlockLength / 2] ^= 0xFF;
        File.WriteAllBytes(file, bytes);

        using (CreateWriter(secureDelete: true, compress: true)) Assert.False(File.Exists(JournalFile));

        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(File.ReadAllBytes(file))))
        {
            int last = reader.BlockCount - 1;
            Assert.True(last > 0);
            var block = new byte[reader.GetBlockLength(last)];
            Assert.Equal(block.Length, reader.Read(reader.GetBlockStart(last), block, 0, block.Length));
            Assert.False(Contains(block, Text(intactId)));
            Assert.Throws<InvalidDataException>(() => reader.Read(0, new byte[1], 0, 1));
        }
    }

    [Fact]
    public async Task EmptyNullCancelledAndDisposed()
    {
        var writer = CreateWriter();
        var ids = await Fill(writer, 2);
        Assert.Equal(0, await writer.TryDeleteManyAsync(new LogEntryId[0]));
        Assert.Throws<ArgumentNullException>(() => { _ = writer.TryDeleteManyAsync(null); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.TryDeleteManyAsync(ids, new CancellationToken(true)));
        await AssertLive(ids);
        writer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => writer.TryDeleteManyAsync(ids));
    }

    [Fact]
    public async Task DeletesEntriesOfQueuedAppends()
    {
        using var writer = CreateWriter();
        var kept = new LogEntryId(1, 0);
        var appends = Enumerable.Range(0, 3).Select(i => writer.AppendAsync(new Item { Key = "k", Text = Text(new LogEntryId(1, (uint)i)) })).ToList();
        Assert.Equal(2, await writer.TryDeleteManyAsync(new[] { new LogEntryId(1, 2), new LogEntryId(1, 1) }));
        await Task.WhenAll(appends);
        await AssertLive(new[] { kept });
    }
}

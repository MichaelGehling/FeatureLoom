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

public class LogMaintenanceTests : IDisposable
{
    public class Secret
    {
        public int Level { get; set; }
        public string Text { get; set; }
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogMaintenanceTests", Guid.NewGuid().ToString("N"));
    // Small blocks: segments span several blocks, so rewrites copy unaffected blocks.
    private const int BlockSize = 64;

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static readonly LogIndexSchema Schema = new LogIndexSchema(
        fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
        typeIdSize: 1,
        headerMode: LogHeaderMode.Full);

    // Payloads are stored as plain UTF-8, so their presence can be checked in the (decompressed) segment bytes.
    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Secret>(
            (s, stream) => { var bytes = Encoding.UTF8.GetBytes(s.Text); stream.Write(bytes, 0, bytes.Length); },
            segment => { var a = segment.AsArraySegment; return new Secret { Text = Encoding.UTF8.GetString(a.Array, a.Offset, a.Count) }; },
            name: "secret")
            .Field("level", s => (ulong)s.Level));
        return registry;
    }

    private LogWriter CreateWriter(TimeSpan? compressAfter, bool autoRun = false, bool secureDelete = false, ILogSegmentCompression compression = null, bool compact = true,
        double? recompactThreshold = 0.25) =>
        new LogWriter(new LogStorageOptions
        {
            Directory = directory,
            Schema = Schema,
            Maintenance =
            {
                CompressAfter = compressAfter, AutoRun = autoRun, SecureDelete = secureDelete, CompressionBlockSize = BlockSize, Compression = compression,
                CompactClosedSegments = compact, RecompactThreshold = recompactThreshold
            },
        }, CreateRegistry());

    private LogReader CreateReader() => new LogReader(directory, CreateRegistry());

    private string IndexFile(uint sequence) => Assert.Single(Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(sequence)));

    private string SegmentFile(uint sequence) => Path.ChangeExtension(IndexFile(sequence), LogSegmentFiles.SegmentExtension);

    private string CompressedFile(uint sequence) => SegmentFile(sequence) + LogSegmentCompressions.Default.FileExtension;

    private string JournalFile => Path.Combine(directory, LogWriter.ZeroingJournalFileName);

    private string CompactionJournal => Path.Combine(directory, LogWriter.CompactionJournalFileName);

    private static byte[] ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    // Via LogCompressedSegmentReader: GZipStream of .NET Framework stops after the first gzip member.
    private static byte[] Decompress(string compressedFile)
    {
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(ReadShared(compressedFile)));
        var data = new byte[reader.Length];
        Assert.Equal(data.Length, reader.Read(0, data, 0, data.Length));
        return data;
    }

    private long[] ReadPositions(uint sequence)
    {
        var bytes = ReadShared(IndexFile(sequence));
        using var stream = new MemoryStream(bytes);
        var header = LogIndexFileHeader.Read(stream);
        int headerSize = (int)stream.Position;
        int recordSize = header.Schema.RecordSize;
        var positions = new long[(bytes.Length - headerSize) / recordSize];
        for (int i = 0; i < positions.Length; i++) positions[i] = (long)LogIndexRecordCodec.ReadPosition(header.Schema, bytes, headerSize + i * recordSize);
        return positions;
    }

    private static bool Contains(byte[] data, string text)
    {
        var pattern = Encoding.UTF8.GetBytes(text);
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            int j = 0;
            while (j < pattern.Length && data[i + j] == pattern[j]) j++;
            if (j == pattern.Length) return true;
        }
        return false;
    }

    // Full header: payload length (0-3) and the one-byte meta length behind the CRC are kept.
    private static void AssertZeroed(byte[] before, byte[] after, long start, long end)
    {
        Assert.Equal(before.Length, after.Length);
        for (long i = 0; i < before.Length; i++)
        {
            long offset = i - start;
            bool kept = i < start || i >= end || offset < 4 || offset == 8;
            if (kept) Assert.True(before[i] == after[i], $"Byte {i} changed.");
            else Assert.True(after[i] == 0, $"Byte {i} (record offset {offset}) is not zeroed.");
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < timeout) await Task.Delay(10);
        Assert.True(condition(), "Condition not reached in time.");
    }

    // Segments 1..segmentCount-1 are closed, the last one is active; entry texts are "s{segment}-{index}" padded to span several blocks.
    private static List<LogEntryId> Fill(LogWriter writer, int segmentCount, int entriesPerSegment = 10)
    {
        var ids = new List<LogEntryId>();
        for (int s = 1; s <= segmentCount; s++)
        {
            for (int i = 0; i < entriesPerSegment; i++) ids.Add(writer.Append(new Secret { Level = i, Text = Text(s, i) }));
            if (s < segmentCount) writer.RolloverAsync().Wait();
        }
        writer.FlushAsync().Wait();
        return ids;
    }

    private static string Text(int segment, int index) => $"s{segment}-{index}-" + new string((char)('a' + index), 20 + index * 3);

    private static IEnumerable<string> Texts(int segmentCount, int entriesPerSegment = 10) =>
        Enumerable.Range(1, segmentCount).SelectMany(s => Enumerable.Range(0, entriesPerSegment).Select(i => Text(s, i)));

    private async Task<List<string>> QueryTexts()
    {
        using var reader = CreateReader();
        return (await reader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text).ToList();
    }

    [Fact]
    public async Task AutoRun_CompressesClosedSegmentsAfterRollover_NeverTheActiveOne()
    {
        using (var writer = CreateWriter(TimeSpan.Zero, autoRun: true))
        {
            Fill(writer, 3);
            await WaitUntil(() => File.Exists(CompressedFile(1)) && File.Exists(CompressedFile(2)));
            // The original is deleted after the compressed file appears; an explicit run waits for the automatic one.
            await writer.RunMaintenanceAsync();
            Assert.False(File.Exists(SegmentFile(1)));
            Assert.False(File.Exists(SegmentFile(2)));
            Assert.True(File.Exists(SegmentFile(3)));
            Assert.False(File.Exists(CompressedFile(3)));
            Assert.Empty(Directory.GetFiles(directory, "*" + LogCompressedSegment.TempExtension));
            Assert.Equal(Texts(3), await QueryTexts());

            // A further rollover is picked up as well.
            await writer.RolloverAsync();
            writer.Append(new Secret { Level = 1, Text = "s4" });
            await WaitUntil(() => File.Exists(CompressedFile(3)));
            Assert.Equal(Texts(3).Concat(new[] { "s4" }), await QueryTexts());
        }

        using (var writer = CreateWriter(TimeSpan.Zero, autoRun: true)) writer.Append(new Secret { Level = 1, Text = "after-reopen" });
        Assert.Equal(Texts(3).Concat(new[] { "s4", "after-reopen" }), await QueryTexts());
    }

    [Fact]
    public async Task RunMaintenance_CompressesOnlyDueSegments()
    {
        using (var writer = CreateWriter(TimeSpan.FromHours(1)))
        {
            Fill(writer, 3);
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).CompressedSegments);
        }
        Assert.Empty(Directory.GetFiles(directory, "*" + LogSegmentCompressions.Default.FileExtension));

        using (var writer = CreateWriter(null)) Assert.Equal(0, (await writer.RunMaintenanceAsync()).CompressedSegments);
        Assert.Empty(Directory.GetFiles(directory, "*" + LogSegmentCompressions.Default.FileExtension));

        using (var writer = CreateWriter(TimeSpan.Zero))
        {
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).CompressedSegments);
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).CompressedSegments);
        }
        Assert.True(File.Exists(CompressedFile(1)));
        Assert.True(File.Exists(CompressedFile(2)));
        Assert.True(File.Exists(SegmentFile(3)));
        Assert.Equal(Texts(3), await QueryTexts());
    }

    [Fact]
    public async Task RunMaintenance_KeepsOpenReadersWorking()
    {
        using var writer = CreateWriter(TimeSpan.Zero);
        Fill(writer, 3);
        using var reader = CreateReader();
        Assert.Equal(Texts(3), (await reader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));

        Assert.Equal(2, (await writer.RunMaintenanceAsync()).CompressedSegments);
        Assert.Equal(Texts(3), (await reader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));
        Assert.Equal(Texts(3), await QueryTexts());
    }

    [Fact]
    public async Task RunMaintenance_Cancelled_LeavesSegmentsUncompressed()
    {
        using var writer = CreateWriter(TimeSpan.Zero);
        Fill(writer, 3);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.RunMaintenanceAsync(cts.Token));
        Assert.Empty(Directory.GetFiles(directory, "*.gz*"));
        Assert.True(File.Exists(SegmentFile(1)));
    }

    [Fact]
    public async Task RunMaintenance_AfterDispose_Throws()
    {
        var writer = CreateWriter(TimeSpan.Zero);
        writer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => writer.RunMaintenanceAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LogCompressedSegment.MaxTargetBlockSize + 1)]
    public void InvalidCompressionBlockSize_Throws(int blockSize)
    {
        var options = new LogStorageOptions { Directory = directory, Schema = Schema, Maintenance = { CompressionBlockSize = blockSize } };
        Assert.Throws<ArgumentException>(() => new LogWriter(options, CreateRegistry()));
    }

    [Fact]
    public void NegativeCompressAfter_Throws()
    {
        var options = new LogStorageOptions { Directory = directory, Schema = Schema, Maintenance = { CompressAfter = TimeSpan.FromSeconds(-1) } };
        Assert.Throws<ArgumentException>(() => new LogWriter(options, CreateRegistry()));
    }

    [Fact]
    public async Task SecureDelete_InCompressedSegment_ZeroesOnlyThatRecord()
    {
        using var writer = CreateWriter(TimeSpan.Zero, secureDelete: true);
        var ids = Fill(writer, 2);
        var original = ReadShared(SegmentFile(1));
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        // Holds the compressed file open across the rewrite.
        using var openReader = CreateReader();
        Assert.Equal(Texts(2), (await openReader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));

        Assert.True(await writer.TryDeleteAsync(ids[4]));
        Assert.False(await writer.TryDeleteAsync(ids[4]));

        var positions = ReadPositions(1);
        AssertZeroed(original, Decompress(CompressedFile(1)), positions[4], positions[5]);
        Assert.False(File.Exists(SegmentFile(1)));
        Assert.False(File.Exists(JournalFile));
        Assert.Empty(Directory.GetFiles(directory, "*" + LogCompressedSegment.TempExtension));

        var expected = Texts(2).Where(t => t != Text(1, 4)).ToList();
        Assert.Equal(expected, await QueryTexts());
        // The open reader keeps its (old) file content; the deleted flag in the index hides the entry.
        Assert.Equal(expected, (await openReader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));
    }

    [Fact]
    public async Task SecureDelete_WithBothFiles_ZeroesBoth()
    {
        using var writer = CreateWriter(TimeSpan.Zero, secureDelete: true);
        var ids = Fill(writer, 2);
        var original = ReadShared(SegmentFile(1));
        string segmentFile = SegmentFile(1);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        // State after a crash between rename and deletion of the segment file.
        File.WriteAllBytes(segmentFile, original);

        Assert.True(await writer.TryDeleteAsync(ids[2]));

        var positions = ReadPositions(1);
        AssertZeroed(original, ReadShared(segmentFile), positions[2], positions[3]);
        AssertZeroed(original, Decompress(CompressedFile(1)), positions[2], positions[3]);
    }

    [Fact]
    public async Task Delete_WithoutSecureDelete_KeepsCompressedFile()
    {
        using var writer = CreateWriter(TimeSpan.Zero);
        var ids = Fill(writer, 2);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        var before = ReadShared(CompressedFile(1));

        Assert.True(await writer.TryDeleteAsync(ids[3]));

        Assert.Equal(before, ReadShared(CompressedFile(1)));
        Assert.Equal(Texts(2).Where(t => t != Text(1, 3)), await QueryTexts());
    }

    [Fact]
    public async Task EnablingSecureDelete_OnCompressedSegment_ZeroesEarlierDeletedEntries()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero, compact: false))
        {
            ids = Fill(writer, 2);
            Assert.True(await writer.TryDeleteAsync(ids[1]));
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        }
        Assert.True(Contains(Decompress(CompressedFile(1)), Text(1, 1)));

        using (var writer = CreateWriter(TimeSpan.Zero, secureDelete: true)) Assert.True(await writer.TryDeleteAsync(ids[7]));

        var content = Decompress(CompressedFile(1));
        Assert.False(Contains(content, Text(1, 1)));
        Assert.False(Contains(content, Text(1, 7)));
        Assert.True(Contains(content, Text(1, 0)));
        Assert.True(Contains(content, Text(1, 8)));
        Assert.Equal(Texts(2).Where(t => t != Text(1, 1) && t != Text(1, 7)), await QueryTexts());
    }

    private static LogCompressedSegmentFooter ReadFooter(string compressedFile)
    {
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(ReadShared(compressedFile)));
        return reader.Footer;
    }

    private async Task<List<(LogEntryId id, string text)>> QueryAllIncludingDeleted()
    {
        using var reader = CreateReader();
        return (await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0 })).Select(e => (e.Info.Id, e.Payload.Text)).ToList();
    }

    [Fact]
    public async Task Compaction_ZeroesDeletedRecords_KeepsIdsAndPositions()
    {
        using var writer = CreateWriter(TimeSpan.Zero);
        var ids = Fill(writer, 2);
        Assert.True(await writer.TryDeleteAsync(ids[4]));
        var original = ReadShared(SegmentFile(1));
        var positions = ReadPositions(1);

        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);

        Assert.True(ReadFooter(CompressedFile(1)).IsCompacted);
        Assert.Equal(positions, ReadPositions(1));
        // Same layout as a secure delete: only the record of the deleted entry is zeroed (length information kept).
        AssertZeroed(original, Decompress(CompressedFile(1)), positions[4], positions[5]);
        Assert.Equal(Texts(2).Where(t => t != Text(1, 4)), await QueryTexts());
        // Queries that include deleted entries skip the zeroed record; all other ids are unchanged.
        var expected = ids.Zip(Texts(2), (id, text) => (id, text)).Where(e => e.id != ids[4]).ToList();
        Assert.Equal(expected, await QueryAllIncludingDeleted());
    }

    [Fact]
    public async Task Compaction_Disabled_KeepsDeletedRecordsReadable()
    {
        using var writer = CreateWriter(TimeSpan.Zero, compact: false);
        var ids = Fill(writer, 2);
        Assert.True(await writer.TryDeleteAsync(ids[4]));
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);

        Assert.False(ReadFooter(CompressedFile(1)).IsCompacted);
        Assert.True(Contains(Decompress(CompressedFile(1)), Text(1, 4)));
        Assert.Equal(ids.Zip(Texts(2), (id, text) => (id, text)).ToList(), await QueryAllIncludingDeleted());
    }

    [Fact]
    public async Task DeleteAfterCompaction_IsNotReturned_AndSecureDeleteKeepsTheFlag()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero))
        {
            ids = Fill(writer, 2);
            Assert.True(await writer.TryDeleteAsync(ids[1]));
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
            // Not zeroed (no secure delete), but its record is never returned from a compacted segment.
            Assert.True(await writer.TryDeleteAsync(ids[3]));
        }
        Assert.True(Contains(Decompress(CompressedFile(1)), Text(1, 3)));
        Assert.DoesNotContain(await QueryAllIncludingDeleted(), e => e.id == ids[1] || e.id == ids[3]);

        // The first secure delete zeroes the earlier deleted entries; the rewritten file stays compacted.
        using (var writer = CreateWriter(TimeSpan.Zero, secureDelete: true)) Assert.True(await writer.TryDeleteAsync(ids[7]));
        var content = Decompress(CompressedFile(1));
        Assert.False(Contains(content, Text(1, 1)));
        Assert.False(Contains(content, Text(1, 3)));
        Assert.False(Contains(content, Text(1, 7)));
        Assert.True(ReadFooter(CompressedFile(1)).IsCompacted);
        Assert.Equal(Texts(2).Where(t => t != Text(1, 1) && t != Text(1, 3) && t != Text(1, 7)), await QueryTexts());
    }

    [Fact]
    public async Task Compaction_ShrinksCompressedFile()
    {
        // Incompressible payloads; 9 of 10 entries deleted.
        var random = new Random(5);
        string RandomText() => string.Concat(Enumerable.Range(0, 400).Select(_ => (char)('!' + random.Next(90))));
        var texts = Enumerable.Range(0, 200).Select(_ => RandomText()).ToList();
        async Task<long> CompressedSize(bool compact)
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
            using var writer = new LogWriter(new LogStorageOptions
            {
                Directory = directory,
                Schema = Schema,
                Maintenance = { CompressAfter = TimeSpan.Zero, AutoRun = false, CompactClosedSegments = compact },
            }, CreateRegistry());
            var ids = texts.Select(t => writer.Append(new Secret { Text = t })).ToList();
            await writer.RolloverAsync();
            for (int i = 0; i < ids.Count; i++) if (i % 10 != 0) Assert.True(await writer.TryDeleteAsync(ids[i]));
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
            Assert.Equal(texts.Where((t, i) => i % 10 == 0), await QueryTexts());
            return new FileInfo(CompressedFile(1)).Length;
        }

        long full = await CompressedSize(false);
        long compacted = await CompressedSize(true);
        Assert.True(compacted * 4 < full, $"Compacted {compacted} B, uncompacted {full} B.");
    }

    [Fact]
    public async Task Recompaction_ZeroesRecordsDeletedAfterCompaction_KeepsIdsAndPositions()
    {
        using var writer = CreateWriter(TimeSpan.Zero, recompactThreshold: 0);
        var ids = Fill(writer, 2);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        var original = Decompress(CompressedFile(1));
        var positions = ReadPositions(1);

        Assert.True(await writer.TryDeleteAsync(ids[4]));
        Assert.Equal(8, new FileInfo(CompactionJournal).Length);
        var result = await writer.RunMaintenanceAsync();

        Assert.Equal(1, result.RecompactedSegments);
        Assert.False(File.Exists(CompactionJournal));
        Assert.True(ReadFooter(CompressedFile(1)).IsCompacted);
        Assert.Equal(positions, ReadPositions(1));
        AssertZeroed(original, Decompress(CompressedFile(1)), positions[4], positions[5]);
        var expected = ids.Zip(Texts(2), (id, text) => (id, text)).Where(e => e.id != ids[4]).ToList();
        Assert.Equal(expected, await QueryAllIncludingDeleted());
        Assert.Equal(0, (await writer.RunMaintenanceAsync()).RecompactedSegments);
    }

    [Fact]
    public async Task Recompaction_WaitsForThreshold_AcrossReopen()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero))
        {
            ids = Fill(writer, 2);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
            // The shortest record: far below 25 % of the segment.
            Assert.True(await writer.TryDeleteAsync(ids[0]));
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RecompactedSegments);
            Assert.Equal(8, new FileInfo(CompactionJournal).Length);
        }
        Assert.True(Contains(Decompress(CompressedFile(1)), Text(1, 0)));

        using (var writer = CreateWriter(TimeSpan.Zero))
        {
            Assert.True(await writer.TryDeleteAsync(ids[7]));
            Assert.True(await writer.TryDeleteAsync(ids[8]));
            Assert.True(await writer.TryDeleteAsync(ids[9]));
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RecompactedSegments);
        }
        Assert.False(File.Exists(CompactionJournal));
        var content = Decompress(CompressedFile(1));
        foreach (int i in new[] { 0, 7, 8, 9 }) Assert.False(Contains(content, Text(1, i)));
        Assert.True(Contains(content, Text(1, 6)));
        Assert.Equal(Texts(2).Where(t => t != Text(1, 0) && t != Text(1, 7) && t != Text(1, 8) && t != Text(1, 9)), await QueryTexts());
    }

    [Fact]
    public async Task Recompaction_ShrinksCompressedFile()
    {
        // Incompressible payloads; 9 of 10 entries deleted after the compaction.
        var random = new Random(7);
        var texts = Enumerable.Range(0, 200).Select(_ => string.Concat(Enumerable.Range(0, 400).Select(_ => (char)('!' + random.Next(90))))).ToList();
        using var writer = new LogWriter(new LogStorageOptions
        {
            Directory = directory,
            Schema = Schema,
            Maintenance = { CompressAfter = TimeSpan.Zero, AutoRun = false },
        }, CreateRegistry());
        var ids = texts.Select(t => writer.Append(new Secret { Text = t })).ToList();
        await writer.RolloverAsync();
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        long before = new FileInfo(CompressedFile(1)).Length;

        for (int i = 0; i < ids.Count; i++) if (i % 10 != 0) Assert.True(await writer.TryDeleteAsync(ids[i]));
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RecompactedSegments);

        long after = new FileInfo(CompressedFile(1)).Length;
        Assert.True(after * 4 < before, $"Recompacted {after} B, before {before} B.");
        Assert.Equal(texts.Where((t, i) => i % 10 == 0), await QueryTexts());
    }

    [Fact]
    public async Task Recompaction_DropsJournalEntriesThatNeedNoZeroing()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero, compact: false))
        {
            ids = Fill(writer, 2);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
            // Compression without compaction: recompaction is disabled, nothing is journaled.
            Assert.True(await writer.TryDeleteAsync(ids[1]));
            Assert.False(File.Exists(CompactionJournal));
        }
        var original = Decompress(CompressedFile(1));
        using (var writer = CreateWriter(TimeSpan.Zero, recompactThreshold: 0))
        {
            // Segment 2 gets compacted.
            await writer.RolloverAsync();
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
            // Uncompacted segment: readers may return its deleted entries, so they stay.
            Assert.True(await writer.TryDeleteAsync(ids[2]));
            Assert.Equal(8, new FileInfo(CompactionJournal).Length);
            // Foreign content: a removed segment (0), the active one, an entry that is not deleted, an unknown entry index and a torn tail.
            using (var journal = new FileStream(CompactionJournal, FileMode.Append))
            {
                foreach (var id in new[] { new LogEntryId(0, 1), new LogEntryId(3, 0), ids[12], new LogEntryId(2, 1000) })
                {
                    var bytes = BitConverter.GetBytes(id.Value);
                    if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
                    journal.Write(bytes, 0, bytes.Length);
                }
                journal.Write(new byte[] { 1, 2, 3 }, 0, 3);
            }
            var segment2 = ReadShared(CompressedFile(2));
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RecompactedSegments);
            Assert.False(File.Exists(CompactionJournal));
            Assert.Equal(original, Decompress(CompressedFile(1)));
            Assert.Equal(segment2, ReadShared(CompressedFile(2)));
        }
    }

    [Fact]
    public async Task Recompaction_NotJournaled_WhenDisabledOrSecureDelete()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero, recompactThreshold: null))
        {
            ids = Fill(writer, 2);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
            Assert.True(await writer.TryDeleteAsync(ids[1]));
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RecompactedSegments);
        }
        Assert.False(File.Exists(CompactionJournal));
        Assert.True(Contains(Decompress(CompressedFile(1)), Text(1, 1)));

        // Secure deletes zero right away.
        using (var writer = CreateWriter(TimeSpan.Zero, secureDelete: true, recompactThreshold: 0)) Assert.True(await writer.TryDeleteAsync(ids[2]));
        Assert.False(File.Exists(CompactionJournal));
        Assert.False(Contains(Decompress(CompressedFile(1)), Text(1, 2)));
    }

    [Fact]
    public async Task Recompaction_DropsEntriesOfRemovedSegments()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero, recompactThreshold: 1))
        {
            ids = Fill(writer, 3);
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).CompressedSegments);
            Assert.True(await writer.TryDeleteAsync(ids[1]));
            Assert.True(await writer.TryDeleteAsync(ids[11]));
            Assert.Equal(16, new FileInfo(CompactionJournal).Length);
        }
        using (var writer = new LogWriter(new LogStorageOptions
        {
            Directory = directory,
            Schema = Schema,
            Maintenance = { AutoRun = false, RecompactThreshold = 1 },
            Retention = new LogRetentionPolicy { MaxSegmentCount = 1 },
        }, CreateRegistry()))
        {
            var result = await writer.RunMaintenanceAsync();
            Assert.Equal(1, result.RemovedSegments);
            Assert.Equal(0, result.RecompactedSegments);
        }
        // Only the entry of segment 2 stays journaled.
        var journal = File.ReadAllBytes(CompactionJournal);
        Assert.Equal(8, journal.Length);
        Assert.Equal(ids[11].Value, BitConverter.ToUInt64(journal, 0));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void InvalidRecompactThreshold_Throws(double threshold)
    {
        var options = new LogStorageOptions { Directory = directory, Schema = Schema, Maintenance = { RecompactThreshold = threshold } };
        Assert.Throws<ArgumentException>(() => new LogWriter(options, CreateRegistry()));
    }

    [Fact]
    public async Task ZeroingJournal_IsReplayedOnCompressedSegment()
    {
        List<LogEntryId> ids;
        using (var writer = CreateWriter(TimeSpan.Zero, secureDelete: true))
        {
            ids = Fill(writer, 2);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);
        }
        // Crash after the deleted flag was persisted but before the record was zeroed.
        using (var stream = new FileStream(IndexFile(1), FileMode.Open, FileAccess.ReadWrite))
        {
            var header = LogIndexFileHeader.Read(stream);
            long offset = stream.Position + 5L * header.Schema.RecordSize;
            var record = new byte[header.Schema.RecordSize];
            stream.Position = offset;
            Assert.Equal(record.Length, stream.Read(record, 0, record.Length));
            LogIndexRecordCodec.WriteFlags(header.Schema, record, 0, LogIndexRecordCodec.ReadFlags(header.Schema, record, 0) | LogReservedFlags.Deleted);
            stream.Position = offset;
            stream.Write(record, 0, record.Length);
        }
        File.WriteAllBytes(JournalFile, BitConverter.GetBytes(ids[5].Value));
        Assert.True(Contains(Decompress(CompressedFile(1)), Text(1, 5)));

        using (CreateWriter(TimeSpan.Zero, secureDelete: true)) { }

        Assert.False(File.Exists(JournalFile));
        Assert.False(Contains(Decompress(CompressedFile(1)), Text(1, 5)));
        Assert.Equal(Texts(2).Where(t => t != Text(1, 5)), await QueryTexts());
    }

    [Fact]
    public async Task Open_DeletesLeftoverTempFile()
    {
        using (var writer = CreateWriter(null)) Fill(writer, 2);
        string tempFile = CompressedFile(1) + LogCompressedSegment.TempExtension;
        File.WriteAllBytes(tempFile, new byte[] { 1, 2, 3 });

        using (CreateWriter(null)) { }

        Assert.False(File.Exists(tempFile));
        Assert.Equal(Texts(2), await QueryTexts());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_WithBothFiles_KeepsTheValidOne(bool validCompressedFile)
    {
        using (var writer = CreateWriter(null)) Fill(writer, 2);
        string segmentFile = SegmentFile(1);
        var original = File.ReadAllBytes(segmentFile);
        string compressedFile = LogCompressedSegment.CompressSegment(IndexFile(1), targetBlockSize: BlockSize);
        File.WriteAllBytes(segmentFile, original);
        if (!validCompressedFile)
        {
            var bytes = File.ReadAllBytes(compressedFile);
            File.WriteAllBytes(compressedFile, bytes.Take(bytes.Length - 20).ToArray());
        }

        using (CreateWriter(null)) { }

        Assert.Equal(!validCompressedFile, File.Exists(segmentFile));
        Assert.Equal(validCompressedFile, File.Exists(compressedFile));
        Assert.Equal(Texts(2), await QueryTexts());
    }

    [Fact]
    public void Open_WithCompressedLastSegment_Throws()
    {
        using (var writer = CreateWriter(null)) Fill(writer, 2);
        LogCompressedSegment.CompressSegment(IndexFile(1));
        foreach (var file in Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*").Where(f => LogSegmentFiles.TryParseSequence(Path.GetFileName(f), out uint s) && s == 2)) File.Delete(file);

        Assert.Throws<InvalidDataException>(() => CreateWriter(null));
        Assert.True(File.Exists(CompressedFile(1)));
        Assert.False(File.Exists(SegmentFile(1)));
    }

    // The built-in codecs, independent of the default; explicit because other tests register test codecs at runtime.
    public static IEnumerable<object[]> BuiltInCodecs()
    {
        yield return new object[] { LogSegmentCompressions.GZip.FileExtension };
#if CORE_NET11_0
        yield return new object[] { LogSegmentCompressions.Zstd.FileExtension };
#endif
    }

    [Theory]
    [MemberData(nameof(BuiltInCodecs))]
    public async Task ExplicitCodec_CompressesSecureDeletesAndRecovers(string extension)
    {
        Assert.True(LogSegmentCompressions.TryGetByExtension(extension, out var codec));
        string CodecFile(uint sequence) => SegmentFile(sequence) + codec.FileExtension;
        List<LogEntryId> ids;
        byte[] original, original2;
        using (var writer = CreateWriter(TimeSpan.Zero, secureDelete: true, compression: codec))
        {
            ids = Fill(writer, 3);
            original = ReadShared(SegmentFile(1));
            original2 = ReadShared(SegmentFile(2));
            using var openReader = CreateReader();
            Assert.Equal(Texts(3), (await openReader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));

            Assert.Equal(2, (await writer.RunMaintenanceAsync()).CompressedSegments);
            Assert.True(File.Exists(CodecFile(1)));
            Assert.True(File.Exists(CodecFile(2)));
            // No file of another codec (or the plain segment) next to it.
            Assert.Equal(new[] { CodecFile(1) }, Directory.GetFiles(directory, Path.GetFileName(SegmentFile(1)) + "*"));
            Assert.True(File.Exists(SegmentFile(3)));
            Assert.Equal(Texts(3), (await openReader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));
            Assert.Equal(Texts(3), await QueryTexts());

            Assert.True(await writer.TryDeleteAsync(ids[4]));
            var positions = ReadPositions(1);
            AssertZeroed(original, Decompress(CodecFile(1)), positions[4], positions[5]);
        }
        var expected = Texts(3).Where(t => t != Text(1, 4)).ToList();
        Assert.Equal(expected, await QueryTexts());

        // Crash leftovers are recovered independent of the codec: temp file deleted, valid compressed file wins over the segment file.
        string tempFile = CodecFile(1) + LogCompressedSegment.TempExtension;
        File.WriteAllBytes(tempFile, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(SegmentFile(2), original2);
        using (CreateWriter(null)) { }
        Assert.False(File.Exists(tempFile));
        Assert.False(File.Exists(SegmentFile(2)));
        Assert.True(File.Exists(CodecFile(2)));
        Assert.Equal(expected, await QueryTexts());
    }

    [Fact]
    public void DefaultCodec_DependsOnTarget()
    {
#if CORE_NET11_0
        Assert.Same(LogSegmentCompressions.Zstd, LogSegmentCompressions.Default);
#else
        Assert.Same(LogSegmentCompressions.GZip, LogSegmentCompressions.Default);
#endif
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogRetentionTests : IDisposable
{
    public class Item
    {
        public DateTime Time { get; set; }
        public string Text { get; set; }
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogRetentionTests", Guid.NewGuid().ToString("N"));
    private static readonly LogIndexSchema Schema = new LogIndexSchema(typeIdSize: 1);

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Item>(name: "item").Timestamp(i => i.Time == default ? DateTime.UtcNow : i.Time));
        return registry;
    }

    private LogWriter CreateWriter(Action<LogRetentionPolicy> retention = null, TimeSpan? compressAfter = null, bool autoRun = false)
    {
        var options = new LogStorageOptions { Directory = directory, Schema = Schema, Maintenance = { CompressAfter = compressAfter, AutoRun = autoRun } };
        retention?.Invoke(options.Retention);
        return new LogWriter(options, CreateRegistry());
    }

    private LogReader CreateReader() => new LogReader(directory, CreateRegistry());

    // Segments 1..segmentCount-1 are closed, the last one is active.
    private static List<LogEntryId> Fill(LogWriter writer, int segmentCount, Func<int, DateTime> time = null, int entriesPerSegment = 5)
    {
        var ids = new List<LogEntryId>();
        for (int s = 1; s <= segmentCount; s++)
        {
            for (int i = 0; i < entriesPerSegment; i++) ids.Add(writer.Append(new Item { Time = time?.Invoke(s) ?? default, Text = Text(s, i) }));
            if (s < segmentCount) writer.RolloverAsync().Wait();
        }
        writer.FlushAsync().Wait();
        return ids;
    }

    private static string Text(int segment, int index) => $"s{segment}-{index}";

    private static IEnumerable<string> Texts(int fromSegment, int toSegment, int entriesPerSegment = 5) =>
        Enumerable.Range(fromSegment, toSegment - fromSegment + 1).SelectMany(s => Enumerable.Range(0, entriesPerSegment).Select(i => Text(s, i)));

    private async Task<List<string>> QueryTexts()
    {
        using var reader = CreateReader();
        return (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text).ToList();
    }

    // Sequences of all segment files in the folder (any extension).
    private uint[] FileSequences() => Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*")
        .Select(f => uint.Parse(Path.GetFileName(f).Split('.')[1])).Distinct().OrderBy(s => s).ToArray();

    private string[] SegmentFilesOf(uint sequence) => Directory.GetFiles(directory, LogSegmentFiles.Prefix + "." + sequence.ToString("D10") + ".*");

    private long SegmentSize(uint sequence) => SegmentFilesOf(sequence).Sum(f => new FileInfo(f).Length);

    private string SummaryFile => Path.Combine(directory, LogSegmentSummaryFile.FileName);

    private List<uint> SummarySequences(out byte[] header)
    {
        var data = File.ReadAllBytes(SummaryFile);
        header = data.Take(LogSegmentSummaryFile.HeaderSize).ToArray();
        var sequences = new List<uint>();
        int pos = LogSegmentSummaryFile.HeaderSize, length;
        while ((length = LogSegmentSummaryFile.GetValidEntryLength(data, pos, data.Length - pos)) > 0)
        {
            sequences.Add(BitConverter.ToUInt32(data, pos + 4));
            pos += length;
        }
        return sequences;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < timeout) await Task.Delay(10);
        Assert.True(condition(), "Condition not reached in time.");
    }

    [Fact]
    public async Task NoLimits_KeepsAllSegments()
    {
        using (var writer = CreateWriter())
        {
            Fill(writer, 3);
            var result = await writer.RunMaintenanceAsync();
            Assert.Equal(0, result.RemovedSegments);
            Assert.Equal(0, result.CompressedSegments);
        }
        Assert.Equal(new uint[] { 1, 2, 3 }, FileSequences());
        Assert.Equal(Texts(1, 3), await QueryTexts());
    }

    [Fact]
    public async Task MaxSegmentCount_RemovesOldestClosedSegments()
    {
        using (var writer = CreateWriter(r => r.MaxSegmentCount = 2))
        {
            var ids = Fill(writer, 5);
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
            Assert.Equal(new uint[] { 3, 4, 5 }, FileSequences());
            Assert.Equal(Texts(3, 5), await QueryTexts());
            // Entries of removed segments are gone for deletes as well.
            Assert.False(await writer.TryDeleteAsync(ids[0]));
            Assert.True(await writer.TryDeleteAsync(ids[10]));
        }
        Assert.Equal(Texts(3, 5).Skip(1), await QueryTexts());
    }

    [Fact]
    public async Task MaxSegmentCountZero_KeepsOnlyTheActiveSegment()
    {
        using (var writer = CreateWriter(r => r.MaxSegmentCount = 0))
        {
            Fill(writer, 3);
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
            Assert.Equal(new uint[] { 3 }, FileSequences());
            writer.Append(new Item { Text = "more" });
            await writer.RolloverAsync();
            writer.Append(new Item { Text = "next" });
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        Assert.Equal(new uint[] { 4 }, FileSequences());
        Assert.Equal(new[] { "next" }, await QueryTexts());

        // Sequences continue after reopening; ids of removed segments are never reused.
        using (var writer = CreateWriter()) Assert.Equal(new LogEntryId(4, 1), writer.Append(new Item { Text = "reopened" }));
        Assert.Equal(new[] { "next", "reopened" }, await QueryTexts());
    }

    [Fact]
    public async Task MaxTotalSize_RemovesOldestSegmentsUntilTheLimitIsMet()
    {
        using (var writer = CreateWriter()) Fill(writer, 4);
        long total = FileSequences().Sum(SegmentSize);
        long limit = total - SegmentSize(1) / 2;

        using (var writer = CreateWriter(r => r.MaxTotalSize = limit)) Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 2, 3, 4 }, FileSequences());
        Assert.True(FileSequences().Sum(SegmentSize) <= limit);

        // The active segment is never removed, even if it alone exceeds the limit.
        using (var writer = CreateWriter(r => r.MaxTotalSize = 0)) Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 4 }, FileSequences());
        Assert.Equal(Texts(4, 4), await QueryTexts());
    }

    [Fact]
    public async Task MaxAge_RemovesSegmentsWhoseNewestEntryIsExpired()
    {
        var now = DateTime.UtcNow;
        var times = new[] { now.AddDays(-10), now.AddDays(-6), now.AddDays(-2), now };
        using (var writer = CreateWriter(r => r.MaxAge = TimeSpan.FromDays(30)))
        {
            Fill(writer, 4, s => times[s - 1]);
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        using (var writer = CreateWriter(r => r.MaxAge = TimeSpan.FromDays(5))) Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 3, 4 }, FileSequences());
        Assert.Equal(Texts(3, 4), await QueryTexts());

        // Zero expires every closed segment; the active one stays.
        using (var writer = CreateWriter(r => r.MaxAge = TimeSpan.Zero)) Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 4 }, FileSequences());
    }

    [Fact]
    public async Task Limits_Combine_TheStrictestApplies()
    {
        var now = DateTime.UtcNow;
        using var writer = CreateWriter(r =>
        {
            r.MaxSegmentCount = 3;
            r.MaxAge = TimeSpan.FromDays(5);
        });
        // Closed: 1 (-10d), 2 (-8d), 3 (-6d), 4 (now): the count removes 1, the age 3.
        Fill(writer, 5, s => s <= 3 ? now.AddDays(-12 + 2 * s) : now);
        Assert.Equal(3, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 4, 5 }, FileSequences());
    }

    [Fact]
    public async Task CompressedSegments_AreRemovedWithAllFiles()
    {
        using (var writer = CreateWriter(r => r.MaxSegmentCount = 1, compressAfter: TimeSpan.Zero))
        {
            Fill(writer, 4);
            var result = await writer.RunMaintenanceAsync();
            // Retention runs first, so expiring segments are not compressed.
            Assert.Equal(2, result.RemovedSegments);
            Assert.Equal(1, result.CompressedSegments);
        }
        Assert.Equal(new uint[] { 3, 4 }, FileSequences());
        Assert.Contains(SegmentFilesOf(3), f => f.EndsWith(LogSegmentCompressions.Default.FileExtension));

        using (var writer = CreateWriter(r => r.MaxSegmentCount = 0)) Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 4 }, FileSequences());
        Assert.Empty(Directory.GetFiles(directory, "*" + LogSegmentCompressions.Default.FileExtension + "*"));
        Assert.Equal(Texts(4, 4), await QueryTexts());
    }

    #if !CORE_NETSTANDARD2_0
    [Fact]
    public async Task OpenStream_KeepsReadingAnOpenSegment_SkipsRemovedOnes()
    {
        using var writer = CreateWriter(r => r.MaxSegmentCount = 0);
        Fill(writer, 3);
        using var reader = CreateReader();
        var stream = reader.QueryStreamAsync<Item>(new LogQuery()).GetAsyncEnumerator();
        try
        {
            // The stream holds segment 1 open; segment 2 is not opened yet.
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(Text(1, 0), stream.Current.Payload.Text);
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
            Assert.Equal(new uint[] { 3 }, FileSequences());

            var rest = new List<string>();
            while (await stream.MoveNextAsync()) rest.Add(stream.Current.Payload.Text);
            Assert.Equal(Texts(1, 1).Skip(1).Concat(Texts(3, 3)), rest);
        }
        finally
        {
            await stream.DisposeAsync();
        }
        Assert.Equal(Texts(3, 3), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));
    }
#endif

    [Fact]
    public async Task OpenReader_WithCachedSegments_SeesTheRemoval()
    {
        using var writer = CreateWriter(r => r.MaxSegmentCount = 0);
        Fill(writer, 3);
        using var reader = CreateReader();
        // Caches handles of all segments.
        Assert.Equal(Texts(1, 3), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));
        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 3 }, FileSequences());

        // Same-process readers see the removal at once, also for direct reads served by cached handles.
        Assert.False((await reader.TryReadAsync<Item>(new LogEntryId(2, 0))).found);
        Assert.Equal(Texts(3, 3), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));
        Assert.False((await reader.TryReadAsync<Item>(new LogEntryId(1, 0))).found);
        Assert.True((await reader.TryReadAsync<Item>(new LogEntryId(3, 0))).found);
    }

    [Fact]
    public async Task InterruptedRemoval_LeftoversAreDeletedOnOpen()
    {
        using (var writer = CreateWriter()) Fill(writer, 4);
        // A crash after deleting the index file of segment 1 leaves its other files. A missing index file of a later segment
        // is no retention leftover: those files are kept.
        File.Delete(Assert.Single(SegmentFilesOf(1), f => f.EndsWith(LogSegmentFiles.IndexExtension)));
        File.Delete(Assert.Single(SegmentFilesOf(3), f => f.EndsWith(LogSegmentFiles.IndexExtension)));
        Assert.NotEmpty(SegmentFilesOf(1));

        using (var writer = CreateWriter()) { }
        Assert.Equal(new uint[] { 2, 3, 4 }, FileSequences());
        Assert.Equal(Texts(2, 2).Concat(Texts(4, 4)), await QueryTexts());
    }

    [Fact]
    public async Task SegmentSummaries_AreCompactedWhenMostlyStale()
    {
        using var writer = CreateWriter(r => r.MaxSegmentCount = 3);
        Fill(writer, 5);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, SummarySequences(out var header));
        using var reader = CreateReader();
        Assert.Equal(Texts(1, 5), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));

        // One stale of four entries: kept.
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, SummarySequences(out var unchanged));
        Assert.Equal(header, unchanged);

        // More stale than live entries: rewritten with a new file id; open readers reload it.
        writer.Dispose();
        using (var compacting = CreateWriter(r => r.MaxSegmentCount = 1)) Assert.Equal(2, (await compacting.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 4 }, SummarySequences(out var rewritten));
        Assert.NotEqual(header, rewritten);
        Assert.Empty(Directory.GetFiles(directory, "*" + LogCompressedSegment.TempExtension));
        Assert.Equal(Texts(4, 5), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));
        Assert.Equal(Texts(4, 5), await QueryTexts());
    }

    [Fact]
    public async Task AutoRun_RemovesSegmentsAfterRollover()
    {
        using var writer = CreateWriter(r => r.MaxSegmentCount = 1, autoRun: true);
        Fill(writer, 4);
        await WaitUntil(() => FileSequences().SequenceEqual(new uint[] { 3, 4 }));
        await writer.RolloverAsync();
        writer.Append(new Item { Text = "s5" });
        await WaitUntil(() => FileSequences().SequenceEqual(new uint[] { 4, 5 }));
        Assert.Equal(Texts(4, 4).Concat(new[] { "s5" }), await QueryTexts());
    }

    [Fact]
    public void InvalidRetention_Throws()
    {
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.MaxAge = TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.MaxSegmentCount = -1));
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.MaxTotalSize = -1));
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.MinFreeDiskSpace = -1));
        Assert.Throws<ArgumentException>(() => CreateWriter(r => { r.MinFreeDiskSpace = 1; r.FreeDiskSpaceCheckInterval = TimeSpan.Zero; }));
    }

    private const long MinFree = 1_000_000_000;

    private static bool IsFolder(string path, string folder) =>
        string.Equals(Path.GetFullPath(path).TrimEnd('\\', '/'), Path.GetFullPath(folder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task MinFreeDiskSpace_RemovesOldestSegmentsCoveringTheShortfall()
    {
        using (var writer = CreateWriter()) Fill(writer, 5);
        var queried = new List<string>();
        long free = MinFree - SegmentSize(1) - 1;
        using (var writer = CreateWriter(r => { r.MinFreeDiskSpace = MinFree; r.FreeDiskSpaceProvider = d => { queried.Add(d); return free; }; }))
        {
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
            Assert.True(IsFolder(Assert.Single(queried), directory));
            Assert.Equal(new uint[] { 3, 4, 5 }, FileSequences());

            // Enough free space or unknown free space: nothing is removed.
            free = MinFree;
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
            free = MinFree + 1;
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        using (var writer = CreateWriter(r => { r.MinFreeDiskSpace = MinFree; r.FreeDiskSpaceProvider = _ => null; }))
        {
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        Assert.Equal(Texts(3, 5), await QueryTexts());

        // Never the active segment, however large the shortfall.
        using (var writer = CreateWriter(r => { r.MinFreeDiskSpace = MinFree; r.FreeDiskSpaceProvider = _ => 0; }))
        {
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        Assert.Equal(new uint[] { 5 }, FileSequences());
        Assert.Equal(Texts(5, 5), await QueryTexts());
    }

    [Fact]
    public async Task MinFreeDiskSpace_CountsSegmentsRemovedByOtherLimits()
    {
        using (var writer = CreateWriter()) Fill(writer, 4);
        long shortfall = SegmentSize(1);
        using (var writer = CreateWriter(r => { r.MaxSegmentCount = 2; r.MinFreeDiskSpace = MinFree; r.FreeDiskSpaceProvider = _ => MinFree - shortfall; }))
        {
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        Assert.Equal(new uint[] { 2, 3, 4 }, FileSequences());
    }

    [Fact]
    public async Task MinFreeDiskSpace_ArchivesOnlyWhileTheArchiveVolumeKeepsTheMinimum()
    {
        string archive = Path.Combine(directory, "archive");
        using (var writer = CreateWriter()) Fill(writer, 4);
        long logFree = 0;
        long archiveFree = 0;
        Action<LogRetentionPolicy> retention = r =>
        {
            r.ArchiveDirectory = archive;
            r.MinFreeDiskSpace = MinFree;
            r.FreeDiskSpaceProvider = d => IsFolder(d, archive) ? archiveFree : logFree;
        };

        // Archive on the same volume: as short of space as the log folder, so moving would free nothing.
        using (var writer = CreateWriter(retention)) Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, FileSequences());

        // Room for one segment on the archive volume.
        archiveFree = MinFree + SegmentSize(1) + SegmentSize(2) / 2;
        using (var writer = CreateWriter(retention)) Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 2, 3, 4 }, FileSequences());
        Assert.NotEmpty(Directory.GetFiles(archive, LogSegmentFiles.GetIndexSearchPattern(1)));
        Assert.Equal(Texts(2, 4), await QueryTexts());
    }

    [Fact]
    public async Task AutoRun_ChecksFreeDiskSpaceWithoutRollover()
    {
        long free = MinFree;
        using var writer = CreateWriter(r =>
        {
            r.MinFreeDiskSpace = MinFree;
            r.FreeDiskSpaceCheckInterval = TimeSpan.FromMilliseconds(20);
            r.FreeDiskSpaceProvider = _ => Interlocked.Read(ref free);
        }, autoRun: true);
        Fill(writer, 3);
        await Task.Delay(100);
        Assert.Equal(new uint[] { 1, 2, 3 }, FileSequences());
        // Another application took the space; no rollover happens.
        Interlocked.Exchange(ref free, 0);
        await WaitUntil(() => FileSequences().SequenceEqual(new uint[] { 3 }));
        Assert.Equal(Texts(3, 3), await QueryTexts());
    }

    [Fact]
    public async Task NullRetention_KeepsAllSegments()
    {
        var options = new LogStorageOptions { Directory = directory, Schema = Schema, Retention = null };
        using var writer = new LogWriter(options, CreateRegistry());
        Fill(writer, 3);
        Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(new uint[] { 1, 2, 3 }, FileSequences());
    }
}

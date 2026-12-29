using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogArchivingTests : LogStorageTestBase
{
    public class Item
    {
        public string Text { get; set; }
        public string User { get; set; }
    }

    private const int UserField = 0;
    private readonly string archive;
    private readonly string snapshot;
    private static readonly LogIndexSchema Schema = new LogIndexSchema(fields: new[] { new LogFieldDefinition("user", LogFieldKind.Handle, 2) }, typeIdSize: 1);

    public LogArchivingTests()
    {
        archive = Path.Combine(root, "archive");
        snapshot = Path.Combine(root, "snapshot");
    }

    private static LogPayloadTypeRegistry CreateRegistry(string folder)
    {
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(folder));
        registry.Register(new LogPayloadType<Item>(name: "item").Field("user", i => i.User));
        return registry;
    }

    private LogWriter CreateWriter(Action<LogRetentionPolicy> retention = null, string folder = null, int zoneMapBlockSize = 0)
    {
        var options = new LogStorageOptions
        {
            Directory = folder ?? directory,
            Schema = Schema,
            ZoneMapBlockSize = zoneMapBlockSize,
            Maintenance = { CompressAfter = TimeSpan.Zero, AutoRun = false },
            Flush = new LogFlushPolicy { FlushToDisk = false },
        };
        retention?.Invoke(options.Retention);
        return new LogWriter(options, CreateRegistry(folder ?? directory));
    }

    private Action<LogRetentionPolicy> Archive(int maxSegmentCount) => r =>
    {
        r.MaxSegmentCount = maxSegmentCount;
        r.ArchiveDirectory = archive;
    };

    private static LogReader CreateReader(string folder) => new LogReader(folder, CreateRegistry(folder));

    // Segments 1..segmentCount-1 are closed, the last one is active. Entries of segment s belong to user "u{s}".
    private static List<LogEntryId> Fill(LogWriter writer, int segmentCount, int firstSegment = 1)
    {
        var ids = new List<LogEntryId>();
        for (int s = firstSegment; s < firstSegment + segmentCount; s++)
        {
            for (int i = 0; i < 5; i++) ids.Add(writer.Append(new Item { Text = Text(s, i), User = "u" + s }));
            if (s < firstSegment + segmentCount - 1) writer.RolloverAsync().Wait();
        }
        writer.FlushAsync().Wait();
        return ids;
    }

    private static string Text(int segment, int index) => $"s{segment}-{index}";

    private static IEnumerable<string> Texts(int fromSegment, int toSegment) =>
        Enumerable.Range(fromSegment, toSegment - fromSegment + 1).SelectMany(s => Enumerable.Range(0, 5).Select(i => Text(s, i)));

    private static async Task<List<string>> QueryTexts(string folder, LogQuery query = null)
    {
        using var reader = CreateReader(folder);
        return (await reader.QueryAsync<Item>(query ?? new LogQuery())).Select(e => e.Payload.Text).ToList();
    }

    private static Task<List<string>> QueryUser(string folder, string user) =>
        QueryTexts(folder, new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(UserField, user) } });

    private static string[] ClosedFileNames(string folder, uint active) => Enumerable.Range(1, (int)active - 1)
        .SelectMany(s => SegmentFilesOf(folder, (uint)s)).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Retention_MovesSegmentsToTheArchive()
    {
        using (var writer = CreateWriter(Archive(1)))
        {
            Fill(writer, 4);
            var result = await writer.RunMaintenanceAsync();
            Assert.Equal(2, result.RemovedSegments);
            Assert.Equal(new uint[] { 3, 4 }, FileSequences(directory));
            Assert.Equal(new uint[] { 1, 2 }, FileSequences(archive));
            foreach (var file in new[] { LogSchemaFile.FileName, LogPayloadTypeMap.FileName, LogHandleTableFile.FileName })
            {
                Assert.True(File.Exists(Path.Combine(archive, file)), file);
            }
            // The compression of segment 3 doesn't touch the archive; archived segments keep their state.
            Assert.Equal(1, result.CompressedSegments);
            Assert.Empty(Directory.GetFiles(archive, "*" + LogCompressedSegment.TempExtension));

            Assert.Equal(Texts(1, 2), await QueryTexts(archive));
            Assert.Equal(Texts(3, 4), await QueryTexts(directory));
            Assert.Equal(Texts(2, 2), await QueryUser(archive, "u2"));

            // An archive of the same log is extended in later passes.
            writer.Append(new Item { Text = "more", User = "u9" });
            await writer.RolloverAsync();
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
            Assert.Equal(new uint[] { 1, 2, 3 }, FileSequences(archive));
        }
        Assert.Equal(Texts(1, 3), await QueryTexts(archive));
        Assert.Equal(new[] { "more" }, await QueryUser(directory, "u9"));
        Assert.Empty(await QueryUser(archive, "u9"));

        // Archive and live log together give the full history.
        using var archived = CreateReader(archive);
        using var live = CreateReader(directory);
        var all = await new MultiLogReader(new ILogReader[] { archived, live }).QueryAsync<Item>(new LogQuery());
        Assert.Equal(Texts(1, 4).Concat(new[] { "more" }), all.Select(e => e.Payload.Text));
    }

    [Fact]
    public async Task OpenReaderOfTheArchive_SeesNewlyArchivedSegments()
    {
        using var writer = CreateWriter(Archive(2));
        Fill(writer, 3);
        Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.False(Directory.Exists(archive));

        await writer.RolloverAsync();
        Fill(writer, 1, 4);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        using var reader = CreateReader(archive);
        Assert.Equal(Texts(1, 1), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));

        await writer.RolloverAsync();
        Fill(writer, 1, 5);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        // Same-process readers are notified of the change.
        Assert.Equal(Texts(1, 2), (await reader.QueryAsync<Item>(new LogQuery())).Select(e => e.Payload.Text));
        Assert.Equal(new LogEntryId(2, 5), reader.GetEndId());
    }

    [Fact]
    public async Task ArchiveOfAnotherLog_IsRejected()
    {
        // Another log claims the folder while the writer is open: noticed before the first segment is moved.
        using (var writer = CreateWriter(Archive(1)))
        {
            Fill(writer, 4);
            using (var other = CreateWriter(folder: archive)) Fill(other, 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.RunMaintenanceAsync());
        }
        Assert.Contains("another log", Assert.Throws<ArgumentException>(() => CreateWriter(Archive(1))).Message);
        using (var writer = CreateWriter())
        {
            Assert.Contains("another log", Assert.Throws<ArgumentException>(() => writer.ChangeRetention(Archive(1))).Message);
            Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, FileSequences(directory));
        Assert.Equal(new uint[] { 1 }, FileSequences(archive));
        Assert.Equal(Texts(1, 1), await QueryTexts(archive));
    }

    [Fact]
    public async Task UnreadableArchive_DoesNotPreventOpening()
    {
        Directory.CreateDirectory(archive);
        File.WriteAllBytes(Path.Combine(archive, LogSchemaFile.FileName), new byte[] { 1, 2, 3 });
        using var writer = CreateWriter(Archive(1));
        Fill(writer, 3);
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.RunMaintenanceAsync());
        Assert.Equal(new uint[] { 1, 2, 3 }, FileSequences(directory));
    }

    [Fact]
    public async Task ChangeRetention_ArchivesToTheNewFolder()
    {
        using var writer = CreateWriter();
        Fill(writer, 3);
        Assert.Equal(0, (await writer.RunMaintenanceAsync()).RemovedSegments);
        writer.ChangeRetention(Archive(1));
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(Texts(1, 1), await QueryTexts(archive));
        Assert.Equal(Texts(2, 3), await QueryTexts(directory));
    }

    [Fact]
    public void InvalidArchiveDirectory_Throws()
    {
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.ArchiveDirectory = directory));
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.ArchiveDirectory = directory + Path.DirectorySeparatorChar));
        Assert.Throws<ArgumentException>(() => CreateWriter(r => r.ArchiveDirectory = " "));
    }

    [Fact]
    public async Task InterruptedArchiving_IsCompletedOnOpen()
    {
        using (var writer = CreateWriter(Archive(2)))
        {
            Fill(writer, 4);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        // A crash after moving the index file of segment 2 leaves its other files in the log folder.
        string index = IndexFile(directory, 2);
        File.Move(index, Path.Combine(archive, Path.GetFileName(index)));
        Assert.NotEmpty(SegmentFilesOf(directory, 2));

        using (var writer = CreateWriter(Archive(2))) { }
        Assert.Equal(new uint[] { 3, 4 }, FileSequences(directory));
        Assert.Equal(new uint[] { 1, 2 }, FileSequences(archive));
        Assert.Equal(Texts(1, 2), await QueryTexts(archive));
        Assert.Equal(Texts(3, 4), await QueryTexts(directory));
    }

    [Fact]
    public async Task Leftovers_AreKeptWhileTheArchiveIsMissing()
    {
        using (var writer = CreateWriter()) Fill(writer, 3);
        File.Delete(IndexFile(directory, 1));

        // The archive folder may be unavailable (e.g. an unmounted volume) and hold the index file.
        using (var writer = CreateWriter(r => r.ArchiveDirectory = archive)) { }
        Assert.NotEmpty(SegmentFilesOf(directory, 1));

        // An available archive without the index file: an interrupted delete from before the archive was configured.
        Directory.CreateDirectory(archive);
        using (var writer = CreateWriter(r => r.ArchiveDirectory = archive)) { }
        Assert.Empty(SegmentFilesOf(directory, 1));
        Assert.Empty(Directory.GetFiles(archive));
        Assert.Equal(Texts(2, 3), await QueryTexts(directory));
    }

    [Fact]
    public async Task ArchivedSegments_CanBeMovedBack()
    {
        using (var writer = CreateWriter(Archive(0)))
        {
            Fill(writer, 3);
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        foreach (var file in Directory.GetFiles(archive, LogSegmentFiles.Prefix + ".*")) File.Move(file, Path.Combine(directory, Path.GetFileName(file)));

        Assert.Equal(Texts(1, 3), await QueryTexts(directory));
        Assert.Equal(Texts(1, 1), await QueryUser(directory, "u1"));
        using (var writer = CreateWriter()) Assert.Equal(new LogEntryId(3, 5), writer.Append(new Item { Text = "again", User = "u1" }));
        Assert.Equal(Texts(1, 1).Concat(new[] { "again" }), await QueryUser(directory, "u1"));
    }

    [Fact]
    public async Task Snapshot_CopiesTheCurrentState()
    {
        List<LogEntryId> ids;
        LogEntryId end;
        using (var writer = CreateWriter(zoneMapBlockSize: LogZoneMap.MinBlockSize))
        {
            ids = Fill(writer, 4);
            Assert.Equal(3, (await writer.RunMaintenanceAsync()).CompressedSegments);
            Assert.True(await writer.TryDeleteAsync(ids[1]));
            Assert.True(await writer.TryDeleteAsync(ids[16]));
            // Queued asynchronous appends are included.
            var queued = writer.AppendAsync(new Item { Text = "queued", User = "u4" });

            end = await writer.CreateSnapshotAsync(snapshot);
            Assert.Equal(new LogEntryId(4, 6), end);
            Assert.Equal(new LogEntryId(4, 5), await queued);
            writer.Append(new Item { Text = "later", User = "u4" });
        }
        var expected = Texts(1, 4).Concat(new[] { "queued" }).Where(t => t != Text(1, 1) && t != Text(4, 1)).ToList();
        Assert.Equal(expected, await QueryTexts(snapshot));
        Assert.Equal(expected.Concat(new[] { "later" }), await QueryTexts(directory));
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, FileSequences(snapshot));
        Assert.Equal(ClosedFileNames(directory, 4), ClosedFileNames(snapshot, 4));
        Assert.True(File.Exists(Path.Combine(snapshot, LogSegmentSummaryFile.FileName)));
        Assert.False(File.Exists(Path.Combine(snapshot, LogWriter.WriterLockFileName)));
        Assert.Equal(new[] { Text(4, 0), Text(4, 2), Text(4, 3), Text(4, 4), "queued" }, await QueryUser(snapshot, "u4"));
        using (var reader = CreateReader(snapshot)) Assert.Equal(end, reader.GetEndId());

        // The copy is an independent log that a writer continues.
        using (var writer = CreateWriter(folder: snapshot, zoneMapBlockSize: LogZoneMap.MinBlockSize))
        {
            Assert.Equal(end, writer.Append(new Item { Text = "continued", User = "u5" }));
        }
        Assert.Equal(expected.Concat(new[] { "continued" }), await QueryTexts(snapshot));
        Assert.Equal(new[] { "continued" }, await QueryUser(snapshot, "u5"));
        Assert.Empty(await QueryUser(directory, "u5"));
    }

    [Fact]
    public async Task Snapshot_WhileAppending_HasNoGaps()
    {
        using var writer = CreateWriter(zoneMapBlockSize: LogZoneMap.MinBlockSize);
        Fill(writer, 2);
        using var stop = new CancellationTokenSource();
        var appending = Task.Run(async () =>
        {
            int i = 0;
            while (!stop.IsCancellationRequested)
            {
                await writer.AppendAsync(new Item { Text = "c" + i, User = "u" + (i % 7) });
                if (++i % 50 == 0) await writer.RolloverAsync();
            }
            return i;
        });
        await Task.Delay(50);
        var end = await writer.CreateSnapshotAsync(snapshot);
        writer.Append(new Item { Text = "after", User = "u3" });
        stop.Cancel();
        Assert.True(await appending > 0);

        var copied = await QueryTexts(snapshot);
        Assert.Equal(await QueryTexts(directory, new LogQuery { ToId = end }), copied);
        Assert.DoesNotContain("after", copied);
        using var reader = CreateReader(snapshot);
        Assert.Equal(end, reader.GetEndId());
        Assert.Equal(await QueryTexts(directory, new LogQuery { ToId = end, FieldFilters = new[] { LogFieldFilter.SourceEquals(UserField, "u3") } }), await QueryUser(snapshot, "u3"));
    }

    [Fact]
    public async Task Snapshot_OfAnEmptyActiveSegment()
    {
        using (var writer = CreateWriter(zoneMapBlockSize: LogZoneMap.MinBlockSize))
        {
            Fill(writer, 2);
            await writer.RolloverAsync();
            Assert.Equal(new LogEntryId(3, 0), await writer.CreateSnapshotAsync(snapshot));
        }
        Assert.Equal(Texts(1, 2), await QueryTexts(snapshot));
        using (var writer = CreateWriter(folder: snapshot, zoneMapBlockSize: LogZoneMap.MinBlockSize)) Assert.Equal(new LogEntryId(3, 0), writer.Append(new Item { Text = "next", User = "u3" }));
        Assert.Equal(Texts(1, 2).Concat(new[] { "next" }), await QueryTexts(snapshot));
    }

    [Fact]
    public async Task Snapshot_InvalidTarget_Throws()
    {
        var writer = CreateWriter();
        Fill(writer, 2);
        await Assert.ThrowsAsync<ArgumentException>(() => writer.CreateSnapshotAsync(directory));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.CreateSnapshotAsync(" "));

        Directory.CreateDirectory(snapshot);
        File.WriteAllText(Path.Combine(snapshot, "other.txt"), "keep");
        await Assert.ThrowsAsync<IOException>(() => writer.CreateSnapshotAsync(snapshot));
        Assert.Equal(new[] { "other.txt" }, Directory.GetFiles(snapshot).Select(Path.GetFileName));

        string target = Path.Combine(root, "cancelled");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.CreateSnapshotAsync(target, new CancellationToken(true)));
        Assert.False(Directory.Exists(target));

        writer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => writer.CreateSnapshotAsync(target));
    }
}

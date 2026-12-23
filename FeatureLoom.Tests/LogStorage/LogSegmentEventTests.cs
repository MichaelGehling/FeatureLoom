using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogSegmentEventTests : IDisposable
{
    public class Item
    {
        public string Text { get; set; }
    }

    private readonly string root = Path.Combine(Path.GetTempPath(), "FeatureLoomLogSegmentEventTests", Guid.NewGuid().ToString("N"));
    private string LogFolder => Path.Combine(root, "log");
    private string ArchiveFolder => Path.Combine(root, "archive");
    private static readonly LogIndexSchema Schema = new LogIndexSchema(typeIdSize: 1);

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static LogPayloadTypeRegistry CreateRegistry(string folder)
    {
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(folder));
        registry.Register(new LogPayloadType<Item>(name: "item"));
        return registry;
    }

    private LogWriter CreateWriter(Action<LogStorageOptions> configure = null)
    {
        var options = new LogStorageOptions
        {
            Directory = LogFolder,
            Schema = Schema,
            Maintenance = { CompressAfter = TimeSpan.Zero, AutoRun = false },
            Flush = new LogFlushPolicy { FlushToDisk = false },
        };
        configure?.Invoke(options);
        return new LogWriter(options, CreateRegistry(LogFolder));
    }

    private static List<LogSegmentEvent> Collect(LogWriter writer)
    {
        var events = new List<LogSegmentEvent>();
        writer.SegmentEvents.ProcessMessage<LogSegmentEvent>(e => { lock (events) events.Add(e); });
        return events;
    }

    // Segments 1..segmentCount-1 are closed, the last one is active.
    private static List<LogEntryId> Fill(LogWriter writer, int segmentCount)
    {
        var ids = new List<LogEntryId>();
        for (int s = 1; s <= segmentCount; s++)
        {
            for (int i = 0; i < 5; i++) ids.Add(writer.Append(new Item { Text = $"s{s}-{i}-" + new string('x', 200) }));
            if (s < segmentCount) writer.RolloverAsync().Wait();
        }
        writer.FlushAsync().Wait();
        return ids;
    }

    private static string Name(string file) => Path.GetFileName(file);

    [Fact]
    public async Task Compression_IndexCompression_AndRecompaction_SendEvents()
    {
        using var writer = CreateWriter(o => { o.Maintenance.CompressIndex = true; o.Maintenance.RecompactThreshold = 0; });
        var events = Collect(writer);
        var ids = Fill(writer, 2);

        await writer.RunMaintenanceAsync();

        Assert.Equal(new[] { LogSegmentEventKind.Compressed, LogSegmentEventKind.IndexCompressed }, events.Select(e => e.Kind));
        foreach (var e in events)
        {
            Assert.Equal(1u, e.SegmentSequence);
            Assert.Equal(LogFolder, e.Directory);
            Assert.Equal(LogFolder, e.LogDirectory);
            Assert.All(e.Files, f => Assert.True(File.Exists(f), f));
            Assert.Contains(e.Files, f => Name(f).EndsWith(LogSegmentFiles.IndexExtension));
            Assert.Contains(e.Files, f => Name(f).EndsWith(LogSegmentFiles.SegmentExtension + LogSegmentCompressions.Default.FileExtension));
            Assert.DoesNotContain(e.Files, f => Name(f).EndsWith(LogSegmentFiles.SegmentExtension));
        }

        events.Clear();
        Assert.True(await writer.TryDeleteAsync(ids[1]));
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RecompactedSegments);
        var recompacted = Assert.Single(events);
        Assert.Equal(LogSegmentEventKind.Recompacted, recompacted.Kind);
        Assert.Equal(1u, recompacted.SegmentSequence);
    }

    [Fact]
    public async Task Archiving_SendsArchivedEvent_WithTheArchivedFiles()
    {
        using var writer = CreateWriter(o => { o.Retention.MaxSegmentCount = 1; o.Retention.ArchiveDirectory = ArchiveFolder; });
        var events = Collect(writer);
        Fill(writer, 3);

        var result = await writer.RunMaintenanceAsync();

        Assert.Equal(1, result.RemovedSegments);
        var archived = Assert.Single(events, e => e.Kind == LogSegmentEventKind.Archived);
        Assert.Equal(1u, archived.SegmentSequence);
        Assert.Equal(ArchiveFolder, archived.Directory);
        Assert.Equal(LogFolder, archived.LogDirectory);
        var expected = Directory.GetFiles(ArchiveFolder, LogSegmentFiles.Prefix + ".*").OrderBy(f => f, StringComparer.Ordinal);
        Assert.Equal(expected, archived.Files);
        Assert.Contains(archived.Files, f => Name(f).EndsWith(LogSegmentFiles.IndexExtension));
        // Compression of segment 2 happens after retention in the same pass.
        Assert.Equal(LogSegmentEventKind.Compressed, events.Last().Kind);
        Assert.Equal(2u, events.Last().SegmentSequence);
    }

    [Fact]
    public async Task ArchivedEvent_HandlerCanMoveFilesAway_AndCallTheWriter()
    {
        string remote = Path.Combine(root, "remote");
        Directory.CreateDirectory(remote);
        using var writer = CreateWriter(o => { o.Retention.MaxSegmentCount = 1; o.Retention.ArchiveDirectory = ArchiveFolder; });
        var ids = Fill(writer, 3);
        bool deleted = false;
        // Like an upload script: moves the segment files out of the archive; metadata files stay.
        writer.SegmentEvents.ProcessMessage<LogSegmentEvent>(e =>
        {
            if (e.Kind != LogSegmentEventKind.Archived) return;
            foreach (var file in e.Files) File.Move(file, Path.Combine(remote, Path.GetFileName(file)));
            // Sent outside the writer's locks: a delete in a closed segment (which takes the maintenance lock) doesn't deadlock.
            var delete = Task.Run(() => writer.TryDeleteAsync(ids[5]));
            Assert.True(delete.Wait(TimeSpan.FromSeconds(20)), "Delete from the handler deadlocked.");
            deleted = delete.Result;
        });

        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);

        Assert.True(deleted);
        Assert.Empty(Directory.GetFiles(ArchiveFolder, LogSegmentFiles.Prefix + ".*"));
        Assert.True(File.Exists(Path.Combine(ArchiveFolder, "schema.def")));
        Assert.Contains(Directory.GetFiles(remote), f => Name(f).EndsWith(LogSegmentFiles.IndexExtension));

        // The next archived segment still goes to the archive.
        writer.Append(new Item { Text = "more" });
        await writer.RolloverAsync();
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.Equal(2, Directory.GetFiles(remote, LogSegmentFiles.IndexSearchPattern).Length);
    }

    [Fact]
    public async Task Deletion_SendsDeletedEvent_WithTheDeletedFiles()
    {
        using var writer = CreateWriter(o => { o.Maintenance.CompressAfter = null; o.Retention.MaxSegmentCount = 0; });
        var events = Collect(writer);
        Fill(writer, 2);
        var segmentFiles = Directory.GetFiles(LogFolder, LogSegmentFiles.Prefix + ".0000000001.*").OrderBy(f => f, StringComparer.Ordinal).ToList();

        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);

        var deleted = Assert.Single(events);
        Assert.Equal(LogSegmentEventKind.Deleted, deleted.Kind);
        Assert.Equal(1u, deleted.SegmentSequence);
        Assert.Equal(LogFolder, deleted.Directory);
        Assert.Equal(segmentFiles, deleted.Files.OrderBy(f => f, StringComparer.Ordinal));
        Assert.All(deleted.Files, f => Assert.False(File.Exists(f), f));
    }

    [Fact]
    public async Task ThrowingHandler_DoesNotFailMaintenance()
    {
        using var writer = CreateWriter(o => o.Retention.MaxSegmentCount = 1);
        int calls = 0;
        writer.SegmentEvents.ProcessMessage<LogSegmentEvent>(e =>
        {
            calls++;
            throw new InvalidOperationException("handler failed");
        });
        Fill(writer, 4);

        var result = await writer.RunMaintenanceAsync();

        Assert.Equal(2, result.RemovedSegments);
        Assert.Equal(1, result.CompressedSegments);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task AutomaticMaintenance_SendsEvents()
    {
        using var writer = CreateWriter(o => o.Maintenance.AutoRun = true);
        var events = Collect(writer);
        Fill(writer, 2);

        var timeout = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < timeout)
        {
            lock (events) if (events.Count > 0) break;
            await Task.Delay(10);
        }
        lock (events)
        {
            var compressed = Assert.Single(events);
            Assert.Equal(LogSegmentEventKind.Compressed, compressed.Kind);
            Assert.Equal(1u, compressed.SegmentSequence);
        }
    }
}

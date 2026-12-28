using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>
/// A new segment: its index file is published with a complete header, an interrupted creation is cleaned up on open, and readers that opened
/// the segment while it was empty see the base time set by the first entry.
/// </summary>
public class LogSegmentCreationTests : LogStorageTestBase
{
    private static readonly DateTime T0 = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);

    public class Msg
    {
        public DateTime Time { get; set; }
        public int Level { get; set; }
    }

    private static LogIndexSchema CreateSchema(LogHeaderMode headerMode = LogHeaderMode.Full) =>
        new LogIndexSchema(fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 4) }, typeIdSize: 1, headerMode: headerMode);

    private LogPayloadTypeRegistry CreateRegistry(LogHeaderMode headerMode = LogHeaderMode.Full)
    {
        var registry = new LogPayloadTypeRegistry(CreateSchema(headerMode), LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level));
        return registry;
    }

    private LogWriter CreateWriter(LogHeaderMode headerMode = LogHeaderMode.Full)
    {
        var registry = CreateRegistry(headerMode);
        return new LogWriter(new LogStorageOptions { Directory = directory, Schema = registry.Schema }, registry);
    }

    private LogReader CreateReader() => new LogReader(directory, CreateRegistry());

    private static int[] Levels(LogReader reader) => reader.QueryAsync<Msg>(new LogQuery()).Result.Select(e => e.Payload.Level).ToArray();

    private static void Truncate(string file, long length)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Write);
        stream.SetLength(length);
    }

    // Entries older (imported) and newer than the creation time of the segment, which is the initial base time.
    [Theory]
    [InlineData(-10000)]
    [InlineData(1)]
    public async Task Reader_OpenedOnEmptySegment_SeesFinalBaseTime(int offsetHours)
    {
        var time = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddHours(offsetHours);
        using var writer = CreateWriter();
        using var reader = CreateReader();
        for (int segment = 0; segment < 2; segment++)
        {
            // Opens and caches the empty segment.
            Assert.Equal(new LogEntryId(writer.ActiveSegmentSequence, 0), reader.GetEndId());
            Assert.Equal(segment, await reader.CountAsync(new LogQuery()));

            var entryTime = time.AddMinutes(segment);
            var id = writer.Append(new Msg { Time = entryTime, Level = segment });

            var (found, entry) = await reader.TryReadAsync<Msg>(id);
            Assert.True(found);
            Assert.Equal(entryTime, entry.Info.Timestamp);
            Assert.Equal(entryTime, (await reader.QueryInfoAsync(new LogQuery())).Last().Timestamp);
            // The segment must neither be skipped by its creation time nor searched with it.
            var range = new LogQuery { From = entryTime, To = entryTime.AddSeconds(1) };
            Assert.Equal(id, Assert.Single(await reader.QueryInfoAsync(range)).Id);
            Assert.Equal(id.EntryIndex + 1, reader.GetEndId().EntryIndex);
            await writer.RolloverAsync();
        }
    }

    [Fact]
    public async Task Reader_OpenedOnEmptySegment_PointReadFindsFirstEntry()
    {
        using var writer = CreateWriter();
        using var reader = CreateReader();
        var id = new LogEntryId(writer.ActiveSegmentSequence, 0);
        Assert.False((await reader.TryReadAsync<Msg>(id)).found);
        Assert.Equal(id, reader.GetEndId());

        Assert.Equal(id, writer.Append(new Msg { Time = T0, Level = 7 }));
        var (found, entry) = await reader.TryReadAsync<Msg>(id);
        Assert.True(found);
        Assert.Equal(7, entry.Payload.Level);
        Assert.Equal(T0, entry.Info.Timestamp);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(40)]
    public async Task Writer_OpensAfterInterruptedCreationOfFirstSegment(int indexLength)
    {
        CreateWriter().Dispose();
        Truncate(IndexFile(1), indexLength);

        using (var writer = CreateWriter()) Assert.Equal(new LogEntryId(1, 0), writer.Append(new Msg { Time = T0, Level = 1 }));
        using var reader = CreateReader();
        Assert.Equal(new[] { 1 }, Levels(reader));
        Assert.Equal(T0, (await reader.QueryInfoAsync(new LogQuery())).Single().Timestamp);
    }

    // -1: no index file at all, the state after a crash right before it is published.
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(40)]
    public async Task Writer_OpensAfterInterruptedRollover(int indexLength)
    {
        using (var writer = CreateWriter())
        {
            writer.Append(new Msg { Time = T0, Level = 1 });
            await writer.RolloverAsync();
        }
        string indexFile = IndexFile(2);
        string segmentFile = SegmentFile(2);
        if (indexLength >= 0) Truncate(indexFile, indexLength);
        else File.Move(indexFile, indexFile + ".tmp");

        using (var writer = CreateWriter())
        {
            Assert.Equal(1u, writer.ActiveSegmentSequence);
            Assert.Equal(new uint[] { 1 }, FileSequences());
            Assert.Equal(new LogEntryId(1, 1), writer.Append(new Msg { Time = T0.AddSeconds(1), Level = 2 }));
            // May get the same file name as the removed segment (resolution of one second).
            await writer.RolloverAsync();
            Assert.Equal(new LogEntryId(2, 0), writer.Append(new Msg { Time = T0.AddSeconds(2), Level = 3 }));
        }
        using var reader = CreateReader();
        Assert.Equal(new[] { 1, 2, 3 }, Levels(reader));
    }

    // Without full record headers, the index can't be rebuilt from the segment file (see LogIndexRebuildTests).
    [Fact]
    public void Writer_KeepsDataOfSegmentWithIncompleteIndexHeader()
    {
        using (var writer = CreateWriter(LogHeaderMode.Minimal)) writer.Append(new Msg { Time = T0, Level = 1 });
        var data = File.ReadAllBytes(SegmentFile(1));
        Truncate(IndexFile(1), 20);

        Assert.Throws<InvalidDataException>(() => CreateWriter(LogHeaderMode.Minimal));
        Assert.Equal(data, File.ReadAllBytes(SegmentFile(1)));
        Assert.Equal(20, new FileInfo(IndexFile(1)).Length);
    }

    [Fact]
    public void Writer_KeepsDataOfSegmentWithoutIndex()
    {
        using (var writer = CreateWriter()) writer.Append(new Msg { Time = T0, Level = 1 });
        string lost = Path.Combine(directory, LogSegmentFiles.GetBaseName(2, T0) + LogSegmentFiles.SegmentExtension);
        File.WriteAllBytes(lost, new byte[] { 1, 2, 3 });

        CreateWriter().Dispose();
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(lost));
    }

    // A second folder watcher stands in for a reader of another process: every index file it sees must have a complete header.
    [Fact]
    public async Task IndexFiles_AreNeverVisibleWithIncompleteHeader()
    {
        using var writer = CreateWriter();
        bool stop = false;
        var watcher = Task.Run(() =>
        {
            int seen = 0;
            while (!System.Threading.Volatile.Read(ref stop))
            {
                var last = Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern).OrderBy(f => f, StringComparer.Ordinal).Last();
                using var stream = new FileStream(last, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < 40) throw new InvalidDataException($"Index file with {stream.Length} bytes.");
                seen++;
            }
            return seen;
        });
        for (int i = 0; i < 100; i++)
        {
            writer.Append(new Msg { Time = T0, Level = i });
            await writer.RolloverAsync();
        }
        System.Threading.Volatile.Write(ref stop, true);
        Assert.True(await watcher > 0);
    }
}

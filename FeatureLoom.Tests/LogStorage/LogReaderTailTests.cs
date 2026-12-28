using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Id range queries, end id and waiting for new entries (live tailing).
public partial class LogReaderTests
{
    private static LogEntryId Next(LogEntryId id) => new LogEntryId(id.SegmentSequence, id.EntryIndex + 1);

    private static async Task<bool> CompletesWithin(Task<bool> task, TimeSpan timeout)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(timeout)));
        return await task;
    }

    [Fact]
    public async Task Query_IdRange_RestrictsEntriesAcrossSegments()
    {
        var schema = CreateSchema();
        WriteSample(schema); // segment 1: alice, bob, Other; segment 2: alice
        using var reader = CreateReader(schema);
        var ids = (await reader.QueryInfoAsync(new LogQuery())).Select(i => i.Id).ToArray();
        Assert.Equal(4, ids.Length);
        Assert.NotEqual(ids[0].SegmentSequence, ids[3].SegmentSequence);

        async Task<int[]> Levels(LogQuery query) => (await reader.QueryAsync<Msg>(query)).Select(e => e.Payload.Level).ToArray();

        Assert.Equal(new[] { 5, 2 }, await Levels(new LogQuery { FromId = ids[1] }));
        Assert.Equal(new[] { 1, 5 }, await Levels(new LogQuery { ToId = ids[3] }));
        Assert.Equal(new[] { 5 }, await Levels(new LogQuery { FromId = ids[1], ToId = ids[2] }));
        // Bounds need not exist: behind the last entry of a segment, and the start of the next segment.
        Assert.Equal(new[] { 2 }, await Levels(new LogQuery { FromId = new LogEntryId(ids[0].SegmentSequence, 99) }));
        Assert.Equal(new[] { 1, 5 }, await Levels(new LogQuery { ToId = new LogEntryId(ids[3].SegmentSequence, 0) }));
        Assert.Equal(new[] { 2 }, await Levels(new LogQuery { FromId = ids[1], Reverse = true, Limit = 1 }));
        Assert.Equal(new[] { 5, 1 }, await Levels(new LogQuery { ToId = ids[2], Reverse = true }));
        Assert.Empty(await Levels(new LogQuery { FromId = ids[2], ToId = ids[2] }));
        Assert.Empty(await Levels(new LogQuery { FromId = ids[3], ToId = ids[1] }));
        Assert.Empty(await Levels(new LogQuery { FromId = reader.GetEndId() }));

        Assert.Equal(new[] { ids[1], ids[2] }, (await reader.QueryInfoAsync(new LogQuery { FromId = ids[1], ToId = ids[3] })).Select(i => i.Id));
        Assert.Equal(2, await reader.CountAsync(new LogQuery { FromId = ids[2] }));
        // Combined with a time bound.
        Assert.Equal(new[] { 5 }, await Levels(new LogQuery { From = T0.AddSeconds(1), ToId = ids[3] }));
    }

    [Fact]
    public async Task GetEndId_FollowsWritesAndRollover()
    {
        var schema = CreateSchema();
        using var reader = CreateReader(schema);
        Assert.Equal(default(LogEntryId), reader.GetEndId());

        using var writer = CreateWriter(schema);
        var first = writer.Append(new Msg { Time = T0, Level = 1 });
        Assert.Equal(Next(first), reader.GetEndId());
        var second = writer.Append(new Msg { Time = T0, Level = 2 });
        Assert.Equal(Next(second), reader.GetEndId());

        await writer.RolloverAsync();
        var end = reader.GetEndId();
        Assert.Equal(new LogEntryId(writer.ActiveSegmentSequence, 0), end);
        Assert.True(end > second);
        Assert.Empty(await reader.QueryAsync<Msg>(new LogQuery { FromId = Next(second), ToId = end }));
    }

    [Fact]
    public async Task WaitForEntriesAsync_CompletesImmediatelyOrTimesOut()
    {
        var schema = CreateSchema();
        using (var writer = CreateWriter(schema)) writer.Append(new Msg { Time = T0, Level = 1 });
        using var reader = CreateReader(schema);
        var end = reader.GetEndId();

        Assert.True(await reader.WaitForEntriesAsync(default, TimeSpan.Zero));
        Assert.False(await reader.WaitForEntriesAsync(end, TimeSpan.Zero));
        var watch = Stopwatch.StartNew();
        Assert.False(await reader.WaitForEntriesAsync(end, TimeSpan.FromMilliseconds(150)));
        Assert.True(watch.ElapsedMilliseconds >= 100, $"Returned after {watch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task WaitForEntriesAsync_WakesUpOnWriteOfSameProcess()
    {
        var schema = CreateSchema();
        using var writer = CreateWriter(schema);
        writer.Append(new Msg { Time = T0, Level = 1 });
        using var reader = CreateReader(schema);
        // Without polling, only the in-process write signal can complete the wait.
        reader.ExternalWritePollInterval = Timeout.InfiniteTimeSpan;
        var end = reader.GetEndId();

        for (int round = 0; round < 3; round++)
        {
            var wait = reader.WaitForEntriesAsync(end, TimeSpan.FromSeconds(30));
            await Task.Delay(20);
            Assert.False(wait.IsCompleted);
            // Queued appends are written by the background flush loop.
            var id = await writer.AppendAsync(new Msg { Time = T0, Level = 2 });
            Assert.True(await CompletesWithin(wait, TimeSpan.FromSeconds(10)));
            end = Next(id);
        }
    }

    [Fact]
    public async Task WaitForEntriesAsync_PollsForWritesOfOtherProcesses()
    {
        var schema = CreateSchema();
        // The writer uses another folder, so the reader gets no in-process signal; copying the files looks like an external writer.
        string source = directory + "-source";
        try
        {
            using (var writer = new LogWriter(new LogStorageOptions { Directory = source, Schema = schema }, CreateRegistry(schema, source)))
            {
                writer.Append(new Msg { Time = T0, Level = 1 });
            }
            Directory.CreateDirectory(directory);
            using var reader = CreateReader(schema);
            reader.SegmentListRefreshInterval = TimeSpan.Zero;
            reader.ExternalWritePollInterval = TimeSpan.FromMilliseconds(20);

            var wait = reader.WaitForEntriesAsync(default, TimeSpan.FromSeconds(30));
            await Task.Delay(50);
            Assert.False(wait.IsCompleted);
            // The index file makes the segment visible, so it comes last and complete: readers reject a partial header.
            string indexFile = IndexFile(source, 1);
            foreach (var file in Directory.GetFiles(source).Where(f => f != indexFile)) File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            string target = Path.Combine(directory, Path.GetFileName(indexFile));
            File.Copy(indexFile, target + ".tmp");
            File.Move(target + ".tmp", target);
            Assert.True(await CompletesWithin(wait, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, true);
        }
    }

    [Fact]
    public async Task WaitForEntriesAsync_CancellationAndArgumentValidation()
    {
        var schema = CreateSchema();
        using var reader = CreateReader(schema);
        using var cts = new CancellationTokenSource();
        var wait = reader.WaitForEntriesAsync(default, Timeout.InfiniteTimeSpan, cts.Token);
        await Task.Delay(20);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.WaitForEntriesAsync(default, TimeSpan.FromMilliseconds(-5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ExternalWritePollInterval = TimeSpan.Zero);
        reader.ExternalWritePollInterval = Timeout.InfiniteTimeSpan;
        Assert.Equal(Timeout.InfiniteTimeSpan, reader.ExternalWritePollInterval);
    }
}

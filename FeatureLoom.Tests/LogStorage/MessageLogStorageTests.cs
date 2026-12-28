using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using FeatureLoom.Storages;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// MessageLog / MessageLogReader backed by a LogStorage log.
public class MessageLogStorageTests : LogStorageTestBase
{
    public class Event
    {
        public int Number { get; set; }
    }

    public class Note
    {
        public string Text { get; set; }
    }

    private readonly LogIndexSchema schema = new LogIndexSchema(typeIdSize: 1);

    private LogPayloadTypeRegistry CreateRegistry(bool allowImplicitTypes = true)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory), allowImplicitTypes);
        // Same registration order everywhere, so all registries assign the same type ids.
        if (!registry.TryGet<Event>(out _)) registry.Register(new LogPayloadType<Event>(name: "event"));
        if (!registry.TryGet<Note>(out _)) registry.Register(new LogPayloadType<Note>(name: "note"));
        return registry;
    }

    private LogWriter CreateWriter() => new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry());

    private LogReader CreateReader() => new LogReader(directory, CreateRegistry());

    private static int[] Numbers(CollectingSink<Event> sink) => sink.Snapshot().Select(e => e.Number).ToArray();

    [Fact]
    public async Task MessageLog_PersistsAllAddedMessages()
    {
        using (var writer = CreateWriter())
        {
            var log = new MessageLog<Event>(2, writer);
            Assert.Same(writer, log.Storage);
            log.Add(new Event { Number = 1 });
            log.Post(new Event { Number = 2 });
            log.Post(new Note { Text = "ignored" });
            await log.PostAsync(new Event { Number = 3 });
            log.AddRange(Enumerable.Range(4, 3).Select(i => new Event { Number = i }));
            // The in-memory buffer keeps only the latest messages; the storage keeps all.
            Assert.Equal(2, log.CurrentSize);
            Assert.Equal(6, log.GetLatest().Number);
            log.Reset();
            Assert.Equal(0, log.CurrentSize);
            // Dispose writes all queued messages.
        }

        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(1, 6), (await reader.QueryAsync<Event>(new LogQuery())).Select(e => e.Payload.Number));
        Assert.Empty(await reader.QueryAsync<Note>(new LogQuery()));
    }

    [Fact]
    public void MessageLog_WithoutStorage_HasNoStorage()
    {
        Assert.Null(new MessageLog<Event>(1).Storage);
    }

    [Fact]
    public void MessageLog_RejectsInvalidStorageArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new MessageLog<Event>(1, null));
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory), allowImplicitTypes: false));
        Assert.Throws<InvalidOperationException>(() => new MessageLog<Event>(1, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageLog<Event>(0, writer));
    }

    [Fact]
    public async Task MessageLog_ReportsStorageErrors()
    {
        var writer = CreateWriter();
        var error = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new MessageLog<Event>(4, writer, e => error.TrySetResult(e));
        writer.Dispose();

        log.Add(new Event { Number = 1 });
        Assert.Same(error.Task, await Task.WhenAny(error.Task, Task.Delay(10000)));
        Assert.IsType<ObjectDisposedException>(await error.Task);
        // The in-memory buffer still received the message.
        Assert.Equal(1, log.GetLatest().Number);
    }

    [Theory]
    [InlineData(ForwardingMethod.Synchronous)]
    [InlineData(ForwardingMethod.SynchronousByRef)]
    [InlineData(ForwardingMethod.Asynchronous)]
    public async Task Reader_ReplaysPersistedEntriesAndFollowsNewOnes(ForwardingMethod forwardingMethod)
    {
        using var writer = CreateWriter();
        var log = new MessageLog<Event>(16, writer);
        writer.Append(new Event { Number = 1 });
        writer.Append(new Note { Text = "skipped" });
        writer.Append(new Event { Number = 2 });
        await writer.RolloverAsync();
        writer.Append(new Event { Number = 3 });

        using var storage = CreateReader();
        // A small batch size forces several catch-up queries, including a batch filled up by skipped entries.
        var reader = new MessageLogReader<Event>(storage, forwardingMethod: forwardingMethod, batchSize: 2);
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);

        await WaitUntil(() => Numbers(sink).Length == 3);
        // Live: messages added to the storage-backed message log are forwarded after the writer flushed them.
        log.Add(new Event { Number = 4 });
        log.Post(new Note { Text = "other type" });
        log.Add(new Event { Number = 5 });
        await WaitUntil(() => Numbers(sink).Length == 5);

        cts.Cancel();
        await run;
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, Numbers(sink));
        Assert.Equal(storage.GetEndId(), reader.Position);
    }

    [Fact]
    public async Task Reader_ResumesFromPersistedPositionWithoutGapsOrDuplicates()
    {
        using var writer = CreateWriter();
        for (int i = 1; i <= 3; i++) writer.Append(new Event { Number = i });
        using var storage = CreateReader();

        var first = new MessageLogReader<Event>(storage);
        var firstSink = new CollectingSink<Event>();
        first.ConnectTo(firstSink);
        using (var cts = new CancellationTokenSource())
        {
            var run = first.Run(cts.Token);
            await WaitUntil(() => Numbers(firstSink).Length == 3);
            cts.Cancel();
            await run;
        }
        var position = first.Position;

        // Written while no reader runs ("restart").
        writer.Append(new Note { Text = "x" });
        writer.Append(new Event { Number = 4 });
        await writer.RolloverAsync();
        writer.Append(new Event { Number = 5 });

        var second = new MessageLogReader<Event>(storage, position);
        Assert.Equal(position, second.Position);
        var secondSink = new CollectingSink<Event>();
        second.ConnectTo(secondSink);
        using (var cts = new CancellationTokenSource())
        {
            var run = second.Run(cts.Token);
            await WaitUntil(() => Numbers(secondSink).Length == 2);
            writer.Append(new Event { Number = 6 });
            await WaitUntil(() => Numbers(secondSink).Length == 3);
            cts.Cancel();
            await run;
        }
        Assert.Equal(new[] { 1, 2, 3 }, Numbers(firstSink));
        Assert.Equal(new[] { 4, 5, 6 }, Numbers(secondSink));
    }

    [Fact]
    public async Task Reader_StartingAtEndId_ForwardsOnlyNewEntries()
    {
        using var writer = CreateWriter();
        writer.Append(new Event { Number = 1 });
        using var storage = CreateReader();
        var reader = new MessageLogReader<Event>(storage, storage.GetEndId());
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);

        await Task.Delay(50);
        Assert.Empty(Numbers(sink));
        await writer.AppendAsync(new Event { Number = 2 });
        await WaitUntil(() => Numbers(sink).Length == 1);
        cts.Cancel();
        await run;
        Assert.Equal(new[] { 2 }, Numbers(sink));
        Assert.Throws<ArgumentNullException>(() => new MessageLogReader<Event>((LogReader)null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageLogReader<Event>(storage, batchSize: 0));
    }

    [Fact]
    public async Task Reader_PositionInARemovedSegment_ContinuesWithTheOldestRemainingEntry()
    {
        using var writer = new LogWriter(new LogStorageOptions
        {
            Directory = directory,
            Schema = schema,
            Retention = { MaxSegmentCount = 1 },
            Maintenance = { AutoRun = false },
        }, CreateRegistry());
        for (int i = 1; i <= 6; i++)
        {
            writer.Append(new Event { Number = i });
            if (i % 2 == 0) await writer.RolloverAsync();
        }
        using var storage = CreateReader();
        // Position after event 1, which lies in segment 1; segments 1 and 2 are removed before the reader runs.
        var position = new LogEntryId(1, 0);
        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);

        var reader = new MessageLogReader<Event>(storage, position);
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);
        await WaitUntil(() => Numbers(sink).Length == 2);
        writer.Append(new Event { Number = 7 });
        await WaitUntil(() => Numbers(sink).Length == 3);
        cts.Cancel();
        await run;
        Assert.Equal(new[] { 5, 6, 7 }, Numbers(sink));
    }

    [Fact]
    public async Task Reader_UnreadableEntryInAFullBatch_DoesNotSkipTheFollowingEntries()
    {
        using (var writer = CreateWriter())
        {
            foreach (int number in new[] { 1, 777, 3, 4, 5 }) writer.Append(new Event { Number = number });
        }
        CorruptText(SegmentFile(1), "777");

        using var storage = CreateReader();
        var reader = new MessageLogReader<Event>(storage, batchSize: 2);
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);
        await WaitUntil(() => reader.Position == storage.GetEndId());
        cts.Cancel();
        await run;
        Assert.Equal(new[] { 1, 3, 4, 5 }, Numbers(sink));
    }

    [Fact]
    public async Task Reader_FaultsOnStorageErrors()
    {
        var storage = CreateReader();
        storage.Dispose();
        var reader = new MessageLogReader<Event>(storage);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.Run(CancellationToken.None));
    }

    private static StorageLogPositionStore CreatePositionStore(MemoryStorage storage) => new StorageLogPositionStore(storage, storage, "consumer");

    private static async Task<LogEntryId?> LoadPosition(ILogPositionStore store)
    {
        var (found, position) = await store.TryLoadAsync();
        return found ? position : (LogEntryId?)null;
    }

    [Fact]
    public async Task Reader_WithPositionStore_ResumesFromTheStoredPosition()
    {
        using var writer = CreateWriter();
        for (int i = 1; i <= 3; i++) writer.Append(new Event { Number = i });
        using var storage = CreateReader();
        var store = CreatePositionStore(new MemoryStorage("positions"));
        Assert.Null(await LoadPosition(store));

        var first = new MessageLogReader<Event>(storage, positionStore: store) { PositionSaveInterval = TimeSpan.FromHours(1) };
        var firstSink = new CollectingSink<Event>();
        first.ConnectTo(firstSink);
        using (var cts = new CancellationTokenSource())
        {
            var run = first.Run(cts.Token);
            await WaitUntil(() => Numbers(firstSink).Length == 3);
            cts.Cancel();
            await run;
        }
        // Saved when the loop ended, although the interval did not elapse.
        Assert.Equal(first.Position, await LoadPosition(store));

        writer.Append(new Event { Number = 4 });
        // The stored position takes precedence over the start position.
        var second = new MessageLogReader<Event>(storage, default, positionStore: store);
        var secondSink = new CollectingSink<Event>();
        second.ConnectTo(secondSink);
        using (var cts = new CancellationTokenSource())
        {
            var run = second.Run(cts.Token);
            await WaitUntil(() => Numbers(secondSink).Length == 1);
            cts.Cancel();
            await run;
        }
        Assert.Equal(new[] { 1, 2, 3 }, Numbers(firstSink));
        Assert.Equal(new[] { 4 }, Numbers(secondSink));
        Assert.Equal(storage.GetEndId(), await LoadPosition(store));
    }

    [Fact]
    public async Task Reader_WithoutStoredPosition_StartsAtTheStartPosition()
    {
        using var writer = CreateWriter();
        writer.Append(new Event { Number = 1 });
        using var storage = CreateReader();
        var store = CreatePositionStore(new MemoryStorage("positions"));
        var reader = new MessageLogReader<Event>(storage, storage.GetEndId(), positionStore: store);
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);
        writer.Append(new Event { Number = 2 });
        await WaitUntil(() => Numbers(sink).Length == 1);
        cts.Cancel();
        await run;
        Assert.Equal(new[] { 2 }, Numbers(sink));
    }

    [Fact]
    public async Task Reader_SavesThePositionPeriodically_AlsoWhileIdle()
    {
        using var writer = CreateWriter();
        for (int i = 1; i <= 3; i++) writer.Append(new Event { Number = i });
        using var storage = CreateReader();
        var store = CreatePositionStore(new MemoryStorage("positions"));
        var reader = new MessageLogReader<Event>(storage, positionStore: store) { PositionSaveInterval = TimeSpan.FromMilliseconds(100) };
        reader.ConnectTo(new CollectingSink<Event>());
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);

        // No new entries arrive, so only the idle wake-up can save the position.
        var end = storage.GetEndId();
        await WaitUntil(() => LoadPosition(store).Result == end);

        writer.Append(new Event { Number = 4 });
        end = storage.GetEndId();
        await WaitUntil(() => LoadPosition(store).Result == end);
        Assert.False(run.IsCompleted);
        cts.Cancel();
        await run;
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.PositionSaveInterval = TimeSpan.FromMilliseconds(-1));
    }

    private sealed class RecordingPositionStore : ILogPositionStore
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<LogEntryId> saved = new System.Collections.Concurrent.ConcurrentQueue<LogEntryId>();

        public LogEntryId[] Saved => saved.ToArray();

        public Task<(bool found, LogEntryId position)> TryLoadAsync() => Task.FromResult((false, default(LogEntryId)));

        public Task<bool> TrySaveAsync(LogEntryId position)
        {
            saved.Enqueue(position);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task Reader_SavesThePositionBetweenBatches_WhileCatchingUp()
    {
        using var writer = CreateWriter();
        for (int i = 1; i <= 3; i++) writer.Append(new Event { Number = i });
        using var storage = CreateReader();
        var store = new RecordingPositionStore();
        var reader = new MessageLogReader<Event>(storage, batchSize: 1, positionStore: store) { PositionSaveInterval = TimeSpan.Zero };
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);
        await WaitUntil(() => store.Saved.Contains(storage.GetEndId()));
        cts.Cancel();
        await run;

        // Saved after every batch of one entry, not only once the reader is idle.
        var end = storage.GetEndId();
        var expected = Enumerable.Range(1, 3).Select(i => new LogEntryId(end.SegmentSequence, (uint)i)).ToArray();
        Assert.Equal(expected, store.Saved.Distinct().ToArray());
    }

    private sealed class FailingPositionStore : ILogPositionStore
    {
        public int SaveAttempts;
        public Exception LoadError;

        public Task<(bool found, LogEntryId position)> TryLoadAsync() => LoadError != null ? Task.FromException<(bool, LogEntryId)>(LoadError) : Task.FromResult((false, default(LogEntryId)));

        public Task<bool> TrySaveAsync(LogEntryId position)
        {
            // Alternates between reporting failure and throwing.
            if (Interlocked.Increment(ref SaveAttempts) % 2 == 0) throw new IOException("save failed");
            return Task.FromResult(false);
        }
    }

    [Fact]
    public async Task Reader_KeepsRunningAndRetries_WhenSavingThePositionFails()
    {
        using var writer = CreateWriter();
        writer.Append(new Event { Number = 1 });
        using var storage = CreateReader();
        var store = new FailingPositionStore();
        var reader = new MessageLogReader<Event>(storage, positionStore: store) { PositionSaveInterval = TimeSpan.FromMilliseconds(20) };
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        using var cts = new CancellationTokenSource();
        var run = reader.Run(cts.Token);

        await WaitUntil(() => Volatile.Read(ref store.SaveAttempts) >= 3);
        writer.Append(new Event { Number = 2 });
        await WaitUntil(() => Numbers(sink).Length == 2);
        Assert.False(run.IsCompleted);
        cts.Cancel();
        await run;
        Assert.Equal(new[] { 1, 2 }, Numbers(sink));
    }

    [Fact]
    public async Task Reader_Faults_WhenTheStoredPositionCantBeLoaded()
    {
        using var writer = CreateWriter();
        writer.Append(new Event { Number = 1 });
        using var storage = CreateReader();

        var memory = new MemoryStorage("positions");
        Assert.True(await memory.TryWriteAsync("consumer", "not a position"));
        var store = CreatePositionStore(memory);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.TryLoadAsync());

        var reader = new MessageLogReader<Event>(storage, positionStore: store);
        var sink = new CollectingSink<Event>();
        reader.ConnectTo(sink);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.Run(CancellationToken.None));
        Assert.Empty(Numbers(sink));
        // The unreadable position is not overwritten.
        Assert.True(memory.Exists("consumer"));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.TryLoadAsync());

        var failing = new FailingPositionStore { LoadError = new IOException("load failed") };
        await Assert.ThrowsAsync<IOException>(() => new MessageLogReader<Event>(storage, positionStore: failing).Run(CancellationToken.None));
        Assert.Equal(0, failing.SaveAttempts);
    }
}

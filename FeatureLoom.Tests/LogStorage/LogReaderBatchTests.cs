using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// ReadBatchAsync of LogReader and MultiLogReader.
public class LogReaderBatchTests : LogStorageTestBase
{
    public class Msg
    {
        public int Id { get; set; }
        public DateTime Time { get; set; }
        public int Level { get; set; }
    }

    public class Other
    {
        public string Text { get; set; }
    }

    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly LogIndexSchema schema = new LogIndexSchema(fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) }, typeIdSize: 1);

    private static LogPayloadTypeRegistry CreateRegistry(string folder)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(folder));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level));
        return registry;
    }

    private LogWriter CreateWriter(string folder = null) => new LogWriter(new LogStorageOptions
    {
        Directory = folder ?? directory,
        Schema = schema,
        ZoneMapBlockSize = 16,
        Flush = new LogFlushPolicy { FlushToDisk = false },
        Retention = { MaxSegmentCount = 2 },
        Maintenance = { AutoRun = false }
    }, CreateRegistry(folder ?? directory));

    private LogReader CreateReader(string folder = null) => new LogReader(folder ?? directory, CreateRegistry(folder ?? directory));

    private static Msg CreateMsg(int id) => new Msg { Id = id, Time = T0.AddSeconds(id), Level = id % 7 };

    /// <summary> Appends messages [first, first + count), with a rollover after each <paramref name="segmentSize"/> messages. </summary>
    private static async Task Append(LogWriter writer, int first, int count, int segmentSize = int.MaxValue)
    {
        for (int i = first; i < first + count; i++)
        {
            writer.Append(CreateMsg(i));
            if ((i + 1) % segmentSize == 0) await writer.RolloverAsync();
        }
    }

    private static async Task<(List<int> ids, int batches, LogEntryId position)> ReadAll(LogReader reader, LogQuery query, LogEntryId? position = null)
    {
        var ids = new List<int>();
        for (int batches = 1; ; batches++)
        {
            var batch = await reader.ReadBatchAsync<Msg>(query, position);
            Assert.True(batch.Entries.Count <= (query?.Limit ?? 1000));
            ids.AddRange(batch.Entries.Select(e => e.Payload.Id));
            position = batch.Continuation;
            if (!batch.HasMore) return (ids, batches, batch.Continuation);
        }
    }

    private static int[] Ids(LogBatch<Msg> batch) => batch.Entries.Select(e => e.Payload.Id).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public async Task Batches_ReturnTheSameEntriesAsOneQuery(int batchSize)
    {
        using (var writer = CreateWriter()) await Append(writer, 0, 100, segmentSize: 30);
        using var reader = CreateReader();
        var filters = new[] { LogFieldFilter.ValueRange(0, 2, 3) };
        var queries = new[]
        {
            new LogQuery(),
            new LogQuery { FieldFilters = filters },
            new LogQuery { From = T0.AddSeconds(11), To = T0.AddSeconds(77), FieldFilters = filters },
            new LogQuery { FromId = new LogEntryId(1, 25), ToId = new LogEntryId(3, 5) },
        };
        foreach (var query in queries)
        {
            foreach (bool reverse in new[] { false, true })
            {
                query.Reverse = reverse;
                query.Limit = null;
                var expected = (await reader.QueryAsync<Msg>(query)).Select(e => e.Payload.Id).ToArray();
                Assert.NotEmpty(expected);
                query.Limit = batchSize;
                var fromId = query.FromId;
                var toId = query.ToId;
                var (ids, batches, position) = await ReadAll(reader, query);
                Assert.Equal(expected, ids);
                // Full batches as long as there are entries, and at most one empty batch.
                Assert.InRange(batches, (expected.Length + batchSize - 1) / batchSize, expected.Length / batchSize + 1);
                Assert.Equal(fromId, query.FromId);
                Assert.Equal(toId, query.ToId);

                // The end position is stable.
                var after = await reader.ReadBatchAsync<Msg>(query, position);
                Assert.Empty(after.Entries);
                Assert.False(after.HasMore);
                Assert.Equal(position, after.Continuation);
            }
        }
    }

    [Fact]
    public async Task Batch_DefaultsAndArguments()
    {
        using (var writer = CreateWriter()) await Append(writer, 0, 1001);
        using var reader = CreateReader();
        var batch = await reader.ReadBatchAsync<Msg>(null);
        Assert.Equal(1000, batch.Entries.Count);
        Assert.True(batch.HasMore);
        batch = await reader.ReadBatchAsync<Msg>(null, batch.Continuation);
        Assert.Equal(new[] { 1000 }, Ids(batch));
        Assert.False(batch.HasMore);

        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadBatchAsync<Msg>(new LogQuery { Limit = 0 }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadBatchAsync<Msg>(null, null, new CancellationToken(true)));
    }

    [Fact]
    public async Task Forward_ContinuationFollowsTheLog()
    {
        using var writer = CreateWriter();
        using var reader = CreateReader();
        var batch = await reader.ReadBatchAsync<Msg>(new LogQuery());
        Assert.Empty(batch.Entries);
        Assert.False(batch.HasMore);

        for (int i = 0; i < 3; i++)
        {
            await Append(writer, i * 10, 10, segmentSize: 15);
            Assert.True(await reader.WaitForEntriesAsync(batch.Continuation, TimeSpan.Zero));
            var (ids, _, position) = await ReadAll(reader, new LogQuery { Limit = 4 }, batch.Continuation);
            Assert.Equal(Enumerable.Range(i * 10, 10), ids);
            Assert.False(await reader.WaitForEntriesAsync(position, TimeSpan.Zero));
            batch = await reader.ReadBatchAsync<Msg>(new LogQuery { Limit = 4 }, position);
            Assert.Empty(batch.Entries);
        }
    }

    [Fact]
    public async Task Forward_WithoutMatches_ContinuesAtTheEndOfTheLog()
    {
        using var writer = CreateWriter();
        await Append(writer, 0, 10);
        using var reader = CreateReader();
        var query = new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 99) } };
        var batch = await reader.ReadBatchAsync<Msg>(query);
        Assert.Empty(batch.Entries);
        Assert.False(batch.HasMore);
        Assert.Equal(reader.GetEndId(), batch.Continuation);
        // Also for a type the log doesn't know (yet).
        var other = await reader.ReadBatchAsync<Other>(null);
        Assert.Equal(reader.GetEndId(), other.Continuation);
        writer.Append(new Other { Text = "x" });
        Assert.Equal("x", Assert.Single((await reader.ReadBatchAsync<Other>(null, other.Continuation)).Entries).Payload.Text);
    }

    [Fact]
    public async Task Reverse_DoesNotReturnEntriesAppendedLater()
    {
        using var writer = CreateWriter();
        using var reader = CreateReader();
        var query = new LogQuery { Reverse = true, Limit = 4 };
        var empty = await reader.ReadBatchAsync<Msg>(query);
        Assert.False(empty.HasMore);

        await Append(writer, 0, 10);
        Assert.Empty((await reader.ReadBatchAsync<Msg>(query, empty.Continuation)).Entries);
        var batch = await reader.ReadBatchAsync<Msg>(query);
        Assert.Equal(new[] { 9, 8, 7, 6 }, Ids(batch));
        await Append(writer, 10, 5);
        Assert.Equal(new[] { 5, 4, 3, 2, 1, 0 }, (await ReadAll(reader, query, batch.Continuation)).ids);
    }

    [Fact]
    public async Task Forward_SegmentsRemovedBetweenBatches_ContinuesWithTheOldestRemainingEntry()
    {
        using var writer = CreateWriter();
        await Append(writer, 0, 50, segmentSize: 10);
        using var reader = CreateReader();
        var query = new LogQuery { Limit = 5 };
        var batch = await reader.ReadBatchAsync<Msg>(query);
        Assert.True((await writer.RunMaintenanceAsync()).RemovedSegments > 0);
        int oldest = (await reader.QueryAsync<Msg>(new LogQuery { Limit = 1 }))[0].Payload.Id;
        Assert.True(oldest > 5);
        Assert.Equal(Enumerable.Range(oldest, 50 - oldest), (await ReadAll(reader, query, batch.Continuation)).ids);
    }

    [Fact]
    public async Task UnreadableAndDeletedEntries_DontCountTowardsTheLimit()
    {
        var ids = new List<LogEntryId>();
        using (var writer = CreateWriter())
        {
            foreach (int id in new[] { 1, 7777, 3, 4, 5, 8888 }) ids.Add(writer.Append(new Msg { Id = id, Time = T0 }));
            Assert.True(await writer.TryDeleteAsync(ids[3]));
        }
        CorruptText(SegmentFile(1), "7777");
        CorruptText(SegmentFile(1), "8888");

        using var reader = CreateReader();
        Assert.Equal(new[] { 1, 3 }, (await reader.QueryAsync<Msg>(new LogQuery { Limit = 2 })).Select(e => e.Payload.Id));
        Assert.Equal(5, Assert.Single(await reader.QueryAsync<Msg>(new LogQuery { Limit = 1, Reverse = true })).Payload.Id);

        var batch = await reader.ReadBatchAsync<Msg>(new LogQuery { Limit = 2 });
        Assert.Equal(new[] { 1, 3 }, Ids(batch));
        Assert.True(batch.HasMore);
        batch = await reader.ReadBatchAsync<Msg>(new LogQuery { Limit = 2 }, batch.Continuation);
        Assert.Equal(new[] { 5 }, Ids(batch));
        Assert.False(batch.HasMore);
        Assert.Equal(new[] { 5, 3, 1 }, (await ReadAll(reader, new LogQuery { Limit = 1, Reverse = true })).ids);
    }

    private static async Task<List<int>> ReadAll(MultiLogReader reader, LogQuery query, int batchSize)
    {
        query.Limit = batchSize;
        var ids = new List<int>();
        IReadOnlyList<LogEntryId> positions = null;
        while (true)
        {
            var batch = await reader.ReadBatchAsync<Msg>(query, positions);
            Assert.True(batch.Entries.Count == batchSize || !batch.HasMore);
            ids.AddRange(batch.Entries.Select(e => e.Payload.Id));
            positions = batch.Continuation;
            if (!batch.HasMore) return ids;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(64)]
    [InlineData(1000)]
    public async Task MultiLog_BatchesReturnTheSameEntriesAsOneQuery(int batchSize)
    {
        // Unevenly filled logs, incl. an empty one: log 0 has few entries, log 2 a dense block.
        var folders = Enumerable.Range(0, 4).Select(i => Path.Combine(root, "log" + i)).ToArray();
        var writers = folders.Select(f => CreateWriter(f)).ToArray();
        for (int i = 0; i < 300; i++)
        {
            int log = i % 50 == 0 ? 0 : i >= 100 && i < 200 ? 2 : 1 + i % 2;
            writers[log].Append(CreateMsg(i));
            if (i % 90 == 89) await writers[1].RolloverAsync();
        }
        foreach (var writer in writers) writer.Dispose();

        var readers = folders.Select(f => CreateReader(f)).ToArray();
        var multi = new MultiLogReader(readers);
        foreach (var filters in new[] { null, new[] { LogFieldFilter.ValueEquals(0, 3) } })
        {
            foreach (bool reverse in new[] { false, true })
            {
                var query = new LogQuery { Reverse = reverse, FieldFilters = filters };
                var expected = (await multi.QueryAsync<Msg>(query)).Select(e => e.Payload.Id).ToArray();
                Assert.NotEmpty(expected);
                Assert.Equal(expected, await ReadAll(multi, query, batchSize));
            }
        }
        foreach (var reader in readers) reader.Dispose();
    }

    [Fact]
    public async Task MultiLog_ContinuationFollowsAllLogs()
    {
        var folders = new[] { Path.Combine(root, "a"), Path.Combine(root, "b") };
        using var a = CreateWriter(folders[0]);
        using var b = CreateWriter(folders[1]);
        using var readerA = CreateReader(folders[0]);
        using var readerB = CreateReader(folders[1]);
        var multi = new MultiLogReader(new ILogReader[] { readerA, readerB });
        a.Append(CreateMsg(1));
        a.Append(CreateMsg(5));

        var batch = await multi.ReadBatchAsync<Msg>(null);
        Assert.Equal(new[] { 1, 5 }, batch.Entries.Select(e => e.Payload.Id));
        Assert.False(batch.HasMore);
        // Older than the entries already returned: it appears in the next batch.
        b.Append(CreateMsg(3));
        a.Append(CreateMsg(6));
        batch = await multi.ReadBatchAsync<Msg>(null, batch.Continuation);
        Assert.Equal(new[] { 3, 6 }, batch.Entries.Select(e => e.Payload.Id));
        Assert.Empty((await multi.ReadBatchAsync<Msg>(null, batch.Continuation)).Entries);

        await Assert.ThrowsAsync<ArgumentException>(() => multi.ReadBatchAsync<Msg>(null, new LogEntryId[1]));
        await Assert.ThrowsAsync<ArgumentException>(() => multi.ReadBatchAsync<Msg>(new LogQuery { Limit = 0 }));
        var none = await new MultiLogReader(new ILogReader[0]).ReadBatchAsync<Msg>(null);
        Assert.Empty(none.Entries);
        Assert.Empty(none.Continuation);
        Assert.False(none.HasMore);
    }
}

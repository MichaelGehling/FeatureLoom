using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Ascending / Descending fields: the writer keeps their order across the log (clamp or reject), the reader binary searches them.
public partial class LogReaderTests
{
    public class Tick
    {
        public DateTime Time { get; set; }
        public ulong Seq { get; set; }
        public ulong Countdown { get; set; }
        public int Level { get; set; }
    }

    private const int SeqField = 0, CountdownField = 1, TickLevelField = 2;

    private static LogIndexSchema CreateMonotonicSchema() => new LogIndexSchema(
        flagNames: new[] { "error" },
        fields: new[]
        {
            new LogFieldDefinition("seq", LogFieldKind.Ascending, 4),
            new LogFieldDefinition("countdown", LogFieldKind.Descending, 2),
            new LogFieldDefinition("level", LogFieldKind.Raw, 1)
        },
        typeIdSize: 1,
        headerMode: LogHeaderMode.Minimal);

    private LogPayloadTypeRegistry CreateTickRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Tick>(name: "tick")
            .Timestamp(t => t.Time)
            .Field("seq", t => t.Seq)
            .Field("countdown", t => t.Countdown)
            .Field("level", t => (ulong)t.Level)
            .Flag("error", t => t.Level > 3));
        return registry;
    }

    private LogWriter CreateTickWriter(LogIndexSchema schema, LogMonotonicFieldViolation violation = LogMonotonicFieldViolation.Clamp, int zoneMapBlockSize = LogZoneMap.DefaultBlockSize) =>
        new LogWriter(new LogStorageOptions
        {
            Directory = directory, Schema = schema, MonotonicFieldViolation = violation, ZoneMapBlockSize = zoneMapBlockSize,
            Flush = new LogFlushPolicy { FlushToDisk = false }
        }, CreateTickRegistry(schema));

    private LogReader CreateTickReader(LogIndexSchema schema) => new LogReader(directory, CreateTickRegistry(schema));

    private static Tick NewTick(int i, ulong seq, ulong countdown) => new Tick { Time = T0.AddMilliseconds(i), Seq = seq, Countdown = countdown, Level = i % 7 };

    private static long CountWhere(LogReader reader, params LogFieldFilter[] filters) => reader.CountAsync(new LogQuery { FieldFilters = filters }).Result;

    [Fact]
    public async Task Monotonic_Clamp_StoresPreviousValue()
    {
        var schema = CreateMonotonicSchema();
        using (var writer = CreateTickWriter(schema))
        {
            writer.Append(NewTick(0, 5, 100));
            writer.Append(NewTick(1, 3, 120));   // both out of order: stored as 5 / 100
            writer.Append(NewTick(2, 7, 90));
            await writer.FlushAsync();
        }
        using var reader = CreateTickReader(schema);
        Assert.Equal(2, CountWhere(reader, LogFieldFilter.ValueEquals(SeqField, 5)));
        Assert.Equal(0, CountWhere(reader, LogFieldFilter.ValueEquals(SeqField, 3)));
        Assert.Equal(2, CountWhere(reader, LogFieldFilter.ValueEquals(CountdownField, 100)));
        Assert.Equal(0, CountWhere(reader, LogFieldFilter.ValueEquals(CountdownField, 120)));
        // The payload keeps the original values.
        var ticks = await reader.QueryAsync<Tick>(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(SeqField, 5) } });
        Assert.Equal(new ulong[] { 5, 3 }, ticks.Select(t => t.Payload.Seq));
    }

    [Fact]
    public async Task Monotonic_Reject_FailsOnlyTheViolatingEntry()
    {
        var schema = CreateMonotonicSchema();
        using (var writer = CreateTickWriter(schema, LogMonotonicFieldViolation.Reject))
        {
            writer.Append(NewTick(0, 5, 100));
            Assert.Throws<ArgumentException>(() => writer.Append(NewTick(1, 4, 100)));
            Assert.Throws<ArgumentException>(() => writer.Append(NewTick(1, 5, 101)));
            var id = writer.Append(NewTick(2, 5, 100));    // equal values are allowed
            Assert.Equal(1u, id.EntryIndex);

            // Batch: entries before the violation stay written.
            Assert.Throws<ArgumentException>(() => writer.AppendMany(new[] { NewTick(3, 6, 99), NewTick(4, 2, 98), NewTick(5, 8, 97) }));
            await Assert.ThrowsAsync<ArgumentException>(() => writer.AppendAsync(NewTick(6, 1, 90)));
            Assert.Equal(3u, (await writer.AppendAsync(NewTick(7, 9, 90))).EntryIndex);
        }
        using var reader = CreateTickReader(schema);
        var all = await reader.QueryAsync<Tick>(new LogQuery());
        Assert.Equal(new ulong[] { 5, 5, 6, 9 }, all.Select(t => t.Payload.Seq));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Monotonic_OrderIsKeptAcrossRolloverAndReopen(bool activeSegmentEmpty)
    {
        var schema = CreateMonotonicSchema();
        using (var writer = CreateTickWriter(schema, LogMonotonicFieldViolation.Reject))
        {
            writer.Append(NewTick(0, 10, 50));
            await writer.RolloverAsync();
            Assert.Throws<ArgumentException>(() => writer.Append(NewTick(1, 9, 50)));
            if (!activeSegmentEmpty) writer.Append(NewTick(1, 20, 40));
        }
        using (var writer = CreateTickWriter(schema, LogMonotonicFieldViolation.Reject))
        {
            ulong seq = activeSegmentEmpty ? 10u : 20u, countdown = activeSegmentEmpty ? 50u : 40u;
            Assert.Throws<ArgumentException>(() => writer.Append(NewTick(2, seq - 1, countdown)));
            Assert.Throws<ArgumentException>(() => writer.Append(NewTick(2, seq, countdown + 1)));
            writer.Append(NewTick(2, seq, countdown));
        }
    }

    // Segments exceed one 64 KB cursor chunk, so they are binary searched. Block size 16: zone maps cover everything, no probes;
    // 32768: closed segments are covered by their final partial block, the active one is not covered at all.
    [Theory]
    [InlineData(0)]
    [InlineData(LogZoneMap.MinBlockSize)]
    [InlineData(32768)]
    public async Task Monotonic_QueriesMatchReference(int zoneMapBlockSize)
    {
        var schema = CreateMonotonicSchema();
        Assert.True(6000 * schema.RecordSize > 64 * 1024);
        var ticks = new List<Tick>();
        var random = new Random(42);
        ulong seq = 0, countdown = 60_000;
        using (var writer = CreateTickWriter(schema, zoneMapBlockSize: zoneMapBlockSize))
        {
            for (int i = 0; i < 20_000; i++)
            {
                if (i == 6000 || i == 12_000) await writer.RolloverAsync();
                // Steps of 0..3 produce runs of equal values.
                seq += (ulong)random.Next(4);
                countdown -= (ulong)random.Next(3);
                var tick = NewTick(i, seq, countdown);
                ticks.Add(tick);
                writer.Append(tick);
            }
        }
        using var reader = CreateTickReader(schema);
        ulong maxSeq = seq, minCountdown = countdown;

        async Task Check(Func<Tick, bool> predicate, DateTime? from = null, DateTime? to = null, params LogFieldFilter[] filters)
        {
            foreach (bool reverse in new[] { false, true })
            {
                foreach (int? limit in new int?[] { null, 1, 25 })
                {
                    IEnumerable<Tick> expected = ticks.Where(t => predicate(t) && (!from.HasValue || t.Time >= from) && (!to.HasValue || t.Time < to));
                    if (reverse) expected = expected.Reverse();
                    if (limit.HasValue) expected = expected.Take(limit.Value);
                    var actual = await reader.QueryAsync<Tick>(new LogQuery { From = from, To = to, FieldFilters = filters, Reverse = reverse, Limit = limit });
                    Assert.Equal(expected.Select(t => t.Time), actual.Select(e => e.Payload.Time));
                }
            }
        }

        // ~1.5 per step: seq reaches ~30000, countdown sinks to ~40000; segment boundaries at seq ~9000 and ~18000.
        ulong midSeq = ticks[9000].Seq, midCountdown = ticks[9000].Countdown, boundarySeq = ticks[6000].Seq;
        await Check(t => t.Seq == midSeq, filters: LogFieldFilter.ValueEquals(SeqField, midSeq));
        await Check(t => t.Seq == boundarySeq, filters: LogFieldFilter.ValueEquals(SeqField, boundarySeq));
        await Check(t => t.Seq == 0, filters: LogFieldFilter.ValueEquals(SeqField, 0));
        await Check(t => t.Seq == maxSeq, filters: LogFieldFilter.ValueEquals(SeqField, maxSeq));
        await Check(t => false, filters: LogFieldFilter.ValueEquals(SeqField, maxSeq + 1));
        await Check(t => t.Seq >= 8000 && t.Seq <= 19_000, filters: LogFieldFilter.ValueRange(SeqField, 8000, 19_000));
        await Check(t => t.Seq <= 300, filters: LogFieldFilter.ValueRange(SeqField, 0, 300));
        await Check(t => t.Seq >= 29_000, filters: LogFieldFilter.ValueRange(SeqField, 29_000, ulong.MaxValue));
        await Check(t => t.Countdown == midCountdown, filters: LogFieldFilter.ValueEquals(CountdownField, midCountdown));
        await Check(t => t.Countdown == 60_000, filters: LogFieldFilter.ValueEquals(CountdownField, 60_000));
        await Check(t => t.Countdown >= 45_000 && t.Countdown <= 52_000, filters: LogFieldFilter.ValueRange(CountdownField, 45_000, 52_000));
        await Check(t => t.Countdown <= minCountdown + 10, filters: LogFieldFilter.ValueRange(CountdownField, 0, minCountdown + 10));
        await Check(t => t.Countdown >= 59_990, filters: LogFieldFilter.ValueRange(CountdownField, 59_990, ulong.MaxValue));
        await Check(t => t.Seq >= 10_000 && t.Seq <= 25_000 && t.Countdown <= 50_000 && t.Level == 2,
            filters: new[] { LogFieldFilter.ValueRange(SeqField, 10_000, 25_000), LogFieldFilter.ValueRange(CountdownField, 0, 50_000), LogFieldFilter.ValueEquals(TickLevelField, 2) });
        await Check(t => t.Seq >= 5000 && t.Seq <= 20_000, T0.AddMilliseconds(4000), T0.AddMilliseconds(15_000), LogFieldFilter.ValueRange(SeqField, 5000, 20_000));
        await Check(t => t.Seq >= 500 && t.Seq <= 600, T0.AddMilliseconds(2500), null, LogFieldFilter.ValueRange(SeqField, 500, 600));
        await Check(t => t.Seq >= 25_000, T0.AddMilliseconds(15_000), null, LogFieldFilter.ValueRange(SeqField, 25_000, ulong.MaxValue));
    }

    // Without zone map the whole segment is binary searched; with 16384-entry blocks only the uncovered tail (entries 16384+) is.
    [Theory]
    [InlineData(SeqField, 0)]
    [InlineData(CountdownField, 0)]
    [InlineData(SeqField, 16384)]
    [InlineData(CountdownField, 16384)]
    public async Task Monotonic_FiltersAreBinarySearched(int field, int zoneMapBlockSize)
    {
        const int count = 30_000;
        var schema = CreateMonotonicSchema();
        Assert.True((count - 16384) * schema.RecordSize > 64 * 1024);
        using (var writer = CreateTickWriter(schema, zoneMapBlockSize: zoneMapBlockSize))
        {
            writer.AppendMany(Enumerable.Range(0, count).Select(i => NewTick(i, (ulong)i, (ulong)(40_000 - i))));
        }
        ulong target = field == SeqField ? 25_000ul : 40_000ul - 25_000;

        // Breaks the order on disk: record 20000 (never probed) now also holds the target value, but lies outside the binary searched range.
        string indexFile = Assert.Single(Directory.GetFiles(directory, "*" + LogSegmentFiles.IndexExtension));
        var bytes = File.ReadAllBytes(indexFile);
        int headerSize;
        using (var stream = new MemoryStream(bytes))
        {
            LogIndexFileHeader.Read(stream);
            headerSize = (int)stream.Position;
        }
        LittleEndian.Write(bytes, headerSize + 20_000 * schema.RecordSize + schema.GetFieldOffset(field), target, schema.Fields[field].Size);
        File.WriteAllBytes(indexFile, bytes);

        using var reader = CreateTickReader(schema);
        var result = await reader.QueryInfoAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(field, target) } });
        Assert.Equal(25_000u, Assert.Single(result).Id.EntryIndex);
        // A range spanning covered blocks and the tail (16000..17000 by entry index).
        var spanning = field == SeqField ? LogFieldFilter.ValueRange(field, 16_000, 17_000) : LogFieldFilter.ValueRange(field, 40_000 - 17_000, 40_000 - 16_000);
        Assert.Equal(1001, await reader.CountAsync(new LogQuery { FieldFilters = new[] { spanning } }));
        // Without the field filter, all records are still there.
        Assert.Equal(count, await reader.CountAsync(new LogQuery()));
    }
}

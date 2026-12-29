using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// CountByFieldAsync and CountByTimeAsync.
public class LogReaderAggregationTests : LogStorageTestBase
{
    public class Msg
    {
        public DateTime Time { get; set; }
        public int Level { get; set; }
        public string Path { get; set; }
    }

    private const int LevelField = 0;
    private const int PathField = 1;
    // A Monday.
    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static LogIndexSchema CreateSchema(LogFieldKind pathKind = LogFieldKind.Handle, int pathSize = 2) => new LogIndexSchema(
        fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("path", pathKind, pathSize) }, typeIdSize: 1);

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time);
        if (schema.TryGetFieldIndex("level", out _)) type.Field("level", m => (ulong)m.Level);
        if (schema.TryGetFieldIndex("path", out int path))
        {
            if (schema.Fields[path].Kind == LogFieldKind.Raw) type.Field("path", m => (ulong)m.Level);
            else type.Field("path", m => m.Path);
        }
        registry.Register(type);
        return registry;
    }

    private LogWriter CreateWriter(LogIndexSchema schema, bool updateLog = false) => new LogWriter(new LogStorageOptions
    {
        Directory = directory,
        Schema = schema,
        UpdateExistingLog = updateLog,
        Flush = new LogFlushPolicy { FlushToDisk = false },
        Maintenance = { AutoRun = false }
    }, CreateRegistry(schema));

    private LogReader CreateReader(LogIndexSchema schema) => new LogReader(directory, CreateRegistry(schema));

    private static List<Msg> CreateMessages(int count, int distinctPaths, int firstSecond = 0)
    {
        var random = new Random(count + distinctPaths + firstSecond);
        return Enumerable.Range(0, count).Select(i =>
        {
            int n = random.Next(distinctPaths + 2);
            return new Msg { Time = T0.AddSeconds(firstSecond + i), Level = random.Next(40), Path = n == distinctPaths ? null : n > distinctPaths ? "" : "/p" + n };
        }).ToList();
    }

    private static IEnumerable<string> ExpectedPaths(IEnumerable<Msg> messages) => messages.GroupBy(m => m.Path ?? "")
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}: {g.Count()}");

    private static async Task<IEnumerable<string>> CountPaths(LogReader reader, LogQuery query = null) => (await reader.CountByFieldAsync(PathField, query)).Select(c => c.ToString());

    [Fact]
    public async Task CountByField_RawValues()
    {
        var schema = CreateSchema();
        var messages = CreateMessages(200, 5);
        using (var writer = CreateWriter(schema))
        {
            writer.AppendMany(messages.Take(120));
            await writer.RolloverAsync();
            writer.AppendMany(messages.Skip(120));
        }
        using var reader = CreateReader(schema);
        var expected = messages.GroupBy(m => m.Level).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => ((ulong)g.Key, (string)null, (long)g.Count()));
        Assert.Equal(expected, (await reader.CountByFieldAsync(LevelField, new LogQuery())).Select(c => (c.Value, c.Source, c.Count)));

        // Filters and limits select the counted entries.
        var filtered = await reader.CountByFieldAsync(LevelField, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(LevelField, 3) } });
        Assert.Equal((3ul, (long)messages.Count(m => m.Level == 3)), (Assert.Single(filtered).Value, filtered[0].Count));
        Assert.Equal(50, (await reader.CountByFieldAsync(LevelField, new LogQuery { Limit = 50, Reverse = true })).Sum(c => c.Count));
        Assert.Empty(await reader.CountByFieldAsync(LevelField, new LogQuery { From = T0.AddDays(1) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.CountByFieldAsync(2, null));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.CountByFieldAsync(-1, null));
    }

    [Theory]
    [InlineData(LogFieldKind.Handle, 2, 20)]
    // More values than a 1-byte field has handles for.
    [InlineData(LogFieldKind.Handle, 1, 400)]
    // Many hash collisions.
    [InlineData(LogFieldKind.Hash, 1, 400)]
    public async Task CountByField_SourceValues(LogFieldKind kind, int size, int distinct)
    {
        var schema = CreateSchema(kind, size);
        var messages = CreateMessages(2000, distinct);
        using (var writer = CreateWriter(schema))
        {
            writer.AppendMany(messages.Take(1200));
            await writer.RolloverAsync();
            writer.AppendMany(messages.Skip(1200));
        }
        using var reader = CreateReader(schema);
        Assert.Equal(ExpectedPaths(messages), await CountPaths(reader));
        Assert.Equal(ExpectedPaths(messages.Where(m => m.Level == 2)), await CountPaths(reader, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(LevelField, 2) } }));
        Assert.Equal(ExpectedPaths(messages.Take(77)), await CountPaths(reader, new LogQuery { Limit = 77 }));
        Assert.All(await reader.CountByFieldAsync(PathField, null), c => Assert.Equal(0ul, c.Value));
    }

    [Fact]
    public async Task CountByField_HandleValues_AreReadFromTheRecordsIfTheLookupTableIsMissing()
    {
        var schema = CreateSchema();
        var messages = CreateMessages(100, 10);
        using (var writer = CreateWriter(schema)) writer.AppendMany(messages);
        File.Delete(Path.Combine(directory, LogHandleTableFile.FileName));
        using var reader = CreateReader(schema);
        Assert.Equal(ExpectedPaths(messages), await CountPaths(reader));
    }

    [Fact]
    public async Task CountByField_SchemaChanges()
    {
        var withoutPath = new LogIndexSchema(fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) }, typeIdSize: 1);
        var first = CreateMessages(50, 5);
        var second = CreateMessages(50, 8, 50);
        var third = CreateMessages(300, 300, 100);
        var fourth = CreateMessages(100, 300, 400);
        using (var writer = CreateWriter(withoutPath)) writer.AppendMany(first);
        using (var writer = CreateWriter(CreateSchema(LogFieldKind.Hash, 4), true)) writer.AppendMany(second);
        using (var writer = CreateWriter(CreateSchema(LogFieldKind.Handle, 1), true)) writer.AppendMany(third);
        using (var writer = CreateWriter(CreateSchema(LogFieldKind.Handle, 2), true)) writer.AppendMany(fourth);

        using var reader = CreateReader(CreateSchema());
        // Segments without the field are skipped and don't count towards the limit; Hash and Handle segments are combined.
        Assert.Equal(ExpectedPaths(second.Concat(third).Concat(fourth)), await CountPaths(reader));
        Assert.Equal(ExpectedPaths(second.Take(10)), await CountPaths(reader, new LogQuery { Limit = 10 }));
        Assert.Equal(500, (await reader.CountByFieldAsync(LevelField, null)).Sum(c => c.Count));

        using var rawReader = CreateReader(CreateSchema(LogFieldKind.Raw, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rawReader.CountByFieldAsync(PathField, null));
    }

    [Theory]
    [InlineData(LogFieldKind.Handle)]
    [InlineData(LogFieldKind.Hash)]
    public async Task CountByField_IgnoresDeletedAndUnreadableRecords(LogFieldKind kind)
    {
        var schema = CreateSchema(kind);
        using (var writer = CreateWriter(schema))
        {
            var id = writer.Append(new Msg { Time = T0, Path = "/a" });
            writer.Append(new Msg { Time = T0, Path = "/a" });
            writer.Append(new Msg { Time = T0, Path = "/b", Level = 77 });
            writer.Append(new Msg { Time = T0, Path = "/c" });
            Assert.True(await writer.TryDeleteAsync(id));
        }
        CorruptText(SegmentFile(1), "77");
        using var reader = CreateReader(schema);
        // Handles don't need the damaged record.
        Assert.Equal(kind == LogFieldKind.Handle ? new[] { "/a: 1", "/b: 1", "/c: 1" } : new[] { "/a: 1", "/c: 1" }, await CountPaths(reader));
        Assert.Equal(kind == LogFieldKind.Handle ? new[] { "/a: 1", "/b: 1" } : new[] { "/a: 1", "/c: 1" }, await CountPaths(reader, new LogQuery { Limit = 2 }));
    }

    [Fact]
    public async Task CountByTime_ReturnsNonEmptyBuckets()
    {
        var schema = CreateSchema();
        var times = new[] { T0.AddMinutes(1), T0.AddMinutes(59), T0.AddHours(1), T0.AddHours(5).AddTicks(-10000), T0.AddDays(3) };
        using (var writer = CreateWriter(schema))
        {
            foreach (var time in times)
            {
                writer.Append(new Msg { Time = time, Level = time.Minute == 59 ? 1 : 0 });
                if (time.Hour == 1) await writer.RolloverAsync();
            }
        }
        using var reader = CreateReader(schema);
        var hours = await reader.CountByTimeAsync(TimeSpan.FromHours(1), null);
        Assert.Equal(new[] { (T0, 2L), (T0.AddHours(1), 1L), (T0.AddHours(4), 1L), (T0.AddDays(3), 1L) }, hours.Select(c => (c.Start, c.Count)));
        Assert.All(hours, c => Assert.Equal(DateTimeKind.Utc, c.Start.Kind));
        // Independent of the query order.
        Assert.Equal(hours, await reader.CountByTimeAsync(TimeSpan.FromHours(1), new LogQuery { Reverse = true }));
        Assert.Equal(new[] { (T0, 4L), (T0.AddDays(3), 1L) }, (await reader.CountByTimeAsync(TimeSpan.FromDays(1), null)).Select(c => (c.Start, c.Count)));
        Assert.Equal(new[] { (T0, 5L) }, (await reader.CountByTimeAsync(TimeSpan.FromDays(7), null)).Select(c => (c.Start, c.Count)));
        Assert.Equal(5, Assert.Single(await reader.CountByTimeAsync(TimeSpan.MaxValue, null)).Count);

        var filtered = await reader.CountByTimeAsync(TimeSpan.FromHours(1), new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(LevelField, 1) } });
        Assert.Equal(new[] { (T0, 1L), (T0.AddHours(4), 1L) }, filtered.Select(c => (c.Start, c.Count)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.CountByTimeAsync(TimeSpan.Zero, null));
    }
}

using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Effect of zone maps (block summaries, see <see cref="LogZoneMap"/>) on selective queries over <see cref="Count"/> entries
/// in one segment. All results are per call.
/// </summary>
/// <remarks>
/// The "batch" field is clustered (1000 consecutive entries per value), like ids, tenants or job runs written in bursts;
/// the "level" field is uniformly spread, so its blocks can't be skipped (shows the overhead of the block checks).
/// Errors occur only in a single burst of 50 entries. The files are written once per parameter set and read from the OS file cache.
/// </remarks>
[MemoryDiagnoser]
public class LogReaderZoneMapBenchmark
{
    private const int Count = 100_000;
    private string directory;
    private LogReader reader;
    private ulong errorFlag;

    public class Msg
    {
        public DateTime Time { get; set; }
        public int Batch { get; set; }
        public int Level { get; set; }
        public bool Error { get; set; }
    }

    /// <summary>Zone map block size; 0 disables zone maps.</summary>
    [Params(0, 1024)]
    public int ZoneMapBlockSize { get; set; }

    /// <summary>Kind of the "batch" field; <see cref="LogFieldKind.Ascending"/> lets the reader binary search batch filters.</summary>
    [Params(LogFieldKind.Raw, LogFieldKind.Ascending)]
    public LogFieldKind BatchKind { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogZoneMapBenchmark", Guid.NewGuid().ToString("N"));
        var schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: new[] { new LogFieldDefinition("batch", BatchKind, 2), new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            typeIdSize: 1,
            headerMode: LogHeaderMode.Minimal);
        schema.TryGetFlagMask("error", out errorFlag);

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var messages = Enumerable.Range(0, Count).Select(i => new Msg { Time = t0.AddMilliseconds(i), Batch = i / 1000, Level = i % 5, Error = i >= 42_000 && i < 42_050 }).ToArray();
        var options = new LogStorageOptions { Directory = directory, Schema = schema, ZoneMapBlockSize = ZoneMapBlockSize };
        using (var writer = new LogWriter(options, CreateRegistry(schema)))
        {
            writer.AppendMany(messages);
        }
        reader = new LogReader(directory, CreateRegistry(schema));
    }

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time).Field("batch", m => (ulong)m.Batch).Field("level", m => (ulong)m.Level).Flag("error", m => m.Error));
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    /// <summary>One batch (1% of the entries) with payloads.</summary>
    [Benchmark]
    public async Task<int> QueryBatch() => (await reader.QueryAsync<Msg>(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 57) } })).Count;

    /// <summary>Count of a batch range (3%), index only.</summary>
    [Benchmark]
    public Task<long> CountBatchRange() => reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(0, 20, 22) } });

    /// <summary>The rare error entries (0.05%) with payloads.</summary>
    [Benchmark]
    public async Task<int> QueryRareFlag() => (await reader.QueryAsync<Msg>(new LogQuery { RequiredFlags = errorFlag })).Count;

    /// <summary>Newest entry of an old batch: a reverse limited query that has to pass most of the segment.</summary>
    [Benchmark]
    public async Task<int> LatestOfOldBatch() => (await reader.QueryAsync<Msg>(new LogQuery { Reverse = true, Limit = 1, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) } })).Count;

    /// <summary>Non-clustered filter (20% match everywhere): no block can be skipped, shows the overhead of the checks.</summary>
    [Benchmark]
    public Task<long> CountSpreadField() => reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(1, 3) } });
}

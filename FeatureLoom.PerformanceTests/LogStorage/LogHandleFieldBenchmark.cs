using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// <see cref="LogFieldKind.Handle"/> vs. <see cref="LogFieldKind.Hash"/> fields for a string field ("path") with
/// <see cref="DistinctValues"/> distinct values over <see cref="EntryCount"/> entries (zone maps enabled, values random).
/// </summary>
/// <remarks>
/// Queries: equality (1 value, ~0.1% of the entries) and a prefix predicate (10% of the values). On Hash fields the predicate
/// can't be pre-filtered and reads every record header. Appends write existing values (the table is warm), so the lookup table
/// adds a dictionary lookup per entry instead of a hash computation.
/// </remarks>
[MemoryDiagnoser]
public class LogHandleFieldBenchmark
{
    private const int EntryCount = 100_000;
    private const int DistinctValues = 1000;
    private string directory;
    private LogIndexSchema schema;
    private LogReader reader;
    private LogWriter writer;
    private Msg[] batch;

    public class Msg
    {
        public string Path { get; set; }
    }

    [Params(LogFieldKind.Hash, LogFieldKind.Handle)]
    public LogFieldKind Kind { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogHandleFieldBenchmark", Guid.NewGuid().ToString("N"));
        schema = new LogIndexSchema(
            fields: new[] { new LogFieldDefinition("path", Kind, Kind == LogFieldKind.Hash ? 4 : 2) },
            typeIdSize: 1,
            headerMode: LogHeaderMode.Full);

        var paths = Enumerable.Range(0, DistinctValues).Select(i => $"/service{i % 10}/endpoint/{i}").ToArray();
        var random = new Random(1);
        var options = new LogStorageOptions { Directory = directory, Schema = schema, ZoneMapBlockSize = 64, Flush = new LogFlushPolicy { FlushToDisk = false } };
        writer = new LogWriter(options, CreateRegistry());
        // Distinct string instances, like values parsed from requests (no reference-equality shortcut).
        writer.AppendMany(Enumerable.Range(0, EntryCount).Select(_ => new Msg { Path = new string(paths[random.Next(DistinctValues)].ToCharArray()) }).ToArray());
        batch = Enumerable.Range(0, 100).Select(_ => new Msg { Path = new string(paths[random.Next(DistinctValues)].ToCharArray()) }).ToArray();
        reader = new LogReader(directory, CreateRegistry());
    }

    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Field("path", m => m.Path));
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        writer.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    private static readonly LogQuery EqualsQuery = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(0, "/service3/endpoint/573") } };
    private static readonly LogQuery PrefixQuery = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceMatches(0, p => p.StartsWith("/service3/", StringComparison.Ordinal)) } };

    /// <summary>Count of one value.</summary>
    [Benchmark]
    public Task<long> CountEquals() => reader.CountAsync(EqualsQuery);

    /// <summary>Entries of one value with payloads.</summary>
    [Benchmark]
    public async Task<int> QueryEquals() => (await reader.QueryAsync<Msg>(EqualsQuery)).Count;

    /// <summary>Count of a prefix predicate (10% of the entries).</summary>
    [Benchmark]
    public Task<long> CountPrefix() => reader.CountAsync(PrefixQuery);

    /// <summary>Appends 100 entries with known values (per call; the log grows over the run).</summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendMany() => writer.AppendMany(batch);
}

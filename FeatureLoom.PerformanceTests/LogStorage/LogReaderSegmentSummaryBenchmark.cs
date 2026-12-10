using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Effect of segment summaries (<see cref="LogSegmentSummaryFile"/>) on selective queries over <see cref="SegmentCount"/>
/// closed segments of <see cref="SegmentSize"/> entries. All results are per call.
/// </summary>
/// <remarks>
/// The "batch" field is clustered (one value per segment), the time range covers a single old segment.
/// Without summaries the <c>segments.sum</c> file is deleted after writing, so the reader has to open every segment and
/// check its zone map. "Cold" benchmarks create a new reader per call, like a one-shot query tool would.
/// The files are written once per parameter set and read from the OS file cache.
/// </remarks>
[MemoryDiagnoser]
public class LogReaderSegmentSummaryBenchmark
{
    private const int SegmentCount = 100;
    private const int SegmentSize = 1000;
    private string directory;
    private LogIndexSchema schema;
    private LogReader reader;
    private DateTime t0;

    public class Msg
    {
        public DateTime Time { get; set; }
        public int Batch { get; set; }
    }

    /// <summary>Whether the segment summary file is kept.</summary>
    [Params(false, true)]
    public bool Summaries { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogSegmentSummaryBenchmark", Guid.NewGuid().ToString("N"));
        schema = new LogIndexSchema(
            fields: new[] { new LogFieldDefinition("batch", LogFieldKind.Raw, 2) },
            typeIdSize: 1,
            headerMode: LogHeaderMode.Minimal);

        t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var options = new LogStorageOptions { Directory = directory, Schema = schema, ZoneMapBlockSize = 64 };
        using (var writer = new LogWriter(options, CreateRegistry()))
        {
            for (int s = 0; s < SegmentCount; s++)
            {
                if (s > 0) writer.RolloverAsync().GetAwaiter().GetResult();
                writer.AppendMany(Enumerable.Range(s * SegmentSize, SegmentSize).Select(i => new Msg { Time = t0.AddMilliseconds(i), Batch = s }).ToArray());
            }
        }
        if (!Summaries) File.Delete(Path.Combine(directory, LogSegmentSummaryFile.FileName));
        reader = new LogReader(directory, CreateRegistry());
    }

    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time).Field("batch", m => (ulong)m.Batch));
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    private LogQuery BatchQuery => new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 57) } };

    /// <summary>Count of one batch (1 of 100 segments), index only.</summary>
    [Benchmark]
    public Task<long> CountBatch() => reader.CountAsync(BatchQuery);

    /// <summary>One batch with payloads.</summary>
    [Benchmark]
    public async Task<int> QueryBatch() => (await reader.QueryAsync<Msg>(BatchQuery)).Count;

    /// <summary>Count of a time range inside an old segment.</summary>
    [Benchmark]
    public Task<long> CountTimeRange() => reader.CountAsync(new LogQuery { From = t0.AddMilliseconds(23_100), To = t0.AddMilliseconds(23_200) });

    /// <summary>Newest entry of an old batch: a reverse limited query that has to pass most segments.</summary>
    [Benchmark]
    public async Task<int> LatestOfOldBatch() => (await reader.QueryAsync<Msg>(new LogQuery { Reverse = true, Limit = 1, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) } })).Count;

    /// <summary>Count of one batch with a new reader (no cached handles or zone maps).</summary>
    [Benchmark]
    public async Task<long> ColdCountBatch()
    {
        using var coldReader = new LogReader(directory, CreateRegistry());
        return await coldReader.CountAsync(BatchQuery);
    }
}

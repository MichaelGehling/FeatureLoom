using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Latest-value queries (<see cref="LogReader.QueryLatestAsync{T}"/>) whose results are spread over <see cref="SegmentCount"/> segments:
/// every segment holds the only value of one key, so a query over all keys has to visit every segment. All results are per call.
/// </summary>
/// <remarks>
/// The files are written once per parameter set and read from the OS file cache with cached segment handles.
/// </remarks>
[MemoryDiagnoser]
public class LogReaderLatestBenchmark
{
    private string directory;
    private LogIndexSchema schema;
    private LogReader reader;

    public class Reading
    {
        public DateTime Time { get; set; }
        public string Sensor { get; set; }
        public int Value { get; set; }
    }

    /// <summary>Number of segments, each with one key.</summary>
    [Params(10, 100, 1000)]
    public int SegmentCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogLatestBenchmark", Guid.NewGuid().ToString("N"));
        schema = new LogIndexSchema(
            fields: new[] { new LogFieldDefinition("sensor", LogFieldKind.Handle, 4), new LogFieldDefinition("value", LogFieldKind.Raw, 4) },
            typeIdSize: 1);
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var options = new LogStorageOptions
        {
            Directory = directory,
            Schema = schema,
            Flush = new LogFlushPolicy { FlushToDisk = false },
            Maintenance = { AutoRun = false },
            KeyState = new LogKeyStatePolicy { KeyFields = new[] { "sensor" } }
        };
        using (var writer = new LogWriter(options, CreateRegistry()))
        {
            for (int s = 0; s < SegmentCount; s++)
            {
                if (s > 0) writer.RolloverAsync().GetAwaiter().GetResult();
                writer.Append(new Reading { Time = t0.AddMinutes(s), Sensor = "sensor" + s, Value = s });
            }
            writer.RunMaintenanceAsync().GetAwaiter().GetResult();
        }
        reader = new LogReader(directory, CreateRegistry()) { HandleIdleTimeout = TimeSpan.Zero };
        int count = LatestInfo().GetAwaiter().GetResult();
        if (count != SegmentCount) throw new InvalidOperationException($"Expected {SegmentCount} keys, got {count}.");
    }

    private LogPayloadTypeRegistry CreateRegistry()
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Reading>(name: "reading").Timestamp(r => r.Time).Field("sensor", r => r.Sensor).Field("value", r => (ulong)r.Value));
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    /// <summary>Latest entry of every key, index only.</summary>
    [Benchmark]
    public async Task<int> LatestInfo() => (await reader.QueryLatestInfoAsync(new LogQuery())).Count;

    /// <summary>Latest entry of every key with its payload.</summary>
    [Benchmark]
    public async Task<int> Latest() => (await reader.QueryLatestAsync<Reading>(new LogQuery())).Count;
}

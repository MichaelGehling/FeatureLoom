using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Reads from a closed, compressed segment whose index is compressed (<see cref="LogCompressedIndex"/>, <see cref="CompressIndex"/> true)
/// compared to the same segment with an uncompressed index. Results are per entry for the full scans (<see cref="CountAll"/>,
/// <see cref="CountLevel"/>, <see cref="QueryAll"/>), per call otherwise.
/// </summary>
/// <remarks>
/// One closed segment with <see cref="Count"/> tiny entries (4-byte payload, one entry per 20 ms with pseudo-random jitter; 14-byte index records:
/// time, position, flags, ascending 4-byte <c>seq</c> field, 1-byte pseudo-random <c>level</c> field) plus an active segment with one entry, the case index
/// compression is meant for. Files are written once per parameter set, so reads come from the OS file cache. The segment is compressed in
/// both cases; the measured difference is index block decoding (the reader caches the last decoded index block per segment). Sizes and a
/// single-shot index compression time are printed during setup.
/// </remarks>
[MemoryDiagnoser]
public class LogReaderIndexCompressionBenchmark
{
    public class Tick
    {
        public DateTime Time { get; set; }
        public int Value { get; set; }
    }

    private const int Count = 1_000_000;
    private const int SeqField = 0;
    private const int LevelField = 1;
    private string directory;
    private LogReader reader;
    private LogEntryId[] ids;
    private DateTime[] times;
    private int nextRandom;
    private int nextSequential;
    private int nextWindow;

    /// <summary>Compresses the index of the closed segment.</summary>
    [Params(false, true)]
    public bool CompressIndex { get; set; }

    /// <summary>Codec of segment and index: GZip, or Zstd (.NET 11+).</summary>
    [Params("GZip", "Zstd")]
    public string Codec { get; set; }

    private ILogSegmentCompression Compression => Codec == "Zstd" ? LogSegmentCompressions.Zstd : LogSegmentCompressions.GZip;

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogReaderIndexCompressionBenchmark", Guid.NewGuid().ToString("N"));
        var schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: new[]
            {
                new LogFieldDefinition("seq", LogFieldKind.Ascending, 4),
                new LogFieldDefinition("level", LogFieldKind.Raw, 1),
            },
            headerMode: LogHeaderMode.Minimal);

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var ticks = Enumerable.Range(0, Count).Select(i => new Tick { Time = t0.AddMilliseconds(i * 20L + Hash(i) % 20), Value = i }).ToArray();
        times = ticks.Select(t => t.Time).ToArray();
        using (var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry(schema)))
        {
            ids = writer.AppendMany(ticks).ToArray();
            writer.RolloverAsync().Wait();
            writer.Append(new Tick { Time = times[Count - 1].AddMilliseconds(20), Value = Count });
        }

        string indexFile = Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(1)).Single();
        long segmentLength = new FileInfo(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension)).Length;
        long indexLength = new FileInfo(indexFile).Length;
        string compressedFile = LogCompressedSegment.CompressSegment(indexFile, Compression);
        long compressedLength = new FileInfo(compressedFile).Length;
        string sizes = $"// {Codec}: .log {segmentLength} -> {compressedLength} bytes, .idx {indexLength} bytes";
        if (CompressIndex)
        {
            var watch = Stopwatch.StartNew();
            LogCompressedIndex.CompressIndex(indexFile, Compression);
            watch.Stop();
            long compressedIndexLength = new FileInfo(indexFile).Length;
            sizes += $" -> {compressedIndexLength} bytes ({(double)compressedIndexLength / indexLength:P1}), compressed in {watch.Elapsed.TotalMilliseconds:F0} ms (single run)";
        }
        Console.WriteLine(sizes);
        reader = new LogReader(directory, CreateRegistry(schema));
    }

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Tick>(
            (t, stream) => stream.Write(BitConverter.GetBytes(t.Value), 0, 4),
            segment => { var a = segment.AsArraySegment; return new Tick { Value = BitConverter.ToInt32(a.Array, a.Offset) }; },
            name: "tick")
            .Timestamp(t => t.Time)
            .Field("seq", t => (ulong)t.Value)
            .Field("level", t => Level(t.Value))
            .Flag("error", t => Level(t.Value) == 4));
        return registry;
    }

    // Pseudo-random but reproducible: time jitter (0-19 ms on a 20 ms grid, so times stay strictly increasing) and level.
    private static uint Hash(int i)
    {
        uint h = unchecked((uint)i * 2654435761u);
        h ^= h >> 15;
        h = unchecked(h * 2246822519u);
        return h ^ (h >> 13);
    }

    private static ulong Level(int value) => (Hash(value) >> 8) % 5;

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    /// <summary>Index-only count of all entries (decodes every index block), per entry.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public Task<long> CountAll() => reader.CountAsync(new LogQuery());

    /// <summary>Index-only count with a <c>Raw</c> field filter (full index scan), per entry.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public Task<long> CountLevel() => reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(LevelField, 3) } });

    /// <summary>All entries with payloads, per entry.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> QueryAll() => (await reader.QueryAsync<Tick>(new LogQuery())).Count;

    /// <summary>Index-only count of a 1000-entry time window at changing positions (binary search by time), per call.</summary>
    [Benchmark]
    public Task<long> CountTimeWindow()
    {
        int first = NextWindow();
        return reader.CountAsync(new LogQuery { From = times[first], To = times[first + 999] });
    }

    /// <summary>Index-only count of a 1000-entry range of the ascending field at changing positions (binary search by field), per call.</summary>
    [Benchmark]
    public Task<long> CountSeqWindow()
    {
        int first = NextWindow();
        return reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(SeqField, (ulong)first, (ulong)first + 999) } });
    }

    /// <summary>Newest 100 entries of the closed segment with payloads, per call.</summary>
    [Benchmark]
    public async Task<int> Latest100() => (await reader.QueryAsync<Tick>(new LogQuery { Reverse = true, Limit = 100, To = times[Count - 1] })).Count;

    /// <summary>Point read at scattered positions: decodes one index block (and one segment block) per call.</summary>
    [Benchmark]
    public async Task<bool> TryReadRandom()
    {
        var id = ids[nextRandom];
        nextRandom = (nextRandom + 7919) % ids.Length;
        return (await reader.TryReadAsync<Tick>(id)).found;
    }

    /// <summary>Point reads of consecutive entries: mostly served from the cached blocks.</summary>
    [Benchmark]
    public async Task<bool> TryReadSequential()
    {
        var id = ids[nextSequential];
        nextSequential = (nextSequential + 1) % ids.Length;
        return (await reader.TryReadAsync<Tick>(id)).found;
    }

    private int NextWindow()
    {
        nextWindow = (nextWindow + 104_729) % (Count - 1000);
        return nextWindow;
    }
}

using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Reads from a block-wise compressed closed segment (<see cref="LogCompressedSegment"/>) compared to the uncompressed segment
/// (<see cref="BlockSize"/> 0), and compression throughput per block size and <see cref="Codec"/>.
/// Results are per returned entry for <see cref="QueryAll"/>, per call otherwise.
/// </summary>
/// <remarks>
/// One closed segment with <see cref="Count"/> log-like entries (~150 bytes, semi-repetitive text with a random-looking trace id) plus an active
/// segment with one entry. Files are written once per parameter set, so reads come from the OS file cache; the measured difference is
/// decompression. The reader caches the last decompressed block per segment, so <see cref="TryReadRandom"/> decompresses one block per call
/// while <see cref="TryReadSequential"/> mostly hits the cache. The compression ratio is printed during setup.
/// </remarks>
[MemoryDiagnoser]
public class LogReaderCompressionBenchmark
{
    public class Msg
    {
        public DateTime Time { get; set; }
        public int Level { get; set; }
        public string User { get; set; }
        public string Text { get; set; }
    }

    private const int Count = 100_000;
    private string directory;
    private LogReader reader;
    private LogEntryId[] ids;
    private DateTime lastClosedTime;
    private int nextRandom;
    private int nextSequential;
    private byte[] segmentData;
    private long[] recordStarts;
    private MemoryStream compressOutput;

    /// <summary>Target uncompressed block size; 0 keeps the segment uncompressed.</summary>
    [Params(0, 64 * 1024, 256 * 1024, 1024 * 1024)]
    public int BlockSize { get; set; }

    /// <summary>Codec name: GZip, or Zstd (.NET 11+); irrelevant for <see cref="BlockSize"/> 0.</summary>
    [Params("GZip", "Zstd")]
    public string Codec { get; set; }

    private ILogSegmentCompression Compression => Codec == "Zstd" ? LogSegmentCompressions.Zstd : LogSegmentCompressions.GZip;

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogReaderCompressionBenchmark", Guid.NewGuid().ToString("N"));
        var schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            typeIdSize: 1,
            headerMode: LogHeaderMode.Full);

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var messages = Enumerable.Range(0, Count).Select(i => new Msg
        {
            Time = t0.AddMilliseconds(i),
            Level = i % 5,
            User = "user" + (i % 10),
            Text = $"GET /api/items/{i % 1000} status {(i % 17 == 0 ? 500 : 200)} took {i * 7 % 250} ms trace {unchecked((uint)i * 2654435761u):x8}",
        }).ToArray();
        lastClosedTime = messages[messages.Length - 1].Time;
        using (var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry(schema)))
        {
            ids = writer.AppendMany(messages).ToArray();
            writer.RolloverAsync().Wait();
            writer.Append(new Msg { Time = lastClosedTime.AddMilliseconds(1), Level = 0, User = "user0", Text = "active" });
        }

        string indexFile = Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(1)).Single();
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        segmentData = File.ReadAllBytes(segmentFile);
        recordStarts = ReadRecordStarts(indexFile);
        compressOutput = new MemoryStream(segmentData.Length);
        if (BlockSize > 0)
        {
            string compressedFile = LogCompressedSegment.CompressSegment(indexFile, Compression, BlockSize);
            long compressedLength = new FileInfo(compressedFile).Length;
            Console.WriteLine($"// Compression {Codec} BlockSize={BlockSize}: {segmentData.Length} -> {compressedLength} bytes ({(double)compressedLength / segmentData.Length:P1})");
        }
        reader = new LogReader(directory, CreateRegistry(schema));
    }

    private static long[] ReadRecordStarts(string indexFile)
    {
        var bytes = File.ReadAllBytes(indexFile);
        using var stream = new MemoryStream(bytes);
        var header = LogIndexFileHeader.Read(stream);
        int headerSize = (int)stream.Position;
        int recordSize = header.Schema.RecordSize;
        var starts = new long[(bytes.Length - headerSize) / recordSize];
        for (int i = 0; i < starts.Length; i++) starts[i] = (long)LogIndexRecordCodec.ReadPosition(header.Schema, bytes, headerSize + i * recordSize);
        return starts;
    }

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level).Flag("error", m => m.Level > 3));
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    /// <summary>All entries with payloads (sequential decompression of all blocks), per entry.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> QueryAll() => (await reader.QueryAsync<Msg>(new LogQuery())).Count;

    /// <summary>Newest 100 entries of the closed segment, per call.</summary>
    [Benchmark]
    public async Task<int> Latest100() => (await reader.QueryAsync<Msg>(new LogQuery { Reverse = true, Limit = 100, To = lastClosedTime })).Count;

    /// <summary>Point read at scattered positions: decompresses one block per call.</summary>
    [Benchmark]
    public async Task<bool> TryReadRandom()
    {
        var id = ids[nextRandom];
        nextRandom = (nextRandom + 7919) % ids.Length;
        return (await reader.TryReadAsync<Msg>(id)).found;
    }

    /// <summary>Point reads of consecutive entries: mostly served from the cached block.</summary>
    [Benchmark]
    public async Task<bool> TryReadSequential()
    {
        var id = ids[nextSequential];
        nextSequential = (nextSequential + 1) % ids.Length;
        return (await reader.TryReadAsync<Msg>(id)).found;
    }

    /// <summary>Compression of the whole segment in memory (CPU only), per call; 0 for <see cref="BlockSize"/> 0.</summary>
    [Benchmark]
    public long Compress()
    {
        if (BlockSize == 0) return 0;
        compressOutput.SetLength(0);
        var footer = LogCompressedSegment.Compress(new MemoryStream(segmentData, false), segmentData.Length, recordStarts, compressOutput, Compression, BlockSize);
        return footer.UncompressedLength;
    }
}

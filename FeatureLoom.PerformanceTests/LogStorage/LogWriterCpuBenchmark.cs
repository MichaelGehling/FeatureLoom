using BenchmarkDotNet.Attributes;
using FeatureLoom.Collections;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Linq;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// CPU-only replica of the per-entry work in LogWriter (no file IO), with the same schema and payloads as <see cref="LogWriterAppendBenchmark"/>.
/// </summary>
/// <remarks>
/// Kept separate from <see cref="LogWriterAppendBenchmark"/>: its per-iteration file setup inflated these short CPU measurements
/// (CpuFraming measured ~2x the sum of its parts there). Uses the public framing overloads without the writer's internal
/// source encoding cache. Batch benchmarks report per entry; the part benchmarks process a single prepared entry.
/// </remarks>
[MemoryDiagnoser]
public class LogWriterCpuBenchmark
{
    private const int Count = 1000;
    private string directory;
    private LogWriterAppendBenchmark.Msg[] messages;
    private LogPayloadTypeRegistry registry;
    private LogIndexSchema schema;
    private LogEntryMetadata metadata;
    private ulong[] fieldValues;
    private byte[] indexBuffer;
    private readonly byte[] recordBuffer = new byte[4096];
    private readonly MemoryStream payloadStream = new MemoryStream();
    private LogIndexFileHeader header;

    // Prepared single entry (messages[1]) for the part benchmarks.
    private LogEntryMetadata preparedMetadata;
    private ByteSegment preparedPayload;
    private DateTime preparedTimestamp;

    [Params(LogHeaderMode.Minimal, LogHeaderMode.Full, LogHeaderMode.FullReadable)]
    public LogHeaderMode HeaderMode { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var t0 = DateTime.UtcNow;
        messages = Enumerable.Range(0, Count).Select(i => new LogWriterAppendBenchmark.Msg { Time = t0, Level = i % 5, User = "user" + (i % 10) }).ToArray();

        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogWriterCpuBenchmark", Guid.NewGuid().ToString("N"));
        bool fullHeader = HeaderMode != LogHeaderMode.Minimal;
        schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: fullHeader
                ? new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("user", LogFieldKind.Hash, 4) }
                : new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            typeIdSize: 1,
            headerMode: HeaderMode);
        registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = new LogPayloadType<LogWriterAppendBenchmark.Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level).Flag("error", m => m.Level > 3);
        if (fullHeader) type.Field("user", m => m.User);
        registry.Register(type);

        metadata = new LogEntryMetadata(schema);
        fieldValues = new ulong[schema.Fields.Count];
        indexBuffer = new byte[schema.RecordSize];
        header = new LogIndexFileHeader(schema, 1, t0, false);

        preparedMetadata = new LogEntryMetadata(schema);
        type.Extract(messages[1], t0, preparedMetadata);
        var preparedStream = new MemoryStream();
        type.Codec.Encode(messages[1], preparedStream);
        preparedPayload = new ByteSegment(preparedStream.ToArray());
        preparedTimestamp = preparedMetadata.Timestamp.ToUniversalTime();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
    }

    /// <summary>Same CPU work as a LogWriter batch (type and clock resolved once, then per entry: extract, encode, hash, index, framing).</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int CpuOnly()
    {
        var payloadType = registry.GetOrRegister<LogWriterAppendBenchmark.Msg>();
        DateTime now = DateTime.UtcNow;
        int total = 0;
        for (int n = 0; n < messages.Length; n++)
        {
            var payload = messages[n];
            metadata.Clear();
            payloadType.Extract(payload, now, metadata);
            payloadStream.SetLength(0);
            payloadType.Codec.Encode(payload, payloadStream);
            var payloadSegment = new ByteSegment(payloadStream.GetBuffer(), 0, (int)payloadStream.Length);
            total += WriteRecord(metadata, payloadSegment, metadata.Timestamp.ToUniversalTime(), (ulong)total);
        }
        return total;
    }

    /// <summary>CpuOnly part: payload JSON encoding.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public long CpuEncode()
    {
        var codec = registry.GetOrRegister<LogWriterAppendBenchmark.Msg>().Codec;
        long total = 0;
        for (int n = 0; n < messages.Length; n++)
        {
            payloadStream.SetLength(0);
            codec.Encode(messages[n], payloadStream);
            total += payloadStream.Length;
        }
        return total;
    }

    /// <summary>CpuOnly part: metadata extraction (timestamp, fields, flags).</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public ulong CpuExtract()
    {
        var payloadType = registry.GetOrRegister<LogWriterAppendBenchmark.Msg>();
        DateTime now = DateTime.UtcNow;
        ulong total = 0;
        for (int n = 0; n < messages.Length; n++)
        {
            metadata.Clear();
            payloadType.Extract(messages[n], now, metadata);
            total += metadata.Flags;
        }
        return total;
    }

    /// <summary>CpuOnly part: field values (incl. hashes), index record and record framing (incl. CRC) of a prepared entry.</summary>
    [Benchmark]
    public int CpuFraming() => WriteRecord(preparedMetadata, preparedPayload, preparedTimestamp, 12345);

    /// <summary>CpuFraming part: field values (hash fields are computed from their source).</summary>
    [Benchmark]
    public void PartFieldValues() => ComputeFieldValues(preparedMetadata);

    /// <summary>CpuFraming part: timestamp to index time offset.</summary>
    [Benchmark]
    public uint PartTimeOffset() => header.ToTimeOffset(preparedTimestamp);

    /// <summary>CpuFraming part: index record.</summary>
    [Benchmark]
    public void PartIndexRecord() => LogIndexRecordCodec.Write(schema, indexBuffer, 0, 1000, 12345, preparedMetadata.Flags, preparedMetadata.TypeId, fieldValues);

    /// <summary>CpuFraming part: record header, meta and CRC.</summary>
    [Benchmark]
    public int PartRecordFraming() => LogBinaryRecordFraming.Write(schema, recordBuffer, 0, preparedMetadata, preparedPayload);

    private int WriteRecord(LogEntryMetadata entry, ByteSegment payload, DateTime timestamp, ulong position)
    {
        ComputeFieldValues(entry);
        LogIndexRecordCodec.Write(schema, indexBuffer, 0, header.ToTimeOffset(timestamp), position, entry.Flags, entry.TypeId, fieldValues);
        return LogBinaryRecordFraming.Write(schema, recordBuffer, 0, entry, payload);
    }

    private void ComputeFieldValues(LogEntryMetadata entry)
    {
        for (int i = 0; i < fieldValues.Length; i++)
        {
            var field = schema.Fields[i];
            fieldValues[i] = field.Kind == LogFieldKind.Hash ? LogFieldHash.Compute(entry.GetSource(i), field.MaxValue) : entry.GetValue(i);
        }
    }
}

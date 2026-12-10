using BenchmarkDotNet.Attributes;
using FeatureLoom.Collections;
using FeatureLoom.LogStorage;
using System;
using System.IO;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// CPU-only parts of the per-entry work in LogReader queries (no file IO), with the same schema and payload as <see cref="LogReaderQueryBenchmark"/>.
/// Each benchmark processes a single prepared entry.
/// </summary>
[MemoryDiagnoser]
public class LogReaderCpuBenchmark
{
    private LogIndexSchema schema;
    private LogIndexFileHeader header;
    private ILogEntryCodec<LogWriterAppendBenchmark.Msg> codec;
    private ByteSegment payload;
    private readonly byte[] recordBuffer = new byte[4096];
    private int recordLength;
    private byte[] indexRecords;
    private string[] sourceBuffer;

    [Params(LogHeaderMode.Minimal, LogHeaderMode.Full, LogHeaderMode.FullReadable)]
    public LogHeaderMode HeaderMode { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        bool fullHeader = HeaderMode != LogHeaderMode.Minimal;
        schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: fullHeader
                ? new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("user", LogFieldKind.Hash, 4) }
                : new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            typeIdSize: 1,
            headerMode: HeaderMode);
        // A non-existing folder yields an empty type map; nothing is written.
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(Path.Combine(Path.GetTempPath(), "FeatureLoomLogReaderCpuBenchmark", Guid.NewGuid().ToString("N"))));
        var type = new LogPayloadType<LogWriterAppendBenchmark.Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level).Flag("error", m => m.Level > 3);
        if (fullHeader) type.Field("user", m => m.User);
        registry.Register(type);
        codec = type.Codec;

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var msg = new LogWriterAppendBenchmark.Msg { Time = t0.AddMilliseconds(1), Level = 1, User = "user1" };
        var metadata = new LogEntryMetadata(schema);
        type.Extract(msg, t0, metadata);
        var stream = new MemoryStream();
        codec.Encode(msg, stream);
        payload = new ByteSegment(stream.ToArray());
        recordLength = LogBinaryRecordFraming.Write(schema, recordBuffer, 0, metadata, payload);

        header = new LogIndexFileHeader(schema, 1, t0, false);
        indexRecords = new byte[2 * schema.RecordSize];
        var fieldValues = new ulong[schema.Fields.Count];
        LogIndexRecordCodec.Write(schema, indexRecords, 0, header.ToTimeOffset(msg.Time), 1000, metadata.Flags, metadata.TypeId, fieldValues);
        LogIndexRecordCodec.Write(schema, indexRecords, schema.RecordSize, header.ToTimeOffset(msg.Time), 1000 + (ulong)recordLength, metadata.Flags, metadata.TypeId, fieldValues);
        sourceBuffer = new string[schema.Fields.Count];
    }

    /// <summary>Payload JSON decoding.</summary>
    [Benchmark]
    public int Decode() => codec.TryDecode(payload, out var msg) ? msg.Level : -1;

    /// <summary>Record framing: prefix, CRC check and meta (without source strings).</summary>
    [Benchmark]
    public int FramingRead()
    {
        var record = new LogRecord();
        LogBinaryRecordFraming.TryRead(schema, recordBuffer, 0, recordLength, ref record);
        return record.Payload.Count;
    }

    /// <summary>Record framing including source strings (as used for source verification).</summary>
    [Benchmark]
    public int FramingReadSources()
    {
        var record = new LogRecord { FieldSources = sourceBuffer };
        LogBinaryRecordFraming.TryRead(schema, recordBuffer, 0, recordLength, ref record);
        return record.Payload.Count;
    }

    /// <summary>Index record access per entry: filter values, info and record bounds.</summary>
    [Benchmark]
    public long IndexAccess()
    {
        ulong flags = LogIndexRecordCodec.ReadFlags(schema, indexRecords, 0);
        ushort typeId = LogIndexRecordCodec.ReadTypeId(schema, indexRecords, 0);
        ulong field = LogIndexRecordCodec.ReadField(schema, indexRecords, 0, 0);
        var timestamp = header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(indexRecords, 0));
        ulong position = LogIndexRecordCodec.ReadPosition(schema, indexRecords, 0);
        ulong end = LogIndexRecordCodec.ReadPosition(schema, indexRecords, schema.RecordSize);
        return (long)(flags + typeId + field + end - position) + timestamp.Ticks;
    }
}

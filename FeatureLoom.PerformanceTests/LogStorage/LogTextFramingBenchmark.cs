using BenchmarkDotNet.Attributes;
using FeatureLoom.Collections;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// <see cref="LogRecordFraming.Text"/> compared to <see cref="LogRecordFraming.Binary"/>, with the schema and payloads of
/// <see cref="LogWriterAppendBenchmark"/>. The setup prints the size of the written segment file.
/// </summary>
[MemoryDiagnoser]
public class LogTextFramingBenchmark
{
    private const int Count = 10_000;
    private const int AppendInvocations = 16;
    private string root;
    private LogWriterAppendBenchmark.Msg[] messages;
    private LogIndexSchema schema;
    private LogReader reader;
    private LogWriter writer;
    private LogEntryMetadata metadata;
    private ByteSegment payload;
    private readonly byte[] writeBuffer = new byte[4096];
    private readonly byte[] readBuffer = new byte[4096];
    private int recordLength;

    [Params(LogHeaderMode.Minimal, LogHeaderMode.Full)]
    public LogHeaderMode HeaderMode { get; set; }

    [Params(LogRecordFraming.Binary, LogRecordFraming.Text)]
    public LogRecordFraming Framing { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        root = Path.Combine(Path.GetTempPath(), "FeatureLoomLogTextFramingBenchmark", Guid.NewGuid().ToString("N"));
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        messages = Enumerable.Range(0, Count).Select(i => new LogWriterAppendBenchmark.Msg { Time = t0.AddMilliseconds(i), Level = i % 5, User = "user" + (i % 10) }).ToArray();
        schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: HeaderMode == LogHeaderMode.Full
                ? new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("user", LogFieldKind.Hash, 4) }
                : new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            headerMode: HeaderMode,
            framing: Framing,
            typeIdSize: 1);

        string directory = Path.Combine(root, "read");
        using (var log = CreateWriter(directory)) log.AppendMany(messages);
        long size = Directory.GetFiles(directory, "*.log").Sum(f => new FileInfo(f).Length);
        Console.WriteLine($"// Segment size {HeaderMode} {Framing}: {(double)size / Count:F1} bytes per entry");
        reader = new LogReader(directory, CreateRegistry(directory, out var type));

        metadata = new LogEntryMetadata(schema);
        type.Extract(messages[1], t0, metadata);
        var stream = new MemoryStream();
        type.Codec.Encode(messages[1], stream);
        payload = new ByteSegment(stream.ToArray());
        recordLength = Write(readBuffer);
    }

    private LogPayloadTypeRegistry CreateRegistry(string directory, out LogPayloadType<LogWriterAppendBenchmark.Msg> type)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        type = new LogPayloadType<LogWriterAppendBenchmark.Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level).Flag("error", m => m.Level > 3);
        if (HeaderMode == LogHeaderMode.Full) type.Field("user", m => m.User);
        registry.Register(type);
        return registry;
    }

    private LogWriter CreateWriter(string directory) => new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry(directory, out _));

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        reader.Dispose();
        try { Directory.Delete(root, true); } catch { }
    }

    // A fresh log per iteration keeps the written data bounded.
    [IterationSetup(Target = nameof(AppendMany))]
    public void CreateLog() => writer = CreateWriter(Path.Combine(root, Guid.NewGuid().ToString("N")));

    [IterationCleanup(Target = nameof(AppendMany))]
    public void CloseLog() => writer.Dispose();

    /// <summary>Append in batches, per entry.</summary>
    [Benchmark(OperationsPerInvoke = Count * AppendInvocations)]
    public void AppendMany()
    {
        for (int i = 0; i < AppendInvocations; i++) writer.AppendMany(messages);
    }

    /// <summary>All entries with payloads, per entry.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> QueryAll() => (await reader.QueryAsync<LogWriterAppendBenchmark.Msg>(new LogQuery())).Count;

    /// <summary>Record framing of one prepared entry.</summary>
    [Benchmark]
    public int FramingWrite() => Write(writeBuffer);

    /// <summary>Record framing: prefix, checksum and metadata without fields.</summary>
    [Benchmark]
    public int FramingRead()
    {
        var record = new LogRecord();
        if (Framing == LogRecordFraming.Text) LogTextRecordFraming.TryRead(schema, readBuffer, 0, recordLength, ref record);
        else LogBinaryRecordFraming.TryRead(schema, readBuffer, 0, recordLength, ref record);
        return record.Payload.Count;
    }

    private int Write(byte[] buffer) => Framing == LogRecordFraming.Text
        ? LogTextRecordFraming.Write(schema, buffer, 0, metadata, payload)
        : LogBinaryRecordFraming.Write(schema, buffer, 0, metadata, payload);
}

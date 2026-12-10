using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>Append throughput of LogWriter: single sync appends, AppendMany batches and async group commit. CPU-only parts: <see cref="LogWriterCpuBenchmark"/>.</summary>
[MemoryDiagnoser]
[InvocationCount(128)]
public class LogWriterAppendBenchmark
{
    public class Msg
    {
        public DateTime Time { get; set; }
        public int Level { get; set; }
        public string User { get; set; }
    }

    private const int Count = 1000;
    private string directory;
    private LogWriter writer;
    private LogWriterSink<Msg> sink;
    private Msg[] messages;
    private Msg[] messagesRepeatedSource;

    [Params(LogHeaderMode.Minimal, LogHeaderMode.Full, LogHeaderMode.FullReadable)]
    public LogHeaderMode HeaderMode { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        var t0 = DateTime.UtcNow;
        messages = Enumerable.Range(0, Count).Select(i => new Msg { Time = t0, Level = i % 5, User = "user" + (i % 10) }).ToArray();
        // The writer caches the encoding of the last source per field (by reference), so only consecutive equal instances hit.
        string user = "user";
        messagesRepeatedSource = Enumerable.Range(0, Count).Select(i => new Msg { Time = t0, Level = i % 5, User = user }).ToArray();
    }

    // A fresh log per iteration keeps the written data bounded (InvocationCount * Count entries, ~10 MB).
    // Appending to a single log for the whole run lets it grow to many GB and saturates the disk.
    [IterationSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogWriterBenchmark", Guid.NewGuid().ToString("N"));
        bool fullHeader = HeaderMode == LogHeaderMode.Full || HeaderMode == LogHeaderMode.FullReadable;
        var schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: fullHeader
                ? new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("user", LogFieldKind.Hash, 4) }
                : new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            typeIdSize: 1,
            headerMode: HeaderMode);
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = new LogPayloadType<Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level).Flag("error", m => m.Level > 3);
        if (fullHeader) type.Field("user", m => m.User);
        registry.Register(type);
        writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, registry);
        sink = new LogWriterSink<Msg>(writer);
    }

    [IterationCleanup]
    public void Cleanup()
    {
        writer.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public void Append()
    {
        for (int i = 0; i < messages.Length; i++) writer.Append(messages[i]);
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public void AppendMany() => writer.AppendMany(messages);

    /// <summary>AppendMany with one shared source instance for all entries (source encoding cache hit path; differs from AppendMany only with HeaderMode.Full).</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public void AppendManyRepeatedSource() => writer.AppendMany(messagesRepeatedSource);

    [Benchmark(OperationsPerInvoke = Count)]
    public Task AppendManyAsync() => writer.AppendManyAsync(messages);

    [Benchmark(OperationsPerInvoke = Count)]
    public async Task AppendAsync()
    {
        var tasks = new Task<LogEntryId>[messages.Length];
        for (int i = 0; i < messages.Length; i++) tasks[i] = writer.AppendAsync(messages[i]);
        await Task.WhenAll(tasks);
    }

    /// <summary>Synchronous MessageFlow posts (fire-and-forget group commit), then waits until all are written (same durability as the other async benchmarks).</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public Task SinkPost()
    {
        int last = messages.Length - 1;
        for (int i = 0; i < last; i++) sink.Post(messages[i]);
        // The queue writes in order, so awaiting the last post waits for all (without the forced disk flush of FlushAsync).
        return sink.PostAsync(messages[last]);
    }
}

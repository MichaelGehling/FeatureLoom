using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Query and point-read throughput of LogReader on a log with <see cref="Count"/> entries (same payload and schema as <see cref="LogWriterAppendBenchmark"/>).
/// Results are per returned entry, except <see cref="Latest100"/>, <see cref="Latest1"/> and <see cref="TryRead"/> (per call).
/// </summary>
/// <remarks>
/// The files are written once per parameter set, so repeated queries read from the OS file cache.
/// <see cref="QuerySource"/> needs a Hash field, which requires a full header; with <see cref="LogHeaderMode.Minimal"/> it returns immediately.
/// CPU-only parts (decode, framing, index access) are measured in <see cref="LogReaderCpuBenchmark"/>.
/// </remarks>
[MemoryDiagnoser]
public class LogReaderQueryBenchmark
{
    private const int Count = 10_000;
    private string directory;
    private LogReader reader;
    private LogEntryId[] ids;
    private int nextId;

    [Params(LogHeaderMode.Minimal, LogHeaderMode.Full, LogHeaderMode.FullReadable)]
    public LogHeaderMode HeaderMode { get; set; }

    private bool FullHeader => HeaderMode != LogHeaderMode.Minimal;

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogReaderBenchmark", Guid.NewGuid().ToString("N"));
        var schema = new LogIndexSchema(
            flagNames: new[] { "error" },
            fields: FullHeader
                ? new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("user", LogFieldKind.Hash, 4) }
                : new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
            typeIdSize: 1,
            headerMode: HeaderMode);

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var messages = Enumerable.Range(0, Count).Select(i => new LogWriterAppendBenchmark.Msg { Time = t0.AddMilliseconds(i), Level = i % 5, User = "user" + (i % 10) }).ToArray();
        using (var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry(schema)))
        {
            ids = writer.AppendMany(messages).ToArray();
        }
        reader = new LogReader(directory, CreateRegistry(schema));
    }

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = new LogPayloadType<LogWriterAppendBenchmark.Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level).Flag("error", m => m.Level > 3);
        if (FullHeader) type.Field("user", m => m.User);
        registry.Register(type);
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    /// <summary>All entries with payloads.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> QueryAll() => (await reader.QueryAsync<LogWriterAppendBenchmark.Msg>(new LogQuery())).Count;

    /// <summary>All entries with payloads, streamed: like <see cref="QueryAll"/> without building the result list.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> StreamAll()
    {
        int n = 0;
        await foreach (var _ in reader.QueryStreamAsync<LogWriterAppendBenchmark.Msg>(new LogQuery())) n++;
        return n;
    }

    /// <summary>All entries, index metadata only.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> QueryInfoAll() => (await reader.QueryInfoAsync(new LogQuery())).Count;

    /// <summary>Count of all entries (index only).</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public Task<long> CountAll() => reader.CountAsync(new LogQuery());

    /// <summary>Raw field filter, every 5th entry matches (per matching entry).</summary>
    [Benchmark(OperationsPerInvoke = Count / 5)]
    public async Task<int> QueryField()
    {
        var query = new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) } };
        return (await reader.QueryAsync<LogWriterAppendBenchmark.Msg>(query)).Count;
    }

    /// <summary>Hash source filter incl. source verification, every 10th entry matches (per matching entry).</summary>
    [Benchmark(OperationsPerInvoke = Count / 10)]
    public async Task<int> QuerySource()
    {
        if (!FullHeader) return 0;
        var query = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(1, "user3") } };
        return (await reader.QueryAsync<LogWriterAppendBenchmark.Msg>(query)).Count;
    }

    /// <summary>Newest 100 entries (typical "tail" view), per call.</summary>
    [Benchmark]
    public async Task<int> Latest100() => (await reader.QueryAsync<LogWriterAppendBenchmark.Msg>(new LogQuery { Reverse = true, Limit = 100 })).Count;

    /// <summary>Newest entry, per call: shows the fixed cost of a query (segment list, handle, index length, reads).</summary>
    [Benchmark]
    public async Task<int> Latest1() => (await reader.QueryAsync<LogWriterAppendBenchmark.Msg>(new LogQuery { Reverse = true, Limit = 1 })).Count;

    /// <summary>Point read by id, per call.</summary>
    [Benchmark]
    public async Task<bool> TryRead()
    {
        var id = ids[nextId];
        nextId = (nextId + 7919) % ids.Length;
        return (await reader.TryReadAsync<LogWriterAppendBenchmark.Msg>(id)).found;
    }
}

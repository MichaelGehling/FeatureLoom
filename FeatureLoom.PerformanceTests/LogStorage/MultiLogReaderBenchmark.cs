using BenchmarkDotNet.Attributes;
using FeatureLoom.LogStorage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Merge cost of <see cref="MultiLogReader"/>: <see cref="Count"/> entries (payload of <see cref="LogWriterAppendBenchmark"/>) spread over
/// <see cref="LogCount"/> logs. Results are per returned entry, except <see cref="Latest100"/> and <see cref="Latest100Batch"/> (per call).
/// </summary>
/// <remarks>
/// <see cref="Separate"/> reads the same logs one after the other without merging, so the difference to <see cref="Stream"/> is the merge.
/// The files are written once per parameter set and read from the OS file cache.
/// </remarks>
[MemoryDiagnoser]
public class MultiLogReaderBenchmark
{
    private const int Count = 32_000;
    private string directory;
    private LogReader[] readers;
    private MultiLogReader multiReader;

    /// <summary>Distribution of the entries over the logs.</summary>
    public enum Spread
    {
        /// <summary>Round robin: the source changes with every entry.</summary>
        Even,
        /// <summary>90 % of the entries are in the first log.</summary>
        OneBusy
    }

    [Params(2, 8, 32)]
    public int LogCount { get; set; }

    [Params(Spread.Even, Spread.OneBusy)]
    public Spread Distribution { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "FeatureLoomMultiLogBenchmark", Guid.NewGuid().ToString("N"));
        var schema = new LogIndexSchema(fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) }, typeIdSize: 1);
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var messages = new List<LogWriterAppendBenchmark.Msg>[LogCount];
        for (int i = 0; i < LogCount; i++) messages[i] = new List<LogWriterAppendBenchmark.Msg>();
        for (int i = 0; i < Count; i++)
        {
            int log = Distribution == Spread.Even ? i % LogCount : i % 10 != 0 ? 0 : 1 + i / 10 % (LogCount - 1);
            messages[log].Add(new LogWriterAppendBenchmark.Msg { Time = t0.AddMilliseconds(i), Level = i % 5, User = "user" + (i % 10) });
        }
        readers = new LogReader[LogCount];
        for (int i = 0; i < LogCount; i++)
        {
            string logDirectory = Path.Combine(directory, "log" + i);
            using (var writer = new LogWriter(new LogStorageOptions { Directory = logDirectory, Schema = schema }, CreateRegistry(schema, logDirectory)))
            {
                writer.AppendMany(messages[i]);
            }
            readers[i] = new LogReader(logDirectory, CreateRegistry(schema, logDirectory));
        }
        multiReader = new MultiLogReader(readers);
        int streamed = Stream().GetAwaiter().GetResult();
        int batched = Batches().GetAwaiter().GetResult();
        if (streamed != Count || batched != Count) throw new InvalidOperationException($"Expected {Count} entries, got {streamed} (stream) and {batched} (batches).");
    }

    private static LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema, string directory)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<LogWriterAppendBenchmark.Msg>(name: "msg").Timestamp(m => m.Time).Field("level", m => (ulong)m.Level));
        return registry;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (var reader in readers) reader.Dispose();
        try { Directory.Delete(directory, true); } catch { }
    }

    /// <summary>All entries, log by log without merging.</summary>
    [Benchmark(Baseline = true, OperationsPerInvoke = Count)]
    public async Task<int> Separate()
    {
        int n = 0;
        foreach (var reader in readers)
        {
            await foreach (var _ in reader.QueryStreamAsync<LogWriterAppendBenchmark.Msg>(new LogQuery())) n++;
        }
        return n;
    }

    /// <summary>All entries merged, streamed.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> Stream()
    {
        int n = 0;
        await foreach (var _ in multiReader.QueryStreamAsync<LogWriterAppendBenchmark.Msg>(new LogQuery())) n++;
        return n;
    }

    /// <summary>All entries merged, in batches of the default size (1000).</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public async Task<int> Batches()
    {
        int n = 0;
        var query = new LogQuery();
        IReadOnlyList<LogEntryId> continuation = null;
        while (true)
        {
            var batch = await multiReader.ReadBatchAsync<LogWriterAppendBenchmark.Msg>(query, continuation);
            n += batch.Entries.Count;
            if (!batch.HasMore) return n;
            continuation = batch.Continuation;
        }
    }

    /// <summary>Newest 100 entries of all logs (typical "tail" view), per call.</summary>
    [Benchmark]
    public async Task<int> Latest100() => (await multiReader.QueryAsync<LogWriterAppendBenchmark.Msg>(new LogQuery { Reverse = true, Limit = 100 })).Count;

    /// <summary>Like <see cref="Latest100"/> as a batch that can be continued, per call.</summary>
    [Benchmark]
    public async Task<int> Latest100Batch() => (await multiReader.ReadBatchAsync<LogWriterAppendBenchmark.Msg>(new LogQuery { Reverse = true, Limit = 100 })).Entries.Count;
}

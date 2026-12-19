using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Single writer process, reader in another process (this one): the reader must see every entry exactly once,
// never a torn one, and resolve payload types the writer registers after the reader was created.
public class LogStorageMultiProcessTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogMultiProcessTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    [Fact]
    public async Task ReaderProcess_FollowsWriterProcess()
    {
        const int count = 3000;
        using var child = new ChildProcess(LogStorageTestProcess.WriterScenario, directory, count.ToString());
        await child.WaitForLine("ready");

        // The child holds the log: a second writer is rejected, whichever process it is in.
        var schema = LogStorageTestProcess.CreateSchema();
        Assert.Throws<InvalidOperationException>(() => new LogWriter(LogStorageTestProcess.CreateOptions(directory, schema), new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory))));

        // Registered before the writer persisted any type: "late" gets local id 1 here, the writer assigns 1 to "note" and 2 to "late".
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<LogStorageTestProcess.Event>(name: "event"));
        registry.Register(new LogPayloadType<LogStorageTestProcess.Late>(name: "late"));
        using var storage = new LogReader(directory, registry)
        {
            SegmentListRefreshInterval = TimeSpan.FromMilliseconds(20),
            ExternalWritePollInterval = TimeSpan.FromMilliseconds(10),
        };
        var events = Follow<LogStorageTestProcess.Event>(storage);
        var lates = Follow<LogStorageTestProcess.Late>(storage);
        // Not registered here at all: resolved implicitly once the writer persisted it.
        var notes = Follow<LogStorageTestProcess.Note>(storage);

        child.WriteLine("start");
        var done = (await child.WaitForLine("done")).Split(' ');
        int eventCount = int.Parse(done[1]), lateCount = int.Parse(done[2]), noteCount = int.Parse(done[3]);
        Assert.Equal(count, eventCount);

        await WaitUntil(() => events.sink.Count >= eventCount && lates.sink.Count >= lateCount && notes.sink.Count >= noteCount, child,
            () => $"events {Describe(events.sink.Snapshot().Select(e => e.Number), eventCount)}, lates {Describe(lates.sink.Snapshot().Select(e => e.Number), lateCount)}, notes {Describe(notes.sink.Snapshot().Select(e => int.Parse(e.Text)), noteCount)}; fresh query: events {storage.QueryAsync<LogStorageTestProcess.Event>(new LogQuery()).Result.Count}, lates {storage.QueryAsync<LogStorageTestProcess.Late>(new LogQuery()).Result.Count}, notes {storage.QueryAsync<LogStorageTestProcess.Note>(new LogQuery()).Result.Count}");
        child.WriteLine("exit");
        await child.WaitForExit();
        foreach (var follower in new (CancellationTokenSource cts, Task run)[] { (events.cts, events.run), (lates.cts, lates.run), (notes.cts, notes.run) })
        {
            follower.cts.Cancel();
            await follower.run;
        }

        Assert.Equal(Enumerable.Range(0, eventCount), events.sink.Snapshot().Select(e => e.Number));
        Assert.Equal(Enumerable.Range(0, lateCount), lates.sink.Snapshot().Select(e => e.Number));
        Assert.Equal(Enumerable.Range(0, noteCount), notes.sink.Snapshot().Select(e => int.Parse(e.Text)));
        Assert.True(lateCount > 0 && noteCount > 0);
        // Ids are resolved from the persisted map, and the registry learned the persisted ids of types it didn't know.
        Assert.True(registry.TypeMap.TryGetId(TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(LogStorageTestProcess.Note)), out _));

        // The lock is released with the writer: now this process can write.
        using (new LogWriter(LogStorageTestProcess.CreateOptions(directory, schema), LogStorageTestProcess.CreateRegistry(directory, schema))) { }
    }

    private static (CountingSink<T> sink, CancellationTokenSource cts, Task run) Follow<T>(LogReader storage)
    {
        var sink = new CountingSink<T>();
        var reader = new MessageLogReader<T>(storage, batchSize: 64);
        reader.ConnectTo(sink);
        var cts = new CancellationTokenSource();
        return (sink, cts, reader.Run(cts.Token));
    }

    private static async Task WaitUntil(Func<bool> condition, ChildProcess child, Func<string> details)
    {
        var start = DateTime.UtcNow;
        while (!condition())
        {
            if ((DateTime.UtcNow - start).TotalSeconds > 30) Assert.Fail($"Reader did not receive all entries: {details()}\n{child.Output}");
            await Task.Delay(10);
        }
    }

    private static string Describe(IEnumerable<int> received, int expected)
    {
        var list = received.ToList();
        var missing = Enumerable.Range(0, expected).Except(list).Take(10);
        return $"{list.Count}/{expected} (missing: {string.Join(",", missing)}; duplicates: {list.Count - list.Distinct().Count()})";
    }

    private sealed class CountingSink<T> : IMessageSink<T>
    {
        private readonly CollectingSink<T> inner = new CollectingSink<T>();
        private int count;

        public Type ConsumedMessageType => typeof(T);
        public int Count => Volatile.Read(ref count);
        public T[] Snapshot() => inner.Snapshot();

        public void Post<M>(in M message)
        {
            inner.Post(in message);
            Interlocked.Increment(ref count);
        }

        public void Post<M>(M message) => Post(in message);

        public Task PostAsync<M>(M message)
        {
            Post(in message);
            return Task.CompletedTask;
        }
    }

    // Runs a scenario of LogStorageTestProcess in a child process of the test executable and talks to it via stdin/stdout lines.
    private sealed class ChildProcess : IDisposable
    {
        private readonly Process process;
        private readonly List<string> lines = new List<string>();
        private readonly System.Text.StringBuilder error = new System.Text.StringBuilder();

        public ChildProcess(params string[] args)
        {
#if NETFRAMEWORK
            // See ServiceRegistryDeadlockTests: CodeBase points to the original output path, not the shadow copy.
            var exePath = new Uri(typeof(LogStorageMultiProcessTests).Assembly.CodeBase).LocalPath;
            var startInfo = new ProcessStartInfo(exePath, LogStorageTestProcess.Argument + " " + string.Join(" ", args.Select(a => "\"" + a + "\"")));
#else
            var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet");
            startInfo.ArgumentList.Add(typeof(LogStorageMultiProcessTests).Assembly.Location);
            startInfo.ArgumentList.Add(LogStorageTestProcess.Argument);
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);
#endif
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardInput = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (lines) lines.Add(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (error) error.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public string Output
        {
            get
            {
                lock (lines) lock (error) return string.Join("\n", lines) + "\n" + error;
            }
        }

        public void WriteLine(string line)
        {
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
        }

        public async Task<string> WaitForLine(string prefix)
        {
            var start = DateTime.UtcNow;
            while (true)
            {
                lock (lines)
                {
                    var line = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
                    if (line != null) return line;
                }
                if (process.HasExited || (DateTime.UtcNow - start).TotalSeconds > 30) Assert.Fail($"Child did not report '{prefix}'.\n{Output}");
                await Task.Delay(10);
            }
        }

        public async Task WaitForExit()
        {
            var start = DateTime.UtcNow;
            while (!process.HasExited)
            {
                if ((DateTime.UtcNow - start).TotalSeconds > 30) Assert.Fail("Child did not exit.\n" + Output);
                await Task.Delay(10);
            }
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"Child exited with {process.ExitCode}.\n{Output}");
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException)
            {
                // Exited meanwhile.
            }
            process.Dispose();
        }
    }
}

/// <summary>Scenarios run in a child process of the test executable (dispatched from its Main).</summary>
internal static class LogStorageTestProcess
{
    public const string Argument = "--log-storage-scenario";
    public const string WriterScenario = "writer";

    public class Event
    {
        public int Number { get; set; }
    }

    public class Late
    {
        public int Number { get; set; }
    }

    public class Note
    {
        public string Text { get; set; }
    }

    public static LogIndexSchema CreateSchema() => new LogIndexSchema(typeIdSize: 1);

    // Small segments: the reader has to follow many rollovers.
    public static LogStorageOptions CreateOptions(string directory, LogIndexSchema schema) =>
        new LogStorageOptions { Directory = directory, Schema = schema, Rotation = new LogRotationPolicy { MaxSegmentSize = 8 * 1024 } };

    public static LogPayloadTypeRegistry CreateRegistry(string directory, LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        if (!registry.TryGet<Event>(out _)) registry.Register(new LogPayloadType<Event>(name: "event"));
        return registry;
    }

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 4 && args[1] == WriterScenario) return RunWriter(args[2], int.Parse(args[3]));
            Console.Error.WriteLine("Unknown scenario: " + string.Join(" ", args));
            return 2;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static int RunWriter(string directory, int count)
    {
        var schema = CreateSchema();
        var registry = CreateRegistry(directory, schema);
        using (var writer = new LogWriter(CreateOptions(directory, schema), registry))
        {
            Console.WriteLine("ready");
            if (Console.ReadLine() != "start") return 3;

            int late = 0, notes = 0;
            int i = 0;
            while (i < count)
            {
                switch (i % 5)
                {
                    case 0:
                        int batch = Math.Min(7, count - i);
                        writer.AppendMany(Enumerable.Range(i, batch).Select(n => new Event { Number = n }).ToList());
                        i += batch;
                        break;
                    case 1:
                        writer.AppendAsync(new Event { Number = i++ }).GetAwaiter().GetResult();
                        break;
                    default:
                        writer.Append(new Event { Number = i++ });
                        break;
                }
                if (i % 50 < 7) writer.Append(new Note { Text = (notes++).ToString() });
                // "late" is registered (and persisted) by the writer only after the reader started.
                if (i > count / 2 && i % 10 < 7)
                {
                    if (late == 0) registry.Register(new LogPayloadType<Late>(name: "late"));
                    writer.Append(new Late { Number = late++ });
                }
                // Pauses let the reader catch up, so it also reads while entries and segments are being written.
                if (i % 100 < 7) Thread.Sleep(1);
            }
            Console.WriteLine($"done {count} {late} {notes}");
            if (Console.ReadLine() != "exit") return 4;
        }
        return 0;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using FeatureLoom.Serialization;
using FeatureLoom.Storages;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>
/// Runs the examples of the user guide (FeatureLoom.Core/LogStorage/README.md). Keep both in sync: the example code is copied verbatim
/// where possible, so changes of the API that break the guide are noticed here.
/// </summary>
public class LogStorageGuideTests : LogStorageTestBase
{
    public class MachineEvent
    {
        public DateTime Time { get; set; }
        public string Machine { get; set; }
        public int Level { get; set; }
        public string Text { get; set; }
    }

    public class Measurement
    {
        public string Sensor { get; set; }
        public double Value { get; set; }
    }

    private static LogIndexSchema CreateSchema() => new LogIndexSchema(
        flagNames: new[] { "error" },
        fields: new[]
        {
            new LogFieldDefinition("machine", LogFieldKind.Handle, 4),
            new LogFieldDefinition("level", LogFieldKind.Raw, 1)
        },
        typeIdSize: 1);

    private static LogPayloadTypeRegistry CreateTypes(LogIndexSchema schema, string directory)
    {
        var types = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        types.Register(new LogPayloadType<MachineEvent>(name: "MachineEvent")
            .Timestamp(e => e.Time)
            .Flag("error", e => e.Level >= 3)
            .Field("machine", e => e.Machine)
            .Field("level", e => (ulong)e.Level));
        return types;
    }

    private static MachineEvent CreateEvent(string machine, int level, string text, double hoursAgo = 0) =>
        new MachineEvent { Time = DateTime.UtcNow.AddHours(-hoursAgo), Machine = machine, Level = level, Text = text };

    [Fact]
    public async Task QuickStart()
    {
        var options = new LogStorageOptions { Directory = directory };
        var types = new LogPayloadTypeRegistry(options.Schema, LogPayloadTypeMap.Load(directory));

        using var writer = new LogWriter(options, types);
        writer.Append(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Level = 1, Text = "started" });

        using var reader = new LogReader(directory, types);
        var texts = new List<string>();
        foreach (var entry in await reader.QueryAsync<MachineEvent>(new LogQuery()))
        {
            texts.Add($"{entry.Info.Id} {entry.Info.Timestamp:O} {entry.Payload.Text}");
        }

        Assert.EndsWith(" started", Assert.Single(texts));
    }

    [Fact]
    public async Task Codecs_CanBeMixed()
    {
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        types.Register(new LogPayloadType<Measurement>(
            new SelectiveLogEntryCodec<Measurement>(new SelectiveSerializer<Measurement>(() => new Measurement())
                .Member(1, m => m.Sensor, (m, value) => m.Sensor = value)
                .Member(2, m => m.Value, (m, value) => m.Value = value)),
            name: "Measurement"));

        types.Register(new LogPayloadType<string>(
            encode: (text, stream) => { var data = Encoding.UTF8.GetBytes(text); stream.Write(data, 0, data.Length); },
            decode: data => data.ToString(),
            name: "Text"));

        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, types);
        writer.Append(new Measurement { Sensor = "t1", Value = 21.5 });
        writer.Append("größer");
        writer.Append(CreateEvent("press-1", 1, "started"));
        writer.Append(new List<int> { 1, 2, 3 });

        using var reader = new LogReader(directory, types);
        var measurement = Assert.Single(await reader.QueryAsync<Measurement>(new LogQuery())).Payload;
        Assert.Equal("t1", measurement.Sensor);
        Assert.Equal(21.5, measurement.Value);
        Assert.Equal("größer", Assert.Single(await reader.QueryAsync<string>(new LogQuery())).Payload);
        Assert.Equal("started", Assert.Single(await reader.QueryAsync<MachineEvent>(new LogQuery())).Payload.Text);
        // Not registered: stored as JSON.
        Assert.Equal(new[] { 1, 2, 3 }, Assert.Single(await reader.QueryAsync<List<int>>(new LogQuery())).Payload);
    }

    [Fact]
    public async Task WritingAndDeleting()
    {
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, types);
        var machineEvent = CreateEvent("press-1", 1, "x");
        var machineEvents = new[] { machineEvent, machineEvent };

        LogEntryId id = writer.Append(machineEvent);
        List<LogEntryId> ids = writer.AppendMany(machineEvents);
        LogEntryId asyncId = await writer.AppendAsync(machineEvent);
        List<LogEntryId> asyncIds = await writer.AppendManyAsync(machineEvents);
        writer.Enqueue(machineEvent);
        await writer.FlushAsync();

        using var reader = new LogReader(directory, types);
        Assert.Equal(7, await reader.CountAsync(new LogQuery()));

        bool deleted = await writer.TryDeleteAsync(id);
        int count = await writer.TryDeleteManyAsync(ids);

        Assert.True(deleted);
        Assert.Equal(2, count);
        var left = await reader.QueryAsync<MachineEvent>(new LogQuery());
        Assert.Equal(new[] { asyncId }.Concat(asyncIds), left.Take(3).Select(e => e.Info.Id));
        Assert.Equal(4, left.Count);
    }

    [Fact]
    public async Task Querying()
    {
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, types);
        writer.AppendMany(new[]
        {
            CreateEvent("press-1", 3, "old error", 5),
            CreateEvent("press-1", 3, "first error", 0.5),
            CreateEvent("press-2", 3, "other machine", 0.4),
            CreateEvent("press-1", 3, "second error", 0.3),
            CreateEvent("saw", 2, "warning", 0.2),
            CreateEvent("press-1", 1, "info", 0.1)
        });
        using var reader = new LogReader(directory, types);

        schema.TryGetFieldIndex("machine", out int machine);
        schema.TryGetFieldIndex("level", out int level);
        schema.TryGetFlagMask("error", out ulong error);

        var lastErrors = await reader.QueryAsync<MachineEvent>(new LogQuery
        {
            From = DateTime.UtcNow.AddHours(-1),
            RequiredFlags = error,
            FieldFilters = new[] { LogFieldFilter.SourceEquals(machine, "press-1") },
            Reverse = true,
            Limit = 100
        });

        var warnings = await reader.QueryInfoAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(level, 2, 3) } });
        long presses = await reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceMatches(machine, name => name.StartsWith("press")) } });

        var perMachine = await reader.CountByFieldAsync(machine, new LogQuery());
        var perHour = await reader.CountByTimeAsync(TimeSpan.FromHours(1), new LogQuery());

        Assert.Equal(new[] { "second error", "first error" }, lastErrors.Select(e => e.Payload.Text));
        Assert.Equal(5, warnings.Count);
        Assert.Equal(5, presses);
        Assert.Equal(4, perMachine.Single(c => c.Source == "press-1").Count);
        Assert.Equal(6, perHour.Sum(c => c.Count));
    }

    [Fact]
    public async Task Following()
    {
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, types);
        writer.Append(CreateEvent("press-1", 1, "stored"));
        using var reader = new LogReader(directory, types);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = stop.Token;
        var received = new List<string>();
        void Handle(LogEntry<MachineEvent> entry)
        {
            received.Add(entry.Payload.Text);
            if (entry.Payload.Text == "stored") writer.Append(CreateEvent("press-1", 1, "new"));
            else stop.Cancel();
        }

        async Task Follow()
        {
            LogEntryId? position = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                var batch = await reader.ReadBatchAsync<MachineEvent>(new LogQuery { Limit = 256 }, position, cancellationToken);
                foreach (var entry in batch.Entries) Handle(entry);
                position = batch.Continuation;
                if (!batch.HasMore) await reader.WaitForEntriesAsync(batch.Continuation, TimeSpan.FromSeconds(1), cancellationToken);
            }
        }

        try
        {
            await Follow();
        }
        catch (OperationCanceledException)
        {
        }
        Assert.Equal(new[] { "stored", "new" }, received);
    }

    [Fact]
    public async Task LatestValuePerKey()
    {
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        var options = new LogStorageOptions { Directory = directory, Schema = schema };
        options.KeyState = new LogKeyStatePolicy { KeyFields = { "machine" } };
        using var writer = new LogWriter(options, types);
        writer.AppendMany(new[]
        {
            CreateEvent("press-1", 1, "a", 30),
            CreateEvent("press-2", 1, "b", 29),
            CreateEvent("press-1", 1, "c", 0.5)
        });
        using var reader = new LogReader(directory, types);

        var current = await reader.QueryLatestAsync<MachineEvent>(new LogQuery());
        var yesterday = await reader.QueryLatestAsync<MachineEvent>(new LogQuery(), at: DateTime.UtcNow.AddDays(-1));
        var series = await reader.QuerySeriesAsync<MachineEvent>(new LogQuery { From = DateTime.UtcNow.AddHours(-1) });
        writer.DropKey(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Text = "removed" });
        var afterDrop = await reader.QueryLatestAsync<MachineEvent>(new LogQuery());

        Assert.Equal(new[] { "b", "c" }, current.Select(e => e.Payload.Text));
        Assert.Equal(new[] { "a", "b" }, yesterday.Select(e => e.Payload.Text));
        Assert.Equal(new[] { "a", "b", "c" }, series.Select(e => e.Payload.Text));
        Assert.Equal(new[] { "b" }, afterDrop.Select(e => e.Payload.Text));
    }

    [Fact]
    public async Task MaintenanceSnapshotAndArchive()
    {
        string archiveDirectory = Path.Combine(root, "archive");
        string backupDirectory = Path.Combine(root, "backup");
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        var options = new LogStorageOptions { Directory = directory, Schema = schema };

        options.Rotation.MaxSegmentSize = 64 * 1024 * 1024;
        options.Rotation.MaxSegmentAge = TimeSpan.FromDays(1);

        options.Maintenance.CompressAfter = TimeSpan.FromHours(1);

        options.Retention.MaxAge = TimeSpan.FromDays(30);
        options.Retention.MaxTotalSize = 10L * 1024 * 1024 * 1024;
        options.Retention.MinFreeDiskSpace = 1024 * 1024 * 1024;
        options.Retention.ArchiveDirectory = archiveDirectory;

        // Not in the guide: independent of the disk and the background task.
        options.Retention.FreeDiskSpaceProvider = _ => long.MaxValue;
        options.Maintenance.AutoRun = false;

        using var writer = new LogWriter(options, types);
        writer.Append(CreateEvent("press-1", 1, "expired", 24 * 40));
        await writer.RolloverAsync();
        writer.Append(CreateEvent("press-1", 1, "current"));
        await writer.CreateSnapshotAsync(backupDirectory);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);

        using var reader = new LogReader(directory, types);
        var archiveTypes = CreateTypes(schema, archiveDirectory);
        using var archive = new LogReader(archiveDirectory, archiveTypes);
        var all = new MultiLogReader(new ILogReader[] { archive, reader });
        var history = await all.QueryAsync<MachineEvent>(new LogQuery());

        Assert.Equal("current", Assert.Single(await reader.QueryAsync<MachineEvent>(new LogQuery())).Payload.Text);
        Assert.Equal(new[] { "expired", "current" }, history.Select(e => e.Payload.Text));
        using var backup = new LogReader(backupDirectory, CreateTypes(schema, backupDirectory));
        Assert.Equal(2, await backup.CountAsync(new LogQuery()));
    }

    [Fact]
    public async Task MessageFlowIntegration()
    {
        var schema = CreateSchema();
        var types = CreateTypes(schema, directory);
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, types);
        using var reader = new LogReader(directory, types);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = stop.Token;
        var received = new List<string>();
        var errors = new List<Exception>();

        var sender = new Sender<MachineEvent>();
        var sink = new LogWriterSink<MachineEvent>(writer, onError: e => errors.Add(e));
        sender.ConnectTo(sink);

        // The guide uses a storage category; a local storage keeps the test isolated.
        var positions = new MemoryStorage("positions");
        var storageReader = new MessageLogReader<MachineEvent>(reader, positionStore: new StorageLogPositionStore(positions, positions, "consumer-1"));
        storageReader.ProcessMessage<MachineEvent>(e =>
        {
            received.Add(e.Text);
            if (received.Count == 2) stop.Cancel();
        });
        Task following = storageReader.Run(cancellationToken);
        sender.Send(CreateEvent("press-1", 1, "first"));
        sender.Send(CreateEvent("press-1", 1, "second"));

        try
        {
            await following;
        }
        catch (OperationCanceledException)
        {
        }
        GC.KeepAlive(sink);
        Assert.Empty(errors);
        Assert.Equal(new[] { "first", "second" }, received);
        Assert.True(positions.Exists("consumer-1"));
    }
}

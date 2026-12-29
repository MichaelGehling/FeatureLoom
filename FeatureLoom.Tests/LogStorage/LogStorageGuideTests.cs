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

    public class OperatorNote
    {
        public string Machine { get; set; }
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
            new LogFieldDefinition("machine", LogFieldKind.Handle, size: 4),
            new LogFieldDefinition("level", LogFieldKind.Raw, size: 1)
        },
        typeIdSize: 1);

    private static LogStorageOptions CreateOptions(string directory)
    {
        var options = new LogStorageOptions { Directory = directory };
        Configure(options);
        return options;
    }

    private static void Configure(LogStorageOptions options)
    {
        options.Schema = CreateSchema();
        options.PayloadTypes.Register<MachineEvent>("MachineEvent", type => type
            .Timestamp(e => e.Time)
            .Flag("error", e => e.Level >= 3)
            .Field("machine", e => e.Machine)
            .Field("level", e => (ulong)e.Level));
        options.PayloadTypes.Register<OperatorNote>("OperatorNote", type => type
            .Field("machine", n => n.Machine));
    }

    private static MachineEvent CreateEvent(string machine, int level, string text, double hoursAgo = 0) =>
        new MachineEvent { Time = DateTime.UtcNow.AddHours(-hoursAgo), Machine = machine, Level = level, Text = text };

    [Fact]
    public async Task QuickStart()
    {
        // The guide uses the relative path "logs/machines".
        using var writer = new LogWriter(directory);
        writer.Append(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Level = 1, Text = "started" });

        using var reader = new LogReader(directory);
        var texts = new List<string>();
        foreach (var entry in await reader.QueryAsync<MachineEvent>())
        {
            texts.Add($"{entry.Info.Id} {entry.Info.Timestamp:O} {entry.Payload.Text}");
        }

        Assert.EndsWith(" started", Assert.Single(texts));
    }

    [Fact]
    public async Task PayloadTypes_ShareTheSchema()
    {
        // The guide has the content of Configure as lambda.
        using var writer = new LogWriter(directory, Configure);
        DateTime before = DateTime.UtcNow.AddSeconds(-1);
        writer.AppendMany(new object[]
        {
            CreateEvent("press-1", 3, "failed", 1),
            new OperatorNote { Machine = "press-1", Text = "oil refilled" }
        });

        using var reader = new LogReader(directory, writer.PayloadTypes);
        reader.Schema.TryGetFieldIndex("machine", out int machine);
        reader.Schema.TryGetFieldIndex("level", out int level);
        reader.Schema.TryGetFlagMask("error", out ulong error);
        var press1 = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(machine, "press-1") } };

        var infos = await reader.QueryInfoAsync(press1);
        Assert.Equal(2, infos.Count);
        Assert.True(infos[0].Timestamp < before);
        Assert.True(infos[1].Timestamp >= before);
        Assert.Equal(2, await reader.CountAsync(press1));
        Assert.Equal("failed", Assert.Single(await reader.QueryAsync<MachineEvent>(press1)).Payload.Text);
        Assert.Equal("oil refilled", Assert.Single(await reader.QueryAsync<OperatorNote>(press1)).Payload.Text);
        Assert.Equal(new[] { typeof(MachineEvent), typeof(OperatorNote) }, (await reader.QueryAsync<object>(press1)).Select(e => e.Payload.GetType()));

        Assert.Equal(1, await reader.CountAsync(new LogQuery { RequiredFlags = error }));
        Assert.Equal(1, await reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(level, 0, 0) } }));

        Assert.Throws<ArgumentException>(() => writer.PayloadTypes.Register<Measurement>("Measurement", type => type.Field("unknown", 1)));
        Assert.Throws<ArgumentException>(() => writer.PayloadTypes.Register<Measurement>("Measurement", type => type.Field("level", m => m.Sensor)));
    }

    [Fact]
    public async Task Reader_UsesTheStoredSchema()
    {
        using (var writer = new LogWriter(CreateOptions(directory))) writer.Append(CreateEvent("press-1", 3, "failed"));

        using var reader = new LogReader(directory);
        reader.PayloadTypes.Register<MachineEvent>("MachineEvent");

        Assert.True(reader.Schema.TryGetFlagMask("error", out ulong error));
        Assert.Equal("failed", Assert.Single(await reader.QueryAsync<MachineEvent>(new LogQuery { RequiredFlags = error })).Payload.Text);
    }

    [Fact]
    public async Task Codecs_CanBeMixed()
    {
        var options = CreateOptions(directory);
        options.PayloadTypes.Register<Measurement>("Measurement", type => type
            .UseSelectiveCodec(() => new Measurement(), members => members
                .Member(1, m => m.Sensor, (m, value) => m.Sensor = value)
                .Member(2, m => m.Value, (m, value) => m.Value = value)));

        options.PayloadTypes.Register<string>("Text", type => type
            .UseCodec(
                encode: (text, stream) => { var data = Encoding.UTF8.GetBytes(text); stream.Write(data, 0, data.Length); },
                decode: data => data.ToString()));

        using var writer = new LogWriter(options);
        writer.Append(new Measurement { Sensor = "t1", Value = 21.5 });
        writer.Append("größer");
        writer.Append(CreateEvent("press-1", 1, "started"));
        writer.Append(new List<int> { 1, 2, 3 });

        using var reader = new LogReader(directory, options.PayloadTypes);
        var measurement = Assert.Single(await reader.QueryAsync<Measurement>()).Payload;
        Assert.Equal("t1", measurement.Sensor);
        Assert.Equal(21.5, measurement.Value);
        Assert.Equal("größer", Assert.Single(await reader.QueryAsync<string>()).Payload);
        Assert.Equal("started", Assert.Single(await reader.QueryAsync<MachineEvent>()).Payload.Text);
        // Not registered: stored as JSON.
        Assert.Equal(new[] { 1, 2, 3 }, Assert.Single(await reader.QueryAsync<List<int>>()).Payload);
    }

    [Fact]
    public async Task WritingAndDeleting()
    {
        var options = CreateOptions(directory);
        using var writer = new LogWriter(options);
        var machineEvent = CreateEvent("press-1", 1, "x");
        var machineEvents = new[] { machineEvent, machineEvent };

        LogEntryId id = writer.Append(machineEvent);
        List<LogEntryId> ids = writer.AppendMany(machineEvents);
        LogEntryId asyncId = await writer.AppendAsync(machineEvent);
        List<LogEntryId> asyncIds = await writer.AppendManyAsync(machineEvents);
        writer.Enqueue(machineEvent);
        await writer.FlushAsync();

        using var reader = new LogReader(directory, options.PayloadTypes);
        Assert.Equal(7, await reader.CountAsync());

        bool deleted = await writer.TryDeleteAsync(id);
        int count = await writer.TryDeleteManyAsync(ids);

        Assert.True(deleted);
        Assert.Equal(2, count);
        var left = await reader.QueryAsync<MachineEvent>();
        Assert.Equal(new[] { asyncId }.Concat(asyncIds), left.Take(3).Select(e => e.Info.Id));
        Assert.Equal(4, left.Count);
    }

    [Fact]
    public async Task Querying()
    {
        var options = CreateOptions(directory);
        using var writer = new LogWriter(options);
        writer.AppendMany(new[]
        {
            CreateEvent("press-1", 3, "old error", 5),
            CreateEvent("press-1", 3, "first error", 0.5),
            CreateEvent("press-2", 3, "other machine", 0.4),
            CreateEvent("press-1", 3, "second error", 0.3),
            CreateEvent("saw", 2, "warning", 0.2),
            CreateEvent("press-1", 1, "info", 0.1)
        });
        using var reader = new LogReader(directory, options.PayloadTypes);

        var schema = reader.Schema;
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

        var perMachine = await reader.CountByFieldAsync(machine);
        var perHour = await reader.CountByTimeAsync(TimeSpan.FromHours(1));

        Assert.Equal(new[] { "second error", "first error" }, lastErrors.Select(e => e.Payload.Text));
        Assert.Equal(5, warnings.Count);
        Assert.Equal(5, presses);
        Assert.Equal(4, perMachine.Single(c => c.Source == "press-1").Count);
        Assert.Equal(6, perHour.Sum(c => c.Count));
    }

    [Fact]
    public async Task Following()
    {
        var options = CreateOptions(directory);
        using var writer = new LogWriter(options);
        writer.Append(CreateEvent("press-1", 1, "stored"));
        using var reader = new LogReader(directory, options.PayloadTypes);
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
        var options = CreateOptions(directory);
        options.KeyState = new LogKeyStatePolicy { KeyFields = { "machine" } };
        using var writer = new LogWriter(options);
        writer.AppendMany(new[]
        {
            CreateEvent("press-1", 1, "a", 30),
            CreateEvent("press-2", 1, "b", 29),
            CreateEvent("press-1", 1, "c", 0.5)
        });
        using var reader = new LogReader(directory, options.PayloadTypes);

        var current = await reader.QueryLatestAsync<MachineEvent>();
        var yesterday = await reader.QueryLatestAsync<MachineEvent>(at: DateTime.UtcNow.AddDays(-1));
        var series = await reader.QuerySeriesAsync<MachineEvent>(new LogQuery { From = DateTime.UtcNow.AddHours(-1) });
        writer.DropKey(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Text = "removed" });
        var afterDrop = await reader.QueryLatestAsync<MachineEvent>();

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
        var options = CreateOptions(directory);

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

        using var writer = new LogWriter(options);
        writer.Append(CreateEvent("press-1", 1, "expired", 24 * 40));
        await writer.RolloverAsync();
        writer.Append(CreateEvent("press-1", 1, "current"));
        await writer.CreateSnapshotAsync(backupDirectory);
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);

        using var reader = new LogReader(directory, options.PayloadTypes);
        using var archive = new LogReader(archiveDirectory, writer.PayloadTypes);
        var all = new MultiLogReader(new ILogReader[] { archive, reader });
        var history = await all.QueryAsync<MachineEvent>();

        Assert.Equal("current", Assert.Single(await reader.QueryAsync<MachineEvent>()).Payload.Text);
        Assert.Equal(new[] { "expired", "current" }, history.Select(e => e.Payload.Text));
        using var backup = new LogReader(backupDirectory, options.PayloadTypes);
        Assert.Equal(2, await backup.CountAsync());
    }

    [Fact]
    public async Task ChangingOptionsLater()
    {
        using (var writer = new LogWriter(CreateOptions(directory)))
        {
            writer.ChangeRotation(rotation => rotation.MaxSegmentSize = 16 * 1024 * 1024);
            writer.ChangeFlush(flush => flush.FlushToDisk = true);
            writer.ChangeRetention(retention => retention.MaxAge = TimeSpan.FromDays(7));
            writer.ChangeMaintenance(maintenance => maintenance.CompressAfter = TimeSpan.Zero);
            writer.PayloadTypes.Register<Measurement>("Measurement");
            writer.Append(new Measurement { Sensor = "t1", Value = 1 });
        }

        var newSchema = new LogIndexSchema(typeIdSize: 2);
        var options = new LogStorageOptions { Directory = directory };
        options.Schema = newSchema;
        Assert.Throws<ArgumentException>(() => new LogWriter(options));
        options.UpdateExistingLog = true;
        options.PayloadTypes.Register<Measurement>("Measurement");
        using (var writer = new LogWriter(options)) writer.Append(new Measurement { Sensor = "t1", Value = 2 });

        using var reader = new LogReader(directory, options.PayloadTypes);
        Assert.Equal(new[] { 1.0, 2.0 }, (await reader.QueryAsync<Measurement>()).Select(e => e.Payload.Value));
    }

    public class RenamedMeasurement
    {
        public string Sensor { get; set; }
        public double Value { get; set; }
    }

    [Fact]
    public async Task ChangingSchemaAndPayloadTypes()
    {
        LogIndexSchema Schema(params LogFieldDefinition[] fields) => new LogIndexSchema(flagNames: new[] { "high" }, fields: fields, typeIdSize: 1);
        LogStorageOptions Options(LogIndexSchema schema, LogPayloadType<Measurement> type)
        {
            var options = new LogStorageOptions { Directory = directory, Schema = schema, UpdateExistingLog = true };
            options.PayloadTypes.Register(type);
            return options;
        }
        void Append(LogStorageOptions options, double value)
        {
            using var writer = new LogWriter(options);
            writer.Append(new Measurement { Sensor = "t1", Value = value });
        }
        async Task<double[]> Query(LogStorageOptions options, LogQuery query = null)
        {
            using var reader = new LogReader(directory, options.PayloadTypes);
            return (await reader.QueryAsync<Measurement>(query)).Select(e => e.Payload.Value).ToArray();
        }
        LogQuery FieldValue(LogIndexSchema schema, string name, ulong value)
        {
            Assert.True(schema.TryGetFieldIndex(name, out int index));
            return new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(index, value, value) } };
        }

        var value1 = new LogFieldDefinition("value", LogFieldKind.Raw, size: 1);
        var original = Schema(value1);
        Append(Options(original, new LogPayloadType<Measurement>(name: "Measurement").Flag("high", m => m.Value > 10).Field("value", m => (ulong)m.Value)), 5);

        // Changed functions: older entries keep their index values.
        var changed = Options(original, new LogPayloadType<Measurement>(name: "Measurement").Flag("high").Field("value", m => (ulong)m.Value + 1));
        changed.UpdateExistingLog = false;
        Append(changed, 4);
        Assert.True(original.TryGetFlagMask("high", out ulong high));
        Assert.Equal(new[] { 5.0, 4.0 }, await Query(changed, FieldValue(original, "value", 5)));
        Assert.Equal(new[] { 4.0 }, await Query(changed, new LogQuery { RequiredFlags = high }));

        // Larger field and an additional one.
        var extended = Schema(new LogFieldDefinition("value", LogFieldKind.Raw, size: 2), new LogFieldDefinition("added", LogFieldKind.Raw, size: 1));
        var extendedOptions = Options(extended, new LogPayloadType<Measurement>(name: "Measurement").Field("value", m => (ulong)m.Value));
        using var oldReader = new LogReader(directory);
        Assert.Single(oldReader.Schema.Fields);
        Append(extendedOptions, 5);
        Assert.Equal(new[] { 5.0, 4.0, 5.0 }, await Query(extendedOptions, FieldValue(extended, "value", 5)));
        Assert.Equal(new[] { 5.0 }, await Query(extendedOptions, FieldValue(extended, "added", 0)));
        // A reader opened before the change reads the new segment, but doesn't know the new field.
        Assert.Equal(3, await oldReader.CountAsync(FieldValue(oldReader.Schema, "value", 5)));
        Assert.False(oldReader.Schema.TryGetFieldIndex("added", out _));

        // Removed fields.
        var reduced = Options(Schema(), new LogPayloadType<Measurement>(name: "Measurement"));
        Append(reduced, 6);
        Assert.Equal(new[] { 5.0, 4.0, 5.0, 6.0 }, await Query(reduced));

        // Another codec skips what it can't read.
        var otherCodec = Options(Schema(), new LogPayloadType<Measurement>(
            encode: (m, stream) => { var data = BitConverter.GetBytes(m.Value); stream.Write(data, 0, data.Length); },
            decode: data => data.Count == 8 ? new Measurement { Value = BitConverter.ToDouble(data.ToArray(), 0) } : throw new FormatException(),
            name: "Measurement"));
        Append(otherCodec, 7);
        Assert.Equal(new[] { 7.0 }, await Query(otherCodec));
        Assert.Equal(new[] { 5.0, 4.0, 5.0, 6.0 }, await Query(reduced));

        // Another name is another type, another class with the same name isn't.
        Assert.Empty(await Query(Options(Schema(), new LogPayloadType<Measurement>(name: "Other"))));
        using var renamedReader = new LogReader(directory);
        renamedReader.PayloadTypes.Register<RenamedMeasurement>("Measurement");
        Assert.Equal(new[] { 5.0, 4.0, 5.0, 6.0 }, (await renamedReader.QueryAsync<RenamedMeasurement>()).Select(e => e.Payload.Value));
    }

    [Fact]
    public async Task MessageFlowIntegration()
    {
        var options = CreateOptions(directory);
        using var writer = new LogWriter(options);
        using var reader = new LogReader(directory, options.PayloadTypes);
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

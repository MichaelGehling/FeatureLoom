using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// The writer copies its options; later changes need a method of the writer; options that differ from an existing log are rejected.
public class LogWriterOptionsTests : LogStorageTestBase
{
    public class Msg
    {
        public string Key { get; set; }
        public string Text { get; set; }
    }

    private static LogIndexSchema CreateSchema(string keyField = "key", int typeIdSize = 1, LogHeaderMode headerMode = LogHeaderMode.Full) => new LogIndexSchema(
        fields: new[] { new LogFieldDefinition(keyField, LogFieldKind.Handle, 4), new LogFieldDefinition("other", LogFieldKind.Handle, 4) },
        typeIdSize: typeIdSize, headerMode: headerMode);

    private LogStorageOptions CreateOptions(bool autoRun = false)
    {
        var options = new LogStorageOptions { Directory = directory, Schema = CreateSchema() };
        options.Maintenance.AutoRun = autoRun;
        options.PayloadTypes.Register(new LogPayloadType<Msg>(name: "msg").Field("key", m => m.Key));
        return options;
    }

    private static LogEntryId Append(LogWriter writer, string text = "text", string key = "k") => writer.Append(new Msg { Key = key, Text = text });

    private static async Task FillSegments(LogWriter writer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Append(writer, "text " + writer.ActiveSegmentSequence);
            await writer.RolloverAsync();
        }
    }

    /// <summary>Fails instead of blocking the test run if the task doesn't complete.</summary>
    private static async Task CompleteInTime(Task task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))));
        await task;
    }

    private bool IsCompressed(uint sequence) => SegmentFilesOf(sequence).Any(f => f.EndsWith(".gz"));

    private static Action<LogMaintenancePolicy> Compress(bool autoRun) => maintenance =>
    {
        maintenance.CompressAfter = TimeSpan.Zero;
        maintenance.Compression = LogSegmentCompressions.GZip;
        maintenance.AutoRun = autoRun;
    };

    private Dictionary<string, byte[]> ReadAllFiles() =>
        Directory.GetFiles(directory).Where(f => !f.EndsWith(".lock")).ToDictionary(Path.GetFileName, ReadShared);

    private void AssertUnchanged(Dictionary<string, byte[]> before)
    {
        var after = ReadAllFiles();
        Assert.Equal(before.Keys.OrderBy(k => k), after.Keys.OrderBy(k => k));
        foreach (var file in before) Assert.Equal(file.Value, after[file.Key]);
    }

    [Fact]
    public async Task ChangingTheOptionsAfterwards_HasNoEffect()
    {
        var options = CreateOptions();
        using var writer = new LogWriter(options);

        // Properties of the policies as well as replaced policies.
        options.Rotation.MaxSegmentSize = 1;
        options.Retention.MaxSegmentCount = 0;
        options.Maintenance.CompressAfter = TimeSpan.Zero;
        options.Maintenance.SecureDelete = true;
        options.Flush.MaxBufferDelay = TimeSpan.FromHours(1);
        Append(writer);
        Append(writer);
        Assert.Equal(1u, writer.ActiveSegmentSequence);
        options.Rotation = null;
        options.Retention = null;
        options.Maintenance = null;
        options.Flush = null;
        options.Directory = root;
        options.Schema = new LogIndexSchema();

        await CompleteInTime(writer.AppendAsync(new Msg()));
        await writer.RolloverAsync();
        var result = await writer.RunMaintenanceAsync();
        Assert.Equal(0, result.RemovedSegments);
        Assert.Equal(0, result.CompressedSegments);
        Assert.Equal(new uint[] { 1, 2 }, FileSequences());
    }

    [Fact]
    public void NullPolicies_UseTheDefaults()
    {
        var options = CreateOptions();
        options.Rotation = null;
        options.Retention = null;
        options.Maintenance = null;
        options.Flush = null;
        using var writer = new LogWriter(options);
        Append(writer);
        Assert.Null(options.Retention);
    }

    [Fact]
    public void ChangeRotation_AppliesToTheNextAppend()
    {
        using var writer = new LogWriter(CreateOptions());
        Append(writer);
        Append(writer);
        Assert.Equal(1u, writer.ActiveSegmentSequence);

        LogRotationPolicy kept = null;
        writer.ChangeRotation(r =>
        {
            r.MaxSegmentSize = 1;
            kept = r;
        });
        kept.MaxSegmentSize = null;
        Append(writer);
        Assert.Equal(2u, writer.ActiveSegmentSequence);
        Append(writer);
        Assert.Equal(3u, writer.ActiveSegmentSequence);

        writer.ChangeRotation(r => r.MaxSegmentSize = null);
        Append(writer);
        Assert.Equal(3u, writer.ActiveSegmentSequence);
    }

    [Fact]
    public void ChangeRotation_WithoutPolicy_OnlyEnablesWhatIsSet()
    {
        var options = CreateOptions();
        options.Rotation = null;
        using var writer = new LogWriter(options);
        LogRotationPolicy changed = null;
        writer.ChangeRotation(r =>
        {
            r.MaxSegmentSize = 1000;
            changed = r;
        });
        Assert.Equal(1000, changed.MaxSegmentSize);
        Assert.Null(changed.MaxSegmentAge);
    }

    [Fact]
    public void ChangeMethods_KeepValuesThatAreNotSet()
    {
        var options = CreateOptions();
        options.Rotation.MaxSegmentAge = TimeSpan.FromHours(3);
        options.Flush.FlushToDisk = true;
        options.Retention.MaxTotalSize = 1_000_000;
        options.Maintenance.SecureDelete = true;
        using var writer = new LogWriter(options);

        writer.ChangeRotation(r => r.MaxSegmentSize = 5000);
        writer.ChangeFlush(f => f.MaxBufferDelay = TimeSpan.FromMilliseconds(1));
        writer.ChangeRetention(r => r.MaxSegmentCount = 7);
        writer.ChangeMaintenance(m => m.CompressAfter = TimeSpan.FromHours(2));

        writer.ChangeRotation(r => Assert.Equal((5000L, TimeSpan.FromHours(3)), (r.MaxSegmentSize, r.MaxSegmentAge)));
        writer.ChangeFlush(f => Assert.Equal((true, TimeSpan.FromMilliseconds(1)), (f.FlushToDisk, f.MaxBufferDelay)));
        writer.ChangeRetention(r => Assert.Equal((1_000_000L, 7), (r.MaxTotalSize, r.MaxSegmentCount)));
        writer.ChangeMaintenance(m => Assert.Equal((true, false, TimeSpan.FromHours(2)), (m.SecureDelete, m.AutoRun, m.CompressAfter)));
        // The options of the caller aren't touched.
        Assert.Null(options.Retention.MaxSegmentCount);
        // SecureDelete is unchanged, so no new segment was started.
        Assert.Equal(1u, writer.ActiveSegmentSequence);
    }

    [Fact]
    public void ConcurrentChanges_AreNotLost()
    {
        using var writer = new LogWriter(CreateOptions());
        writer.ChangeRotation(r => r.MaxSegmentSize = 1_000_000);
        writer.ChangeFlush(f => f.MaxBufferDelay = TimeSpan.Zero);
        writer.ChangeRetention(r => r.MaxTotalSize = 1_000_000);
        writer.ChangeMaintenance(m => m.CompressAfter = TimeSpan.FromDays(1));
        Parallel.For(0, 200, _ =>
        {
            writer.ChangeRotation(r => r.MaxSegmentSize++);
            writer.ChangeFlush(f => f.MaxBufferDelay += TimeSpan.FromTicks(1));
            writer.ChangeRetention(r => r.MaxTotalSize++);
            writer.ChangeMaintenance(m => m.CompressAfter += TimeSpan.FromTicks(1));
        });
        writer.ChangeRotation(r => Assert.Equal(1_000_200, r.MaxSegmentSize));
        writer.ChangeFlush(f => Assert.Equal(TimeSpan.FromTicks(200), f.MaxBufferDelay));
        writer.ChangeRetention(r => Assert.Equal(1_000_200, r.MaxTotalSize));
        writer.ChangeMaintenance(m => Assert.Equal(TimeSpan.FromDays(1) + TimeSpan.FromTicks(200), m.CompressAfter));
    }

    [Fact]
    public async Task ChangeAction_CanUseTheWriter()
    {
        using var writer = new LogWriter(CreateOptions());
        int calls = 0;
        await CompleteInTime(Task.Run(() => writer.ChangeRetention(r =>
        {
            Append(writer);
            // Repeated with the result of the nested change.
            if (++calls == 1) writer.ChangeRetention(nested => nested.MaxSegmentCount = 5);
            r.MaxTotalSize = 1_000_000;
        })));
        Assert.Equal(2, calls);
        writer.ChangeRetention(r => Assert.Equal((5, 1_000_000L), (r.MaxSegmentCount, r.MaxTotalSize)));
    }

    [Fact]
    public void FailingChangeAction_ChangesNothing()
    {
        using var writer = new LogWriter(CreateOptions());
        Assert.Throws<FormatException>(() => writer.ChangeRetention(r =>
        {
            r.MaxSegmentCount = 1;
            throw new FormatException();
        }));
        writer.ChangeRetention(r => Assert.Null(r.MaxSegmentCount));
    }

    [Fact]
    public async Task PathWithConfigureAction()
    {
        using var writer = new LogWriter(directory, options =>
        {
            Assert.Equal(directory, options.Directory);
            options.Schema = CreateSchema();
            options.Maintenance.AutoRun = false;
            options.PayloadTypes.Register<Msg>("msg", type => type.Field("key", m => m.Key));
        });
        Append(writer, "1", key: "a");
        Append(writer, "2", key: "b");

        using var reader = new LogReader(directory, writer.PayloadTypes);
        Assert.True(reader.Schema.TryGetFieldIndex("key", out int key));
        Assert.Equal("2", Assert.Single(await reader.QueryAsync<Msg>(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(key, "b") } })).Payload.Text);
    }

    [Fact]
    public async Task ChangeFlush_EndsARunningBufferDelay()
    {
        var options = CreateOptions();
        options.Flush.MaxBufferDelay = TimeSpan.FromHours(1);
        using var writer = new LogWriter(options);
        var append = writer.AppendAsync(new Msg());
        await Task.Delay(100);
        Assert.False(append.IsCompleted);

        writer.ChangeFlush(f => f.MaxBufferDelay = TimeSpan.Zero);
        await CompleteInTime(append);
        await CompleteInTime(writer.AppendAsync(new Msg()));
    }

    [Fact]
    public async Task ChangeRetention_StartsTheAutomaticMaintenance()
    {
        // Nothing to do at first, so the background task isn't running.
        using var writer = new LogWriter(CreateOptions(autoRun: true));
        await FillSegments(writer, 3);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, FileSequences());

        writer.ChangeRetention(r => r.MaxSegmentCount = 2);
        await WaitUntil(() => FileSequences().SequenceEqual(new uint[] { 2, 3, 4 }));
        writer.ChangeRetention(r => r.MaxSegmentCount = 1);
        await WaitUntil(() => FileSequences().SequenceEqual(new uint[] { 3, 4 }));

        writer.ChangeRetention(r => r.MaxSegmentCount = null);
        await FillSegments(writer, 2);
        await writer.RunMaintenanceAsync();
        Assert.Equal(new uint[] { 3, 4, 5, 6 }, FileSequences());
    }

    [Fact]
    public async Task ChangeMaintenance_StartsTheAutomaticMaintenance()
    {
        using var writer = new LogWriter(CreateOptions(autoRun: true));
        await FillSegments(writer, 2);
        Assert.False(IsCompressed(1));

        writer.ChangeMaintenance(Compress(autoRun: true));
        await WaitUntil(() => IsCompressed(1) && IsCompressed(2));
        await FillSegments(writer, 1);
        await WaitUntil(() => IsCompressed(3));

        using var reader = new LogReader(directory, writer.PayloadTypes);
        Assert.Equal(new[] { "text 1", "text 2", "text 3" }, (await reader.QueryAsync<Msg>()).Select(e => e.Payload.Text));
    }

    [Fact]
    public async Task AutoRun_CanBeSwitchedOnAndOff()
    {
        using var writer = new LogWriter(CreateOptions());
        writer.ChangeMaintenance(Compress(autoRun: false));
        await FillSegments(writer, 1);
        await Task.Delay(200);
        Assert.False(IsCompressed(1));

        writer.ChangeMaintenance(Compress(autoRun: true));
        await WaitUntil(() => IsCompressed(1));

        writer.ChangeMaintenance(Compress(autoRun: false));
        // A pass of the automatic maintenance may still be running; passes don't overlap.
        await writer.RunMaintenanceAsync();
        await FillSegments(writer, 1);
        await Task.Delay(200);
        Assert.False(IsCompressed(2));
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).CompressedSegments);

        writer.ChangeMaintenance(Compress(autoRun: true));
        await FillSegments(writer, 1);
        await WaitUntil(() => IsCompressed(3));
    }

    [Fact]
    public async Task ChangeMaintenance_SecureDelete_StartsANewSegment()
    {
        using var writer = new LogWriter(CreateOptions());
        var first = Append(writer, "secret 1");
        writer.ChangeMaintenance(m => m.CompressAfter = null);
        Assert.Equal(1u, writer.ActiveSegmentSequence);

        writer.ChangeMaintenance(m => m.SecureDelete = true);
        Assert.Equal(2u, writer.ActiveSegmentSequence);
        var second = Append(writer, "secret 2");
        Append(writer, "kept");
        Assert.True(await writer.TryDeleteAsync(first));
        Assert.True(await writer.TryDeleteAsync(second));

        Assert.False(Contains(ReadShared(SegmentFile(1)), "secret 1"));
        Assert.False(Contains(ReadShared(SegmentFile(2)), "secret 2"));
        using var reader = new LogReader(directory, writer.PayloadTypes);
        Assert.Equal("kept", Assert.Single(await reader.QueryAsync<Msg>()).Payload.Text);
    }

    [Fact]
    public async Task InvalidPolicies_AreRejected_AndTheFormerStaysActive()
    {
        var options = CreateOptions();
        options.Retention.MaxSegmentCount = 1;
        options.Maintenance.CompressAfter = TimeSpan.Zero;
        options.Maintenance.Compression = LogSegmentCompressions.GZip;
        using var writer = new LogWriter(options);

        Assert.Throws<ArgumentNullException>(() => writer.ChangeRotation(null));
        Assert.Throws<ArgumentNullException>(() => writer.ChangeFlush(null));
        Assert.Throws<ArgumentNullException>(() => writer.ChangeRetention(null));
        Assert.Throws<ArgumentNullException>(() => writer.ChangeMaintenance(null));
        foreach (var change in new Action<LogRetentionPolicy>[]
        {
            r => r.MaxAge = TimeSpan.FromTicks(-1),
            r => r.MaxSegmentCount = -1,
            r => r.MaxTotalSize = -1,
            r => r.MinFreeDiskSpace = -1,
            r => r.FreeDiskSpaceCheckInterval = TimeSpan.Zero,
            r => r.ArchiveDirectory = " ",
            r => r.ArchiveDirectory = directory
        }) Assert.Throws<ArgumentException>(() => writer.ChangeRetention(change));
        foreach (var change in new Action<LogMaintenancePolicy>[]
        {
            m => m.CompressionBlockSize = 0,
            m => m.CompressAfter = TimeSpan.FromTicks(-1),
            m => m.RecompactThreshold = 1.1
        }) Assert.Throws<ArgumentException>(() => writer.ChangeMaintenance(change));

        await FillSegments(writer, 2);
        await writer.RunMaintenanceAsync();
        Assert.Equal(new uint[] { 2, 3 }, FileSequences());
        Assert.True(IsCompressed(2));
    }

    [Fact]
    public void ChangeMethods_FailAfterDispose()
    {
        var writer = new LogWriter(CreateOptions());
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.ChangeRotation(_ => { }));
        Assert.Throws<ObjectDisposedException>(() => writer.ChangeFlush(_ => { }));
        Assert.Throws<ObjectDisposedException>(() => writer.ChangeRetention(_ => { }));
        Assert.Throws<ObjectDisposedException>(() => writer.ChangeMaintenance(_ => { }));
    }

    [Fact]
    public async Task ChangesWhileAppending_KeepAllEntries()
    {
        using var writer = new LogWriter(CreateOptions(autoRun: true));
        const int count = 3000;
        var appending = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                if (i % 2 == 0) Append(writer, i.ToString());
                else await writer.AppendAsync(new Msg { Text = i.ToString() });
            }
        });
        for (int i = 0; !appending.IsCompleted; i++)
        {
            writer.ChangeRotation(r => r.MaxSegmentSize = i % 2 == 0 ? 10_000 : 20_000);
            writer.ChangeFlush(f => f.MaxBufferDelay = TimeSpan.FromMilliseconds(i % 2));
            writer.ChangeMaintenance(Compress(autoRun: i % 3 != 0));
            writer.ChangeRetention(r => r.MaxSegmentCount = 10_000 + i);
            await Task.Delay(1);
        }
        await appending;
        await writer.RunMaintenanceAsync();

        using var reader = new LogReader(directory, writer.PayloadTypes);
        Assert.Equal(Enumerable.Range(0, count).Select(i => i.ToString()), (await reader.QueryAsync<Msg>()).Select(e => e.Payload.Text));
    }

    [Fact]
    public void OtherSchemaThanTheLog_IsRejected_AndNothingChanges()
    {
        using (var writer = new LogWriter(CreateOptions())) Append(writer);
        var before = ReadAllFiles();

        string Reject(LogIndexSchema schema) =>
            Assert.Throws<ArgumentException>(() => new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema })).Message;

        string message = Reject(CreateSchema(keyField: "renamed"));
        Assert.Contains("(different: fields)", message);
        Assert.Contains(directory, message);
        Assert.Contains(nameof(LogStorageOptions.UpdateExistingLog), message);
        Assert.Contains("(different: type id size, header mode)", Reject(CreateSchema(typeIdSize: 2, headerMode: LogHeaderMode.FullReadable)));
        // A registry with an own schema counts like a schema.
        var registry = new LogPayloadTypeRegistry(CreateSchema(typeIdSize: 2));
        Assert.Contains("type id size", Assert.Throws<ArgumentException>(() => new LogWriter(new LogStorageOptions { Directory = directory, PayloadTypes = registry })).Message);
        AssertUnchanged(before);

        // The failed attempts release the log.
        using (var writer = new LogWriter(CreateOptions())) Assert.Equal(new LogEntryId(1, 1), Append(writer));
    }

    [Fact]
    public async Task UpdateExistingLog_ContinuesWithTheNewSchema()
    {
        using (var writer = new LogWriter(CreateOptions())) Append(writer, "old");
        var changed = new LogStorageOptions { Directory = directory, Schema = CreateSchema(typeIdSize: 2), UpdateExistingLog = true };
        changed.PayloadTypes.Register(new LogPayloadType<Msg>(name: "msg").Field("key", m => m.Key));
        for (int i = 0; i < 2; i++)
        {
            // The second time nothing differs anymore.
            using var writer = new LogWriter(changed);
            Assert.Equal(new LogEntryId(2, (uint)i), Append(writer, "new"));
        }

        Assert.Throws<ArgumentException>(() => new LogWriter(CreateOptions()));
        using var reader = new LogReader(directory);
        reader.PayloadTypes.Register(new LogPayloadType<Msg>(name: "msg"));
        Assert.Equal(new[] { "old", "new", "new" }, (await reader.QueryAsync<Msg>()).Select(e => e.Payload.Text));
    }

    private LogStorageOptions CreateKeyStateOptions(params string[] keyFields)
    {
        var options = CreateOptions();
        options.Retention.MaxSegmentCount = 0;
        options.KeyState = new LogKeyStatePolicy { KeyFields = keyFields, MaxAge = TimeSpan.FromDays(1) };
        return options;
    }

    /// <summary>Creates a log whose only value of the key "retired" is in keys.retired, because its segment is removed.</summary>
    private async Task CreateLogWithRetiredValue()
    {
        using var writer = new LogWriter(CreateKeyStateOptions("key"));
        Append(writer, "1", key: "retired");
        await writer.RolloverAsync();
        await writer.RunMaintenanceAsync();
        Append(writer, "2", key: "new");
        Assert.Equal(new uint[] { 2 }, FileSequences());
    }

    private static async Task<string[]> LatestTexts(LogReader reader) =>
        (await reader.QueryLatestAsync<Msg>()).Select(e => e.Payload.Text).OrderBy(t => t).ToArray();

    [Fact]
    public async Task KeyStateNotSet_KeepsTheOneOfTheLog()
    {
        await CreateLogWithRetiredValue();

        using (var writer = new LogWriter(directory))
        {
            // Not only the files are kept, new entries are tracked as well.
            writer.PayloadTypes.Register(new LogPayloadType<Msg>(name: "msg").Field("key", m => m.Key));
            Append(writer, "3", key: "new");
            await writer.RolloverAsync();
            await writer.RunMaintenanceAsync();
            using var reader = new LogReader(directory, writer.PayloadTypes);
            Assert.Equal(new[] { "1", "3" }, await LatestTexts(reader));
            // MaxAge of the log still applies.
            Assert.Empty(await reader.QueryLatestAsync<Msg>(at: DateTime.UtcNow.AddDays(2)));
        }
        using (var writer = new LogWriter(CreateKeyStateOptions("key")))
        using (var reader = new LogReader(directory, writer.PayloadTypes)) Assert.Equal(new[] { "1", "3" }, await LatestTexts(reader));
    }

    [Fact]
    public async Task OtherKeyThanTheLog_IsRejected_AndNothingChanges()
    {
        await CreateLogWithRetiredValue();
        var before = ReadAllFiles();

        Assert.Contains("key fields: key;", Assert.Throws<ArgumentException>(() => new LogWriter(CreateKeyStateOptions("other"))).Message);
        Assert.Throws<ArgumentException>(() => new LogWriter(CreateKeyStateOptions("key", "other")));
        var options = CreateKeyStateOptions("key");
        options.KeyState.IncludeTypeInKey = false;
        Assert.Throws<ArgumentException>(() => new LogWriter(options));
        options.KeyState = new LogKeyStatePolicy { Enabled = false };
        Assert.Throws<ArgumentException>(() => new LogWriter(options));
        AssertUnchanged(before);

        // Without keys.state, which could be rebuilt, the key is still known by the retired values.
        File.Delete(Path.Combine(directory, "keys.state"));
        Assert.Throws<ArgumentException>(() => new LogWriter(CreateKeyStateOptions("other")));
        using (var writer = new LogWriter(directory))
        {
            await writer.RunMaintenanceAsync();
            using var reader = new LogReader(directory, CreateOptions().PayloadTypes);
            Assert.Equal(new[] { "1", "2" }, await LatestTexts(reader));
        }
    }

    [Fact]
    public async Task DisabledKeyState_WithUpdateExistingLog_RemovesIt()
    {
        await CreateLogWithRetiredValue();
        var options = CreateOptions();
        options.KeyState = new LogKeyStatePolicy { Enabled = false };
        options.UpdateExistingLog = true;
        using (new LogWriter(options))
        {
            Assert.False(File.Exists(Path.Combine(directory, "keys.state")));
            Assert.False(File.Exists(Path.Combine(directory, "keys.retired")));
        }

        // Disabling a key state that doesn't exist changes nothing, and adding one is always possible.
        options.UpdateExistingLog = false;
        using (new LogWriter(options)) { }
        using (var writer = new LogWriter(CreateKeyStateOptions("other"))) await writer.RunMaintenanceAsync();
        Assert.True(File.Exists(Path.Combine(directory, "keys.state")));
    }

    [Fact]
    public async Task KeyFieldsAreCopied()
    {
        var options = CreateKeyStateOptions("key");
        var fields = new List<string> { "key" };
        options.KeyState.KeyFields = fields;
        using var writer = new LogWriter(options);
        fields.Clear();
        options.KeyState = null;
        Append(writer, "1", key: "a");
        Append(writer, "2", key: "b");
        using var reader = new LogReader(directory, writer.PayloadTypes);
        Assert.Equal(new[] { "1", "2" }, await LatestTexts(reader));
    }
}

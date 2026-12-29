using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogKeyStateTests : LogStorageTestBase
{
    public class Reading
    {
        public string Sensor { get; set; }
        public int Value { get; set; }
        public DateTime Time { get; set; }
    }

    public class Alarm
    {
        public string Sensor { get; set; }
        public int Level { get; set; }
        public DateTime Time { get; set; }
    }

    private const int SensorField = 0;
    private const int ValueField = 1;
    private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static LogIndexSchema CreateSchema(int sensorSize = 4) => new LogIndexSchema(
        fields: new[] { new LogFieldDefinition("sensor", LogFieldKind.Handle, sensorSize), new LogFieldDefinition("value", LogFieldKind.Raw, 4) },
        typeIdSize: 1);

    private static readonly LogIndexSchema Schema = CreateSchema();

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema = null, string dir = null)
    {
        var registry = new LogPayloadTypeRegistry(schema ?? Schema, LogPayloadTypeMap.Load(dir ?? directory));
        registry.Register(new LogPayloadType<Reading>(name: "reading").Timestamp(r => r.Time).Field("sensor", r => r.Sensor).Field("value", r => (ulong)r.Value));
        registry.Register(new LogPayloadType<Alarm>(name: "alarm").Timestamp(a => a.Time).Field("sensor", a => a.Sensor).Field("value", a => (ulong)a.Level));
        return registry;
    }

    private LogWriter CreateWriter(bool keyState = true, bool includeType = true, Action<LogStorageOptions> configure = null, LogIndexSchema schema = null)
    {
        var options = new LogStorageOptions
        {
            Directory = directory,
            Schema = schema ?? Schema,
            Flush = new LogFlushPolicy { FlushToDisk = false },
            Maintenance = { AutoRun = false },
            KeyState = keyState ? new LogKeyStatePolicy { KeyFields = new[] { "sensor" }, IncludeTypeInKey = includeType } : null
        };
        configure?.Invoke(options);
        return new LogWriter(options, CreateRegistry(schema));
    }

    private static void DisableKeyState(LogStorageOptions options)
    {
        options.KeyState = new LogKeyStatePolicy { Enabled = false };
        options.UpdateExistingLog = true;
    }

    private LogReader CreateReader(string dir = null) => new LogReader(dir ?? directory, CreateRegistry(null, dir));

    private static DateTime At(int minute) => T0.AddMinutes(minute);

    private static LogEntryId Write(LogWriter writer, string sensor, int value, int minute) =>
        writer.Append(new Reading { Sensor = sensor, Value = value, Time = At(minute) });

    private static async Task<Dictionary<string, int>> Latest(LogReader reader, DateTime? at = null, LogQuery query = null)
    {
        var result = await reader.QueryLatestAsync<Reading>(query ?? new LogQuery(), at);
        Assert.Equal(result.Select(e => e.Info.Id).OrderBy(id => id), result.Select(e => e.Info.Id));
        return result.ToDictionary(e => e.Payload.Sensor, e => e.Payload.Value);
    }

    /// <summary>Latest undeleted reading per sensor at <paramref name="at"/>, computed from a full query.</summary>
    private static async Task<Dictionary<string, int>> Reference(LogReader reader, DateTime at)
    {
        var all = await reader.QueryAsync<Reading>(new LogQuery());
        return all.Where(e => e.Info.Timestamp <= at).GroupBy(e => e.Payload.Sensor).ToDictionary(g => g.Key, g => g.Last().Payload.Value);
    }

    private static void AssertSame(Dictionary<string, int> expected, Dictionary<string, int> actual)
    {
        Assert.Equal(expected.OrderBy(p => p.Key), actual.OrderBy(p => p.Key));
    }

    private string[] KeyFiles() => Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*" + LogSegmentFiles.KeyFileExtension);

    [Fact]
    public async Task QueriesWithoutLogQuery_CoverAllKeys()
    {
        using var writer = CreateWriter();
        Write(writer, "a", 1, 0);
        Write(writer, "b", 1, 1);
        Write(writer, "a", 2, 2);
        using var reader = CreateReader();

        Assert.Equal(new[] { 1, 2 }, (await reader.QueryLatestAsync<Reading>()).Select(e => e.Payload.Value));
        Assert.Equal(new[] { 1, 1 }, (await reader.QueryLatestAsync<Reading>(at: At(1))).Select(e => e.Payload.Value));
        Assert.Equal(2, (await reader.QueryLatestInfoAsync()).Count);
        Assert.Equal(3, (await reader.QuerySeriesAsync<Reading>()).Count);
    }

    [Fact]
    public async Task Latest_ReturnsNewestValuePerKey_AcrossSegmentsAndMerge()
    {
        using var writer = CreateWriter();
        Write(writer, "a", 1, 0);
        Write(writer, "b", 1, 1);
        await writer.RolloverAsync();
        Write(writer, "a", 2, 2);
        await writer.RolloverAsync();
        Write(writer, "c", 1, 3);
        Write(writer, "a", 3, 4);
        Write(writer, "a", 4, 5);
        await writer.FlushAsync();

        var expected = new Dictionary<string, int> { ["a"] = 4, ["b"] = 1, ["c"] = 1 };
        using (var reader = CreateReader()) AssertSame(expected, await Latest(reader));
        Assert.Equal(2, KeyFiles().Length);

        await writer.RunMaintenanceAsync();
        using (var reader = CreateReader())
        {
            AssertSame(expected, await Latest(reader));
            AssertSame(new Dictionary<string, int> { ["a"] = 1 }, await Latest(reader, At(0)));
            AssertSame(new Dictionary<string, int> { ["a"] = 2, ["b"] = 1 }, await Latest(reader, At(2)));
            AssertSame(new Dictionary<string, int> { ["a"] = 3, ["b"] = 1, ["c"] = 1 }, await Latest(reader, At(4).AddSeconds(30)));
            Assert.Empty(await Latest(reader, At(-1)));
        }

        // New entries of the active segment become visible to the same reader.
        using (var reader = CreateReader())
        {
            AssertSame(expected, await Latest(reader));
            Write(writer, "b", 7, 6);
            await writer.FlushAsync();
            Assert.Equal(7, (await Latest(reader))["b"]);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Latest_MatchesReference_WithDeletesAtAnyTime(bool merge, bool compress)
    {
        var random = new Random(42);
        var ids = new List<LogEntryId>();
        using (var writer = CreateWriter(configure: o =>
        {
            if (!compress) return;
            o.Maintenance.CompressAfter = TimeSpan.Zero;
            o.Maintenance.CompressIndex = true;
        }))
        {
            int minute = 0;
            for (int segment = 0; segment < 6; segment++)
            {
                for (int i = 0; i < 40; i++)
                {
                    // Sensor s0 is only written once, in the first segment (static key).
                    string sensor = segment == 0 && i == 0 ? "s0" : "s" + (1 + random.Next(segment < 3 ? 8 : 12));
                    ids.Add(Write(writer, sensor, minute, minute));
                    minute += random.Next(3);
                }
                if (segment == 2 && merge) await writer.RunMaintenanceAsync();
                if (segment < 5) await writer.RolloverAsync();
            }
            var deleted = ids.Where((id, i) => i > 0 && random.Next(4) == 0).ToList();
            Assert.Equal(deleted.Count, await writer.TryDeleteManyAsync(deleted));
            if (merge) await writer.RunMaintenanceAsync();
            await writer.FlushAsync();

            using var reader = CreateReader();
            var all = await reader.QueryAsync<Reading>(new LogQuery());
            var times = all.Select(e => e.Info.Timestamp).Distinct().Where((t, i) => i % 7 == 0).Concat(new[] { At(-1), DateTime.MaxValue }).ToList();
            foreach (var at in times)
            {
                AssertSame(await Reference(reader, at), await Latest(reader, at == DateTime.MaxValue ? (DateTime?)null : at));
            }
            Assert.Equal(0, (await Latest(reader))["s0"]);
        }
    }

    [Fact]
    public async Task Delete_MakesPreviousValueLatest()
    {
        using var writer = CreateWriter();
        Write(writer, "a", 1, 0);
        await writer.RolloverAsync();
        var second = Write(writer, "a", 2, 1);
        await writer.RolloverAsync();
        await writer.RunMaintenanceAsync();
        var third = Write(writer, "a", 3, 2);
        await writer.FlushAsync();

        using var reader = CreateReader();
        Assert.Equal(3, (await Latest(reader))["a"]);
        Assert.True(await writer.TryDeleteAsync(third));
        Assert.Equal(2, (await Latest(reader))["a"]);
        Assert.True(await writer.TryDeleteAsync(second));
        Assert.Equal(1, (await Latest(reader))["a"]);
        // The state still names the deleted entries: a new reader resolves the same.
        using var fresh = CreateReader();
        Assert.Equal(1, (await Latest(fresh))["a"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retention_KeepsLatestValueOfRemovedSegments(bool secureDelete)
    {
        using var writer = CreateWriter(configure: o =>
        {
            o.Retention.MaxSegmentCount = 2;
            o.Maintenance.SecureDelete = secureDelete;
        });
        Write(writer, "static", 1, 0);
        Write(writer, "a", 1, 1);
        Write(writer, "static2", 5, 2);
        await writer.RolloverAsync();
        Write(writer, "a", 2, 3);
        Write(writer, "static", 77, 4);
        await writer.RolloverAsync();
        Write(writer, "a", 3, 5);
        await writer.RolloverAsync();
        Write(writer, "b", 1, 6);
        await writer.RolloverAsync();
        Write(writer, "b", 2, 7);
        await writer.FlushAsync();

        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        Assert.True(File.Exists(Path.Combine(directory, "keys.retired")));

        using var reader = CreateReader();
        Assert.Empty(await reader.QueryAsync<Reading>(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(SensorField, "static") } }));
        AssertSame(new Dictionary<string, int> { ["static"] = 77, ["static2"] = 5, ["a"] = 3, ["b"] = 2 }, await Latest(reader));
        var info = await reader.QueryLatestInfoAsync(new LogQuery());
        Assert.Equal(4, info.Count);
        Assert.Contains(info, i => i.Id == new LogEntryId(2, 1) && i.Timestamp == At(4));
        // Values of removed segments older than the retired one are unknown.
        AssertSame(new Dictionary<string, int> { ["static"] = 77, ["static2"] = 5, ["a"] = 2 }, await Latest(reader, At(4)));
        AssertSame(new Dictionary<string, int> { ["static2"] = 5, ["a"] = 2 }, await Latest(reader, At(3)));
        Assert.Empty(await Latest(reader, At(1)));

        // Retired values can be deleted by their original id; overwritten values of removed segments are gone.
        Assert.True(await writer.TryDeleteAsync(new LogEntryId(2, 1)));
        Assert.False(await writer.TryDeleteAsync(new LogEntryId(2, 1)));
        Assert.False(await writer.TryDeleteAsync(new LogEntryId(1, 0)));
        AssertSame(new Dictionary<string, int> { ["static2"] = 5, ["a"] = 3, ["b"] = 2 }, await Latest(reader));
        // The record of the deleted value is dropped from the file.
        var bytes = File.ReadAllBytes(Path.Combine(directory, "keys.retired"));
        Assert.Equal(-1, IndexOf(bytes, System.Text.Encoding.UTF8.GetBytes("\"Value\":77")));
        Assert.NotEqual(-1, IndexOf(bytes, System.Text.Encoding.UTF8.GetBytes("\"Value\":5")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Delete_AfterFailedRemoval_AlsoDeletesTheRetiredCopy(bool secureDelete, bool reopen)
    {
        string archive = Path.Combine(directory, "archive");
        Action<LogStorageOptions> configure = o =>
        {
            o.Retention.MaxSegmentCount = 1;
            o.Retention.ArchiveDirectory = archive;
            o.Maintenance.SecureDelete = secureDelete;
        };
        var writer = CreateWriter(configure: configure);
        try
        {
            var deleted = Write(writer, "a", 77, 0);
            Write(writer, "b", 5, 1);
            await writer.RolloverAsync();
            Write(writer, "c", 1, 2);
            await writer.RolloverAsync();
            Write(writer, "c", 2, 3);
            await writer.FlushAsync();

            // A folder in place of the archived index file: the values are retired, but the segment can't be removed.
            string blocker = Path.Combine(archive, Path.GetFileName(Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(1)).Single()));
            Directory.CreateDirectory(blocker);
            Assert.NotNull(await Record.ExceptionAsync(() => writer.RunMaintenanceAsync()));
            string retiredPath = Path.Combine(directory, "keys.retired");
            var value = System.Text.Encoding.UTF8.GetBytes("\"Value\":77");
            Assert.NotEqual(-1, IndexOf(File.ReadAllBytes(retiredPath), value));
            if (reopen)
            {
                writer.Dispose();
                writer = CreateWriter(configure: configure);
            }

            Assert.True(await writer.TryDeleteAsync(deleted));
            Assert.False(await writer.TryDeleteAsync(deleted));
            var expected = new Dictionary<string, int> { ["b"] = 5, ["c"] = 2 };
            using (var reader = CreateReader()) AssertSame(expected, await Latest(reader));
            Assert.Equal(-1, IndexOf(File.ReadAllBytes(retiredPath), value));

            // The next pass removes the segment; the deleted value stays deleted.
            Directory.Delete(blocker);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
            using (var reader = CreateReader()) AssertSame(expected, await Latest(reader));
            Assert.Equal(-1, IndexOf(File.ReadAllBytes(retiredPath), value));
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public async Task Retention_OfASegmentMovedBackFromTheArchive_KeepsNewerRetiredValues()
    {
        string archive = Path.Combine(directory, "archive");
        Action<LogStorageOptions> configure = o =>
        {
            o.Retention.MaxSegmentCount = 1;
            o.Retention.ArchiveDirectory = archive;
        };
        using (var writer = CreateWriter(configure: configure))
        {
            Write(writer, "a", 1, 0);
            Write(writer, "b", 1, 1);
            await writer.RolloverAsync();
            Write(writer, "a", 2, 2);
            await writer.RolloverAsync();
            Write(writer, "c", 1, 3);
            await writer.RolloverAsync();
            Write(writer, "c", 2, 4);
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        foreach (var file in Directory.GetFiles(archive, "segment.*1.*").Where(f => LogSegmentFiles.TryParseSequence(Path.GetFileName(f), out uint sequence) && sequence == 1))
        {
            File.Move(file, Path.Combine(directory, Path.GetFileName(file)));
        }
        Assert.Single(Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(1)));

        using (var writer = CreateWriter(configure: configure))
        {
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
            using var reader = CreateReader();
            AssertSame(new Dictionary<string, int> { ["a"] = 2, ["b"] = 1, ["c"] = 2 }, await Latest(reader));
        }
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            int j = 0;
            while (j < pattern.Length && data[i + j] == pattern[j]) j++;
            if (j == pattern.Length) return i;
        }
        return -1;
    }

    [Fact]
    public async Task Filters_ApplyToLatestEntryOfEachKey()
    {
        using var writer = CreateWriter();
        Write(writer, "a", 1, 0);
        Write(writer, "b", 1, 1);
        Write(writer, "c", 2, 2);
        await writer.RolloverAsync();
        await writer.RunMaintenanceAsync();
        Write(writer, "a", 2, 3);
        await writer.FlushAsync();

        using var reader = CreateReader();
        // "a" has value 1 only in an older entry: it is omitted.
        var valueOne = new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(ValueField, 1) } };
        AssertSame(new Dictionary<string, int> { ["b"] = 1 }, await Latest(reader, query: valueOne));
        // At an earlier time, the older entry of "a" is its latest.
        AssertSame(new Dictionary<string, int> { ["a"] = 1, ["b"] = 1 }, await Latest(reader, At(2), valueOne));

        var keyFilter = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceMatches(SensorField, s => s != "b") } };
        AssertSame(new Dictionary<string, int> { ["a"] = 2, ["c"] = 2 }, await Latest(reader, query: keyFilter));
        var unknownKey = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(SensorField, "x") } };
        Assert.Empty(await Latest(reader, query: unknownKey));

        var newestFirst = await reader.QueryLatestAsync<Reading>(new LogQuery { Reverse = true, Limit = 2 });
        Assert.Equal(new[] { "a", "c" }, newestFirst.Select(e => e.Payload.Sensor));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PayloadType_IsPartOfKeyIfConfigured(bool includeType)
    {
        using var writer = CreateWriter(includeType: includeType);
        Write(writer, "a", 1, 0);
        writer.Append(new Alarm { Sensor = "a", Level = 9, Time = At(1) });
        await writer.FlushAsync();

        using var reader = CreateReader();
        var info = await reader.QueryLatestInfoAsync(new LogQuery());
        Assert.Equal(includeType ? 2 : 1, info.Count);
        // Without the type in the key, the alarm is the latest entry of "a", so no reading is returned.
        Assert.Equal(includeType ? 1 : 0, (await reader.QueryLatestAsync<Reading>(new LogQuery())).Count);
        Assert.Equal(9, (await reader.QueryLatestAsync<Alarm>(new LogQuery())).Single().Payload.Level);
    }

    [Fact]
    public async Task KeyFieldOverflow_IsRejectedBeforeWriting()
    {
        var schema = CreateSchema(sensorSize: 1);
        using var writer = CreateWriter(schema: schema);
        // A 1-byte handle field has 254 handles (0 = no value, 255 = overflow).
        for (int i = 0; i < 254; i++) writer.Append(new Reading { Sensor = "s" + i, Value = i, Time = At(i) });
        Assert.Throws<InvalidOperationException>(() => writer.Append(new Reading { Sensor = "overflow", Value = 1, Time = At(300) }));
        // Known values still work.
        writer.Append(new Reading { Sensor = "s1", Value = 1000, Time = At(301) });
        await writer.FlushAsync();

        using var reader = new LogReader(directory, CreateRegistry(schema));
        Assert.Equal(255, await reader.CountAsync(new LogQuery()));
        var latest = await reader.QueryLatestAsync<Reading>(new LogQuery());
        Assert.Equal(254, latest.Count);
        Assert.Equal(1000, latest.Single(e => e.Payload.Sensor == "s1").Payload.Value);
    }

    [Fact]
    public async Task EntriesWithoutKey_AreNotPartOfState()
    {
        using var writer = CreateWriter();
        Write(writer, null, 1, 0);
        Write(writer, "", 2, 1);
        Write(writer, "a", 3, 2);
        await writer.FlushAsync();
        using var reader = CreateReader();
        AssertSame(new Dictionary<string, int> { ["a"] = 3 }, await Latest(reader));
    }

    [Fact]
    public async Task MissingOrDamagedFiles_AreRebuilt()
    {
        var expected = new Dictionary<string, int>();
        using (var writer = CreateWriter())
        {
            for (int s = 0; s < 4; s++)
            {
                for (int i = 0; i < 5; i++)
                {
                    Write(writer, "k" + ((s + i) % 6), s * 10 + i, s * 10 + i);
                    expected["k" + ((s + i) % 6)] = s * 10 + i;
                }
                if (s < 3) await writer.RolloverAsync();
            }
            await writer.RunMaintenanceAsync();
        }
        var keyFiles = KeyFiles();
        Assert.Equal(3, keyFiles.Length);
        File.Delete(keyFiles[0]);
        File.WriteAllBytes(keyFiles[1], new byte[] { 1, 2, 3 });

        // Readers scan the index instead of missing or damaged key files.
        using (var reader = CreateReader()) AssertSame(expected, await Latest(reader));
        using (var reader = CreateReader()) AssertSame(await Reference(reader, At(15)), await Latest(reader, At(15)));

        File.Delete(Path.Combine(directory, "keys.state"));
        using (var writer = CreateWriter())
        {
            // The state is recreated empty on open and rebuilt (incl. the key files) by the maintenance.
            using (var reader = CreateReader()) AssertSame(expected, await Latest(reader));
            await writer.RunMaintenanceAsync();
            Assert.Equal(3, KeyFiles().Length);
            using (var reader = CreateReader())
            {
                AssertSame(expected, await Latest(reader));
                AssertSame(await Reference(reader, At(15)), await Latest(reader, At(15)));
            }
        }
    }

    [Fact]
    public async Task ConfigurationChange_RebuildsState_AndDisablingDeletesIt()
    {
        using (var writer = CreateWriter(includeType: true))
        {
            Write(writer, "a", 1, 0);
            writer.Append(new Alarm { Sensor = "a", Level = 9, Time = At(1) });
            await writer.RolloverAsync();
            await writer.RunMaintenanceAsync();
        }
        using (var writer = CreateWriter(includeType: false, configure: o => o.UpdateExistingLog = true))
        {
            await writer.RunMaintenanceAsync();
            using var reader = CreateReader();
            Assert.Single(await reader.QueryLatestInfoAsync(new LogQuery()));
        }
        using (CreateWriter(configure: DisableKeyState))
        {
            Assert.False(File.Exists(Path.Combine(directory, "keys.state")));
            using var reader = CreateReader();
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.QueryLatestAsync<Reading>(new LogQuery()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.QuerySeriesAsync<Reading>(new LogQuery()));
        }
    }

    [Fact]
    public async Task Snapshot_ContainsKeyState()
    {
        string snapshot = Path.Combine(root, "snapshot");
        using (var writer = CreateWriter(configure: o => o.Retention.MaxSegmentCount = 1))
        {
            Write(writer, "static", 1, 0);
            await writer.RolloverAsync();
            Write(writer, "a", 1, 1);
            await writer.RolloverAsync();
            Write(writer, "a", 2, 2);
            await writer.RunMaintenanceAsync();
            await writer.CreateSnapshotAsync(snapshot);
        }
        Assert.True(File.Exists(Path.Combine(snapshot, "keys.state")));
        Assert.True(File.Exists(Path.Combine(snapshot, "keys.retired")));
        using var reader = CreateReader(snapshot);
        AssertSame(new Dictionary<string, int> { ["static"] = 1, ["a"] = 2 }, await Latest(reader));
    }

    [Fact]
    public async Task Series_StartsWithLatestValuesBeforePeriod()
    {
        using var writer = CreateWriter();
        Write(writer, "a", 1, 0);
        Write(writer, "b", 1, 1);
        await writer.RolloverAsync();
        Write(writer, "a", 2, 2);
        Write(writer, "c", 1, 3);
        Write(writer, "b", 2, 4);
        Write(writer, "a", 3, 5);
        await writer.FlushAsync();

        using var reader = CreateReader();
        var period = new LogQuery { From = At(3), To = At(5) };
        var series = await reader.QuerySeriesAsync<Reading>(period);
        Assert.Equal(new[] { "b1", "a2", "c1", "b2" }, series.Select(e => e.Payload.Sensor + e.Payload.Value));

        var reverse = await reader.QuerySeriesAsync<Reading>(new LogQuery { From = At(3), To = At(5), Reverse = true, Limit = 3 });
        Assert.Equal(new[] { "b2", "c1", "a2" }, reverse.Select(e => e.Payload.Sensor + e.Payload.Value));
        var limited = await reader.QuerySeriesAsync<Reading>(new LogQuery { From = At(3), Limit = 3 });
        Assert.Equal(new[] { "b1", "a2", "c1" }, limited.Select(e => e.Payload.Sensor + e.Payload.Value));
        var filtered = await reader.QuerySeriesAsync<Reading>(new LogQuery { From = At(3), FieldFilters = new[] { LogFieldFilter.SourceEquals(SensorField, "a") } });
        Assert.Equal(new[] { "a2", "a3" }, filtered.Select(e => e.Payload.Sensor + e.Payload.Value));
        Assert.Equal(6, (await reader.QuerySeriesAsync<Reading>(new LogQuery())).Count);
    }

    [Fact]
    public async Task InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => CreateWriter(configure: o => o.KeyState.KeyFields = new[] { "value" }));
        Assert.Throws<ArgumentException>(() => CreateWriter(configure: o => o.KeyState.KeyFields = new[] { "missing" }));
        Assert.Throws<ArgumentException>(() => CreateWriter(configure: o => o.KeyState.KeyFields = new[] { "sensor", "sensor" }));
        Assert.Throws<ArgumentException>(() => CreateWriter(configure: o => o.KeyState = new LogKeyStatePolicy { IncludeTypeInKey = false }));
        Assert.Throws<ArgumentException>(() => CreateWriter(configure: o => o.KeyState.MaxAge = TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => CreateWriter(configure: o => o.KeyState.MaxRetiredValues = -1));

        using var writer = CreateWriter();
        using var reader = CreateReader();
        await Assert.ThrowsAsync<ArgumentException>(() => reader.QueryLatestAsync<Reading>(new LogQuery { From = At(0) }));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.QueryLatestInfoAsync(new LogQuery { ToId = new LogEntryId(1, 0) }));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.QuerySeriesAsync<Reading>(new LogQuery { FromId = new LogEntryId(1, 0) }));
        Assert.Empty(await reader.QueryLatestAsync<Reading>(null));
    }

    private static LogEntryId Drop(LogWriter writer, string sensor, int minute) =>
        writer.DropKey(new Reading { Sensor = sensor, Time = At(minute) });

    [Fact]
    public async Task DropKey_HidesKeyUntilNewerValue()
    {
        LogEntryId drop;
        using (var writer = CreateWriter())
        {
            Write(writer, "a", 1, 0);
            Write(writer, "b", 1, 1);
            drop = Drop(writer, "a", 2);
            await writer.FlushAsync();

            using (var reader = CreateReader())
            {
                AssertSame(new Dictionary<string, int> { ["b"] = 1 }, await Latest(reader));
                AssertSame(new Dictionary<string, int> { ["a"] = 1, ["b"] = 1 }, await Latest(reader, At(1)));
                Assert.Single(await reader.QueryLatestInfoAsync(new LogQuery()));
                // Normal and series queries return the drop entry.
                var all = await reader.QueryAsync<Reading>(new LogQuery());
                Assert.Equal(new[] { false, false, true }, all.Select(e => e.Info.IsKeyDropped));
                Assert.Equal(drop, all[2].Info.Id);
                var series = await reader.QuerySeriesAsync<Reading>(new LogQuery { From = At(1) });
                Assert.Equal(new[] { "a1", "b1", "a0" }, series.Select(e => e.Payload.Sensor + e.Payload.Value));
                Assert.True(series[2].Info.IsKeyDropped);
                // The series starts without the dropped key.
                Assert.Equal(new[] { "b1" }, (await reader.QuerySeriesAsync<Reading>(new LogQuery { From = At(3) })).Select(e => e.Payload.Sensor + e.Payload.Value));
            }

            // Deleting the drop entry makes the previous value current again.
            Assert.True(await writer.TryDeleteAsync(drop));
            using (var reader = CreateReader()) AssertSame(new Dictionary<string, int> { ["a"] = 1, ["b"] = 1 }, await Latest(reader));
            drop = Drop(writer, "a", 3);
            await writer.RolloverAsync();
            await writer.RunMaintenanceAsync();
        }

        // Survives merge and reopen; a newer value revives the key.
        using (var writer = CreateWriter())
        {
            using (var reader = CreateReader()) AssertSame(new Dictionary<string, int> { ["b"] = 1 }, await Latest(reader));
            Write(writer, "a", 5, 4);
            await writer.FlushAsync();
            using (var reader = CreateReader())
            {
                AssertSame(new Dictionary<string, int> { ["a"] = 5, ["b"] = 1 }, await Latest(reader));
                AssertSame(new Dictionary<string, int> { ["b"] = 1 }, await Latest(reader, At(3)));
            }
        }
    }

    [Fact]
    public async Task DropKey_RequiresKeyStateAndKey()
    {
        using (var writer = CreateWriter())
        {
            Write(writer, "a", 1, 0);
            Assert.Throws<ArgumentException>(() => Drop(writer, null, 1));
            await Assert.ThrowsAsync<ArgumentException>(() => writer.DropKeyAsync(new Reading { Sensor = "", Time = At(1) }));
            await writer.FlushAsync();
            using var reader = CreateReader();
            Assert.Equal(1, await reader.CountAsync(new LogQuery()));
        }
        using (var writer = CreateWriter(configure: DisableKeyState))
        {
            Assert.Throws<InvalidOperationException>(() => Drop(writer, "a", 1));
        }
    }

    [Fact]
    public async Task DropKeyAsync_FollowsQueuedAppends()
    {
        using var writer = CreateWriter();
        var appends = Enumerable.Range(0, 20).Select(i => writer.AppendAsync(new Reading { Sensor = "a", Value = i, Time = At(0) })).ToList();
        var drop = await writer.DropKeyAsync(new Reading { Sensor = "a", Time = At(0) });
        foreach (var append in appends) Assert.True((await append).CompareTo(drop) < 0);
        await writer.FlushAsync();
        using var reader = CreateReader();
        Assert.Empty(await Latest(reader));
    }

    [Fact]
    public async Task MaxAge_OmitsExpiredKeys()
    {
        using (var writer = CreateWriter(configure: o => o.KeyState.MaxAge = TimeSpan.FromMinutes(10)))
        {
            Write(writer, "a", 1, 0);
            Write(writer, "b", 1, 5);
            await writer.RolloverAsync();
            await writer.RunMaintenanceAsync();
            Write(writer, "c", 1, 20);
            await writer.FlushAsync();
            using var reader = CreateReader();
            AssertSame(new Dictionary<string, int> { ["c"] = 1 }, await Latest(reader, At(20)));
            AssertSame(new Dictionary<string, int> { ["b"] = 1 }, await Latest(reader, At(12)));
            AssertSame(new Dictionary<string, int> { ["a"] = 1, ["b"] = 1 }, await Latest(reader, At(10)));
            // Normal queries are not affected.
            Assert.Equal(3, await reader.CountAsync(new LogQuery()));
        }
        // Changing the option rewrites the persisted value; readers follow.
        using (CreateWriter())
        {
            using var reader = CreateReader();
            AssertSame(new Dictionary<string, int> { ["a"] = 1, ["b"] = 1, ["c"] = 1 }, await Latest(reader, At(20)));
        }
    }

    [Fact]
    public async Task MaxAge_UsesNowIfNoTimeIsGiven()
    {
        var now = DateTime.UtcNow;
        using var writer = CreateWriter(configure: o => o.KeyState.MaxAge = TimeSpan.FromHours(1));
        writer.Append(new Reading { Sensor = "old", Value = 1, Time = now.AddHours(-2) });
        writer.Append(new Reading { Sensor = "new", Value = 2, Time = now.AddMinutes(-1) });
        await writer.FlushAsync();
        using var reader = CreateReader();
        AssertSame(new Dictionary<string, int> { ["new"] = 2 }, await Latest(reader));
        AssertSame(new Dictionary<string, int> { ["old"] = 1 }, await Latest(reader, now.AddHours(-1.5)));
    }

    [Fact]
    public async Task Retention_RemovesDroppedKeys_AndPurgesState()
    {
        string statePath = Path.Combine(directory, "keys.state");
        string retiredPath = Path.Combine(directory, "keys.retired");
        long mergedSize;
        using (var writer = CreateWriter())
        {
            Write(writer, "a", 1, 0);
            Write(writer, "b", 1, 1);
            Write(writer, "c", 1, 2);
            await writer.RolloverAsync();
            Drop(writer, "a", 3);
            Write(writer, "c", 2, 4);
            await writer.RolloverAsync();
            Write(writer, "d", 1, 5);
            await writer.RolloverAsync();
            Write(writer, "e", 1, 6);
            await writer.RunMaintenanceAsync();
            mergedSize = new FileInfo(statePath).Length;
        }

        using (var writer = CreateWriter(configure: o => o.Retention.MaxSegmentCount = 1))
        {
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
            // The state only holds keys of the remaining segments (d); a, b and c are answered from the retired values.
            Assert.True(new FileInfo(statePath).Length < mergedSize);
            var retired = File.ReadAllBytes(retiredPath);
            Assert.Equal(-1, IndexOf(retired, System.Text.Encoding.UTF8.GetBytes("\"Sensor\":\"a\"")));
            Assert.NotEqual(-1, IndexOf(retired, System.Text.Encoding.UTF8.GetBytes("\"Sensor\":\"b\"")));

            var expected = new Dictionary<string, int> { ["b"] = 1, ["c"] = 2, ["d"] = 1, ["e"] = 1 };
            using (var reader = CreateReader()) AssertSame(expected, await Latest(reader));

            // A purged key gets a new state entry; older times still resolve to its retired value.
            Write(writer, "b", 9, 7);
            await writer.RolloverAsync();
            await writer.RunMaintenanceAsync();
            using (var reader = CreateReader())
            {
                AssertSame(new Dictionary<string, int> { ["b"] = 9, ["c"] = 2, ["d"] = 1, ["e"] = 1 }, await Latest(reader));
                AssertSame(expected, await Latest(reader, At(6)));
            }
        }
    }

    [Fact]
    public async Task MaxRetiredValues_DropsOldestValues_KeepsKeysOfRemainingLog()
    {
        using var writer = CreateWriter(configure: o =>
        {
            o.KeyState.MaxRetiredValues = 2;
            o.Retention.MaxSegmentCount = 1;
        });
        Write(writer, "a", 1, 0);
        Write(writer, "b", 1, 1);
        Write(writer, "c", 1, 2);
        await writer.RolloverAsync();
        Write(writer, "d", 1, 3);
        await writer.RolloverAsync();
        Write(writer, "a", 2, 4);
        await writer.RolloverAsync();
        Write(writer, "e", 1, 5);
        await writer.FlushAsync();

        // Segments 1 and 2 are removed: of a1, b1, c1, d1 the two newest are kept.
        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        using (var reader = CreateReader())
        {
            AssertSame(new Dictionary<string, int> { ["a"] = 2, ["c"] = 1, ["d"] = 1, ["e"] = 1 }, await Latest(reader));
            // The remaining log knows a only from its newer entry on.
            AssertSame(new Dictionary<string, int> { ["c"] = 1, ["d"] = 1 }, await Latest(reader, At(3)));
        }

        // Deleted values don't take the place of others, even if they are newer: d is dropped before c.
        Assert.True(await writer.TryDeleteAsync(new LogEntryId(2, 0)));
        await writer.RolloverAsync();
        Write(writer, "b", 5, 6);
        await writer.FlushAsync();
        Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
        using (var reader = CreateReader()) AssertSame(new Dictionary<string, int> { ["a"] = 2, ["b"] = 5, ["c"] = 1, ["e"] = 1 }, await Latest(reader));
    }

    [Fact]
    public async Task MaxRetiredValuesZero_KeepsOnlyKeysOfRemainingLog_AlsoAfterReopen()
    {
        using (var writer = CreateWriter(configure: o => o.Retention.MaxSegmentCount = 1))
        {
            Write(writer, "a", 1, 0);
            await writer.RolloverAsync();
            Write(writer, "b", 1, 1);
            await writer.RolloverAsync();
            Write(writer, "c", 1, 2);
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
            await writer.RolloverAsync();
            using var reader = CreateReader();
            AssertSame(new Dictionary<string, int> { ["a"] = 1, ["b"] = 1, ["c"] = 1 }, await Latest(reader));
        }
        // A limit set later applies to earlier retired values with the next removed segment.
        using (var writer = CreateWriter(configure: o => { o.Retention.MaxSegmentCount = 1; o.KeyState.MaxRetiredValues = 0; }))
        {
            Assert.Equal(1, (await writer.RunMaintenanceAsync()).RemovedSegments);
            using var reader = CreateReader();
            AssertSame(new Dictionary<string, int> { ["c"] = 1 }, await Latest(reader));
        }
    }

    [Fact]
    public async Task Retention_RemovesExpiredRetiredValues()
    {
        // Expiry by retention is capped at now, so the timestamps must be in the past.
        var start = DateTime.UtcNow.AddDays(-1);
        string retiredPath = Path.Combine(directory, "keys.retired");
        void WriteAt(LogWriter writer, string sensor, int minute) => writer.Append(new Reading { Sensor = sensor, Value = minute, Time = start.AddMinutes(minute) });
        using var writer = CreateWriter(configure: o =>
        {
            o.KeyState.MaxAge = TimeSpan.FromMinutes(10);
            o.Retention.MaxSegmentCount = 1;
        });
        WriteAt(writer, "a", 0);
        await writer.RolloverAsync();
        WriteAt(writer, "b", 30);
        await writer.RolloverAsync();
        WriteAt(writer, "c", 31);
        await writer.RolloverAsync();
        WriteAt(writer, "d", 32);

        Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        var retired = File.ReadAllBytes(retiredPath);
        // a expired before the oldest remaining entry (b at 30 min); b is still valid at that time.
        Assert.Equal(-1, IndexOf(retired, System.Text.Encoding.UTF8.GetBytes("\"Sensor\":\"a\"")));
        Assert.NotEqual(-1, IndexOf(retired, System.Text.Encoding.UTF8.GetBytes("\"Sensor\":\"b\"")));
        using var reader = CreateReader();
        var at = start.AddMinutes(35);
        AssertSame(new Dictionary<string, int> { ["b"] = 30, ["c"] = 31, ["d"] = 32 }, await Latest(reader, at));
        Assert.Empty(await Latest(reader));
    }
}

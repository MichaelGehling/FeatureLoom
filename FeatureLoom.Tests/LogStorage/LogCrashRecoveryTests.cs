using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>
/// Randomized operation sequences with simulated crashes: the log folder is copied while the writer is open (a process kill between
/// operations), then damaged the way a crash, a power loss or a lost file can (torn tail of the active segment, lost index files or index
/// ends, missing / truncated / corrupt accelerator files, leftover temp files). After reopening, all queries must match a model of the written entries.
/// </summary>
public partial class LogCrashRecoveryTests : LogStorageTestBase
{
    public class Reading
    {
        public string Sensor { get; set; }
        public int Value { get; set; }
        public DateTime Time { get; set; }
    }

    private sealed class Entry
    {
        public LogEntryId Id;
        public string Sensor;
        public int Value;
        public long Second;
        public bool Deleted;
        public bool Drop;
        public bool Removed;
    }

    private const int SensorField = 0;
    private const string KeyStateFileName = "keys.state";
    private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly int[] seeds = Enumerable.Range(0, 12).ToArray();

    private sealed class Run
    {
        public Random Random;
        public LogIndexSchema Schema;
        public bool SecureDelete;
        public Action<LogStorageOptions> Configure;
        public string Directory;
        public LogWriter Writer;
        // Called at the step boundaries of a maintenance pass.
        public Action MaintenanceStep;
        // Existing segment whose values were already retired by an interrupted removal; 0 = none.
        public uint RetiredSegment;
        public readonly List<Entry> Entries = new List<Entry>();
        public int NextValue;
        public long NextSecond;
    }

    private string NewDirectory() => Path.Combine(root, Guid.NewGuid().ToString("N"));

    private static LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema, string dir)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(dir));
        registry.Register(new LogPayloadType<Reading>(name: "reading").Timestamp(r => r.Time).Field("sensor", r => r.Sensor).Field("value", r => (ulong)r.Value));
        return registry;
    }

    private static LogWriter CreateWriter(Run run)
    {
        var options = new LogStorageOptions
        {
            Directory = run.Directory,
            Schema = run.Schema,
            Flush = new LogFlushPolicy { FlushToDisk = false },
            Rotation = { MaxSegmentAge = null },
            Maintenance = { AutoRun = false },
            KeyState = new LogKeyStatePolicy { KeyFields = new[] { "sensor" } }
        };
        run.Configure(options);
        if (options.Retention.MaxSegmentCount != null)
        {
            // Never removes anything; asked for the free space between the key state merge and the first removal.
            options.Retention.MinFreeDiskSpace = 0;
            options.Retention.FreeDiskSpaceProvider = _ =>
            {
                run.MaintenanceStep?.Invoke();
                return long.MaxValue;
            };
        }
        var writer = new LogWriter(options, CreateRegistry(run.Schema, run.Directory));
        writer.SegmentEvents.ProcessMessage<LogSegmentEvent>(_ => run.MaintenanceStep?.Invoke());
        return writer;
    }

    /// <remarks>
    /// The seeds run in parallel (each on its own folders), because test cases of this assembly run one after another. To debug a failure,
    /// reduce <see cref="seeds"/> to the reported seed.
    /// </remarks>
    [Fact]
    public async Task RandomOperations_WithCrashes_RecoverConsistently()
    {
        var failures = new ConcurrentQueue<string>();
        await Task.WhenAll(seeds.Select(seed => Task.Run(async () =>
        {
            try
            {
                await RunRandomOperations(seed);
            }
            catch (Exception e)
            {
                failures.Enqueue($"Seed {seed}: {e}");
            }
        })));
        Assert.True(failures.IsEmpty, string.Join("\n\n", failures));
    }

    private async Task RunRandomOperations(int seed)
    {
        var random = new Random(seed);
        // Handle fields require full headers.
        var (headerMode, framing) = random.Next(3) switch
        {
            0 => (LogHeaderMode.Full, LogRecordFraming.Binary),
            1 => (LogHeaderMode.FullReadable, LogRecordFraming.Binary),
            _ => (LogHeaderMode.Full, LogRecordFraming.Text)
        };
        bool compress = random.Next(2) == 0;
        bool compressIndex = compress && random.Next(2) == 0;
        bool secureDelete = random.Next(2) == 0;
        int? maxSegmentCount = random.Next(3) == 0 ? (int?)null : 2 + random.Next(3);
        long maxSegmentSize = 1024 + random.Next(4096);
        // Threshold 0 recompacts on every pass.
        double recompactThreshold = random.Next(2) == 0 ? 0 : 0.25;
        var run = new Run
        {
            Random = random,
            SecureDelete = secureDelete,
            Schema = new LogIndexSchema(
                fields: new[] { new LogFieldDefinition("sensor", LogFieldKind.Handle, 4), new LogFieldDefinition("value", LogFieldKind.Raw, 4) },
                typeIdSize: 1,
                headerMode: headerMode,
                framing: framing),
            Configure = o =>
            {
                o.Rotation.MaxSegmentSize = maxSegmentSize;
                o.Retention.MaxSegmentCount = maxSegmentCount;
                o.Maintenance.SecureDelete = secureDelete;
                o.Maintenance.CompressAfter = compress ? TimeSpan.Zero : (TimeSpan?)null;
                o.Maintenance.CompressIndex = compressIndex;
                o.Maintenance.RecompactThreshold = recompactThreshold;
            },
            Directory = NewDirectory()
        };
        string context = $"seed {seed}, {headerMode}, {framing}, compress {compress}/{compressIndex}, secure delete {secureDelete}, max segments {maxSegmentCount}, size {maxSegmentSize}, recompact {recompactThreshold}";
        run.Writer = CreateWriter(run);
        try
        {
            for (int step = 0; step < 120; step++)
            {
                int op = random.Next(100);
                string action;
                if (op < 35)
                {
                    action = "append";
                    Append(run, false);
                }
                else if (op < 45)
                {
                    action = "append many";
                    var batch = Enumerable.Range(0, 1 + random.Next(6)).Select(_ => NewReading(run)).ToList();
                    var ids = run.Writer.AppendMany(batch);
                    for (int i = 0; i < batch.Count; i++) Track(run, ids[i], batch[i], false);
                }
                else if (op < 52)
                {
                    action = "append async";
                    var batch = Enumerable.Range(0, 1 + random.Next(6)).Select(_ => NewReading(run)).ToList();
                    var ids = await Task.WhenAll(batch.Select(r => run.Writer.AppendAsync(r)));
                    for (int i = 0; i < batch.Count; i++) Track(run, ids[i], batch[i], false);
                }
                else if (op < 58)
                {
                    action = "drop key";
                    Append(run, true);
                }
                else if (op < 68)
                {
                    action = "delete";
                    var candidates = run.Entries.Where(e => !e.Deleted && !e.Removed).ToList();
                    if (candidates.Count == 0) continue;
                    if (random.Next(2) == 0)
                    {
                        var entry = candidates[random.Next(candidates.Count)];
                        Assert.True(await run.Writer.TryDeleteAsync(entry.Id), $"{context}, step {step}: delete {entry.Id}");
                        entry.Deleted = true;
                    }
                    else
                    {
                        action = "delete many";
                        var batch = candidates.OrderBy(_ => random.Next()).Take(1 + random.Next(8)).ToList();
                        // The already deleted entry must not be counted.
                        var ids = batch.Concat(run.Entries.Where(e => e.Deleted).Take(1)).Select(e => e.Id).ToList();
                        int deleted = await run.Writer.TryDeleteManyAsync(ids);
                        Assert.True(deleted == batch.Count, $"{context}, step {step}: deleted {deleted} of {string.Join(", ", ids)}");
                        foreach (var entry in batch) entry.Deleted = true;
                    }
                }
                else if (op < 74)
                {
                    action = "rollover";
                    await run.Writer.RolloverAsync();
                }
                else if (op < 81)
                {
                    action = "maintenance";
                    await run.Writer.RunMaintenanceAsync();
                    MarkRemoved(run);
                }
                else if (op < 84)
                {
                    action = "crash in maintenance";
                    await CrashInMaintenance(run, 3, $"{context}, step {step}");
                }
                else if (op < 88)
                {
                    action = "reopen";
                    run.Writer.Dispose();
                    run.Writer = CreateWriter(run);
                }
                else if (op < 93)
                {
                    action = "verify";
                }
                else
                {
                    action = "crash";
                    await CrashAndRecover(run);
                }
                // Verifying opens a reader and runs five queries (the main cost); plain appends are only verified sometimes.
                if (op >= 52 || random.Next(3) == 0) await Verify(run, $"{context}, step {step} ({action})");
            }
            await run.Writer.RunMaintenanceAsync();
            MarkRemoved(run);
            await Verify(run, $"{context}, final");
        }
        finally
        {
            run.Writer.Dispose();
        }
    }

    private static Reading NewReading(Run run) =>
        new Reading { Sensor = "s" + run.Random.Next(10), Value = run.NextValue++, Time = T0.AddSeconds(run.NextSecond++) };

    private static void Append(Run run, bool drop)
    {
        var reading = NewReading(run);
        var id = drop ? run.Writer.DropKey(reading) : run.Writer.Append(reading);
        Track(run, id, reading, drop);
    }

    private static void Track(Run run, LogEntryId id, Reading reading, bool drop)
    {
        // Ids of entries lost in a crash are used again.
        run.Entries.RemoveAll(e => e.Id == id);
        run.Entries.Add(new Entry { Id = id, Sensor = reading.Sensor, Value = reading.Value, Second = (long)(reading.Time - T0).TotalSeconds, Drop = drop });
    }

    private static uint[] Sequences(string dir) =>
        Directory.GetFiles(dir, LogSegmentFiles.IndexSearchPattern)
            .Select(f => LogSegmentFiles.TryParseSequence(Path.GetFileName(f), out uint s) ? s : throw new InvalidDataException(f))
            .OrderBy(s => s).ToArray();

    private static void MarkRemoved(Run run)
    {
        uint first = Sequences(run.Directory)[0];
        foreach (var entry in run.Entries)
        {
            if (entry.Id.SegmentSequence < first) entry.Removed = true;
        }
    }

    /// <summary>Copies the folder of the open writer (a process kill between operations), damages the copy and continues on it.</summary>
    private async Task CrashAndRecover(Run run)
    {
        var random = run.Random;
        string crashed = NewDirectory();
        Directory.CreateDirectory(crashed);
        foreach (var file in Directory.GetFiles(run.Directory))
        {
            if (Path.GetFileName(file) == LogWriter.WriterLockFileName) continue;
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(Path.Combine(crashed, Path.GetFileName(file)), FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(output);
        }
        run.Writer.Dispose();
        run.Directory = crashed;

        uint active = Sequences(crashed).Last();
        bool torn = random.Next(2) == 0;
        // First entry per segment whose index record was lost and is restored from the segment file.
        var lostIndexes = new Dictionary<uint, uint>();
        if (torn) TearActiveTail(run, crashed, lostIndexes);
        if (random.Next(3) == 0) DamageIndexFile(random, crashed, active, torn, lostIndexes);
        if (random.Next(2) == 0) DamageOptionalFiles(random, crashed);
        if (random.Next(3) == 0) AddLeftoverTempFiles(random, crashed);

        run.Writer = CreateWriter(run);
        if (!torn && lostIndexes.Count == 0) return;

        using var reader = new LogReader(crashed, CreateRegistry(run.Schema, crashed));
        var present = await reader.QueryAsync<Reading>(new LogQuery());
        // The deleted flag is only stored in the index; without it, only entries whose content was zeroed stay deleted.
        var presentIds = new HashSet<LogEntryId>(present.Select(e => e.Info.Id));
        foreach (var entry in run.Entries)
        {
            if (entry.Deleted && lostIndexes.TryGetValue(entry.Id.SegmentSequence, out uint first) && entry.Id.EntryIndex >= first && presentIds.Contains(entry.Id))
            {
                Assert.False(run.SecureDelete, $"Secure-deleted entry {entry.Id} came back.");
                entry.Deleted = false;
            }
        }
        if (!torn) return;

        // The torn active segment keeps a prefix of its entries; later entries of the model are lost. Deleted entries at its end may still
        // exist and can come back with a later loss of the index.
        uint kept = present.Where(e => e.Info.Id.SegmentSequence == active).Select(e => e.Info.Id.EntryIndex + 1).DefaultIfEmpty(0u).Max();
        run.Entries.RemoveAll(e => e.Id.SegmentSequence == active && e.Id.EntryIndex >= kept && !e.Deleted);
    }

    // Loses a whole index file, its header, or the end of an uncompressed one. The segment files stay intact, so everything can be restored.
    private static void DamageIndexFile(Random random, string dir, uint active, bool activeTorn, Dictionary<uint, uint> lostIndexes)
    {
        var sequences = Sequences(dir);
        // The oldest one counts as a leftover of the retention if its index is missing.
        uint sequence = random.Next(2) == 0 || sequences.Length < 3 ? active : sequences[1 + random.Next(sequences.Length - 2)];
        string indexFile = Directory.GetFiles(dir, LogSegmentFiles.GetIndexSearchPattern(sequence)).Single();
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        if (sequence == active && (activeTorn || new FileInfo(segmentFile).Length == 0)) return;
        lostIndexes[sequence] = 0;
        if (random.Next(2) == 0)
        {
            File.Delete(indexFile);
            return;
        }
        // Closed segments are only checked from the last one down to the first intact one.
        if (sequence != active && sequence != sequences[sequences.Length - 2]) return;
        using var stream = new FileStream(indexFile, FileMode.Open, FileAccess.ReadWrite);
        var header = LogIndexFileHeader.Read(stream);
        int headerSize = (int)stream.Position;
        long count = header.CompressedRecords ? 0 : (stream.Length - headerSize) / header.Schema.RecordSize;
        if (count == 0 || random.Next(2) == 0)
        {
            stream.Position = random.Next(headerSize);
            int value = stream.ReadByte();
            stream.Position--;
            // Not in the version field: files of other versions are never replaced.
            if (stream.Position == 4 || stream.Position == 5) return;
            stream.WriteByte((byte)(value ^ (1 + random.Next(255))));
            return;
        }
        long length = stream.Length;
        stream.SetLength(headerSize + random.Next((int)count) * (long)header.Schema.RecordSize + random.Next(header.Schema.RecordSize));
        if (random.Next(2) == 0) stream.SetLength(length);
    }

    private static void TearActiveTail(Run run, string dir, Dictionary<uint, uint> lostIndexes)
    {
        var random = run.Random;
        string indexFile = Directory.GetFiles(dir, LogSegmentFiles.IndexSearchPattern).OrderBy(f => f, StringComparer.Ordinal).Last();
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        var index = File.ReadAllBytes(indexFile);
        int headerSize;
        using (var stream = new MemoryStream(index)) headerSize = LogIndexFileHeader.Read(stream).ToBytes().Length;
        int recordSize = run.Schema.RecordSize;
        int count = (index.Length - headerSize) / recordSize;
        if (count == 0) return;
        if (random.Next(2) == 0)
        {
            int keep = random.Next(count + 1);
            int partial = keep < count && random.Next(2) == 0 ? random.Next(recordSize) : 0;
            Truncate(indexFile, headerSize + (long)keep * recordSize + partial);
            lostIndexes[Sequences(dir).Last()] = (uint)keep;
            // A power loss can keep the length, but not the content.
            if (random.Next(2) == 0)
            {
                using var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Write);
                stream.SetLength(index.Length);
            }
        }
        if (random.Next(2) == 0)
        {
            long first = (long)LogIndexRecordCodec.ReadPosition(run.Schema, index, headerSize);
            long length = new FileInfo(segmentFile).Length;
            Truncate(segmentFile, first + (long)(random.NextDouble() * (length - first)));
        }
        string zoneMap = Path.ChangeExtension(indexFile, LogSegmentFiles.ZoneMapExtension);
        if (File.Exists(zoneMap) && random.Next(2) == 0) Truncate(zoneMap, (long)(random.NextDouble() * new FileInfo(zoneMap).Length));
    }

    private static void Truncate(string file, long length)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Write);
        if (length < stream.Length) stream.SetLength(length);
    }

    // Accelerator / hint files: their loss or damage must never change query results.
    private static void DamageOptionalFiles(Random random, string dir)
    {
        var candidates = Directory.GetFiles(dir).Where(f =>
        {
            string name = Path.GetFileName(f);
            return name.EndsWith(LogSegmentFiles.ZoneMapExtension) || name.EndsWith(LogSegmentFiles.KeyFileExtension)
                || name == LogSegmentSummaryFile.FileName || name == KeyStateFileName || name == LogWriter.CompactionJournalFileName;
        }).ToList();
        int damages = 1 + random.Next(3);
        for (int i = 0; i < damages && candidates.Count > 0; i++)
        {
            string file = candidates[random.Next(candidates.Count)];
            var data = File.ReadAllBytes(file);
            switch (random.Next(3))
            {
                case 0:
                    File.Delete(file);
                    candidates.Remove(file);
                    break;
                case 1:
                    Truncate(file, random.Next(data.Length + 1));
                    break;
                default:
                    if (data.Length == 0) break;
                    data[random.Next(data.Length)] ^= (byte)(1 + random.Next(255));
                    File.WriteAllBytes(file, data);
                    break;
            }
        }
    }

    // Leftovers of interrupted file replacements: only a valid temp file of a missing / invalid original may be used.
    private static void AddLeftoverTempFiles(Random random, string dir)
    {
        string state = Path.Combine(dir, KeyStateFileName);
        if (File.Exists(state))
        {
            var data = File.ReadAllBytes(state);
            int length = random.Next(2) == 0 ? data.Length : random.Next(data.Length);
            File.WriteAllBytes(state + LogCompressedSegment.TempExtension, data.Take(length).ToArray());
        }
        var keyFiles = Directory.GetFiles(dir, LogSegmentFiles.Prefix + ".*" + LogSegmentFiles.KeyFileExtension);
        if (keyFiles.Length > 0)
        {
            var junk = new byte[random.Next(64)];
            random.NextBytes(junk);
            File.WriteAllBytes(keyFiles[random.Next(keyFiles.Length)] + LogCompressedSegment.TempExtension, junk);
        }
    }

    /// <summary>Latest undeleted entry per key at <paramref name="second"/>; keys whose latest entry is a drop entry are omitted.</summary>
    private static List<Entry> ExpectedLatest(Run run, long second, string sensor = null)
    {
        var result = new List<Entry>();
        foreach (var group in run.Entries.Where(e => !e.Deleted && e.Second <= second && (sensor == null || e.Sensor == sensor)).GroupBy(e => e.Sensor))
        {
            var last = group.OrderBy(e => e.Id).Last();
            if (!last.Drop) result.Add(last);
        }
        return result.OrderBy(e => e.Id).ToList();
    }

    private static void AssertEntries(IEnumerable<Entry> expected, IReadOnlyList<LogEntry<Reading>> actual, string context)
    {
        var expectedText = expected.Select(e => $"{e.Id}:{e.Sensor}={e.Value}{(e.Drop ? " drop" : "")}").ToList();
        var actualText = actual.Select(e => $"{e.Info.Id}:{e.Payload.Sensor}={e.Payload.Value}{(e.Info.IsKeyDropped ? " drop" : "")}").ToList();
        if (!expectedText.SequenceEqual(actualText))
        {
            Assert.Fail($"{context}\nexpected: {string.Join(", ", expectedText)}\nactual:   {string.Join(", ", actualText)}");
        }
    }

    private static async Task<List<LogEntry<Reading>>> ReadBatches(LogReader reader, LogQuery query)
    {
        var result = new List<LogEntry<Reading>>();
        LogEntryId? position = null;
        while (true)
        {
            var batch = await reader.ReadBatchAsync<Reading>(query, position);
            result.AddRange(batch.Entries);
            if (!batch.HasMore) return result;
            position = batch.Continuation;
        }
    }

    private static async Task Verify(Run run, string context)
    {
        var random = run.Random;
        using var reader = new LogReader(run.Directory, CreateRegistry(run.Schema, run.Directory));
        var live = run.Entries.Where(e => !e.Removed && !e.Deleted).OrderBy(e => e.Id).ToList();
        AssertEntries(live, await reader.QueryAsync<Reading>(new LogQuery()), context + ": all");
        AssertEntries(ExpectedLatest(run, long.MaxValue), await reader.QueryLatestAsync<Reading>(new LogQuery()), context + ": latest");

        int batchSize = 1 + live.Count % 60;
        AssertEntries(live, await ReadBatches(reader, new LogQuery { Limit = batchSize }), $"{context}: batches of {batchSize}");
        AssertEntries(live.AsEnumerable().Reverse(), await ReadBatches(reader, new LogQuery { Limit = batchSize, Reverse = true }), $"{context}: reverse batches of {batchSize}");
        Assert.True(live.GroupBy(e => e.Sensor).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}: {g.Count()}")
            .SequenceEqual((await reader.CountByFieldAsync(SensorField, new LogQuery())).Select(c => c.ToString())), context + ": count by sensor");
        Assert.True(live.GroupBy(e => T0.AddSeconds(e.Second / 10 * 10)).OrderBy(g => g.Key).Select(g => (g.Key, (long)g.Count()))
            .SequenceEqual((await reader.CountByTimeAsync(TimeSpan.FromSeconds(10), new LogQuery())).Select(c => (c.Start, c.Count))), context + ": count by time");

        string sensor = "s" + random.Next(10);
        var filter = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(SensorField, sensor) } };
        AssertEntries(ExpectedLatest(run, long.MaxValue, sensor), await reader.QueryLatestAsync<Reading>(filter), context + ": latest " + sensor);

        // Values of removed segments are only known from the newest removed entry on (retired values).
        // An interrupted removal has the same effect while the segment still exists: keys may be missing, but nothing else is returned.
        long boundary = run.Entries.Where(e => e.Removed || e.Id.SegmentSequence <= run.RetiredSegment).Select(e => e.Second).DefaultIfEmpty(-1).Max();
        foreach (long second in run.Entries.Where(e => !e.Removed && e.Second < boundary).Select(e => e.Second))
        {
            var known = new HashSet<LogEntryId>(ExpectedLatest(run, second).Select(e => e.Id));
            var latest = await reader.QueryLatestAsync<Reading>(new LogQuery(), T0.AddSeconds(second));
            Assert.True(latest.All(e => known.Contains(e.Info.Id)), $"{context}: wrong latest at {second}");
        }
        var times = run.Entries.Select(e => e.Second).Where(s => s >= boundary).Distinct().ToList();
        if (times.Count == 0) return;
        long at = times[random.Next(times.Count)];
        AssertEntries(ExpectedLatest(run, at), await reader.QueryLatestAsync<Reading>(new LogQuery(), T0.AddSeconds(at)), $"{context}: latest at {at}");

        long from = at + 1;
        var series = ExpectedLatest(run, from - 1).Concat(live.Where(e => e.Second >= from)).OrderBy(e => e.Id);
        AssertEntries(series, await reader.QuerySeriesAsync<Reading>(new LogQuery { From = T0.AddSeconds(from) }), $"{context}: series from {from}");
    }
}

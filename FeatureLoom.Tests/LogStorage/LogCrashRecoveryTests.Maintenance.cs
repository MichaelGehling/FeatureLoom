using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Crashes inside a maintenance pass. The folder is captured at the step boundaries of the pass (segment events, free disk space query).
// The states in between are derived from two consecutive captures and the write order of FileFormats.md §12: one change after the other,
// with incomplete and complete temp files before a replacement and torn content where files are written in place.
public partial class LogCrashRecoveryTests
{
    private const string RetiredValuesFileName = "keys.retired";

    private sealed class CrashState
    {
        public string Name;
        public Dictionary<string, byte[]> Files;
        public uint RetiredSegment;
        // Entries whose deletion the state contains, although the model of the source run doesn't have it yet.
        public IReadOnlyList<LogEntryId> Deleted = Array.Empty<LogEntryId>();
    }

    private const string ArchiveFolderName = "archive";
    private const string HandleTableFileName = "handles.tbl";

    public static IEnumerable<object[]> MaintenanceCrashConfigurations()
    {
        // Secure delete and the framing alternate to limit the run time; the fuzz test covers the other combinations.
        yield return new object[] { true, false, null, LogRecordFraming.Text, false };
        yield return new object[] { false, false, 3, LogRecordFraming.Binary, false };
        yield return new object[] { false, true, null, LogRecordFraming.Binary, false };
        yield return new object[] { true, true, 3, LogRecordFraming.Text, false };
        yield return new object[] { false, true, 3, LogRecordFraming.Binary, true };
        yield return new object[] { true, false, 3, LogRecordFraming.Text, true };
    }

    [Theory]
    [MemberData(nameof(MaintenanceCrashConfigurations))]
    public async Task CrashAtEveryMaintenanceStep_RecoversConsistently(bool secureDelete, bool compress, int? maxSegmentCount, LogRecordFraming framing, bool archive)
    {
        var random = new Random(1);
        var run = new Run
        {
            Random = random,
            SecureDelete = secureDelete,
            Schema = new LogIndexSchema(
                fields: new[] { new LogFieldDefinition("sensor", LogFieldKind.Handle, 4), new LogFieldDefinition("value", LogFieldKind.Raw, 4) },
                typeIdSize: 1,
                headerMode: LogHeaderMode.Full,
                framing: framing),
            Configure = o =>
            {
                o.Retention.MaxSegmentCount = maxSegmentCount;
                if (archive) o.Retention.ArchiveDirectory = Path.Combine(o.Directory, ArchiveFolderName);
                o.Maintenance.SecureDelete = secureDelete;
                o.Maintenance.CompressAfter = compress ? TimeSpan.Zero : (TimeSpan?)null;
                o.Maintenance.CompressIndex = compress;
                o.Maintenance.RecompactThreshold = 0;
            },
            Directory = NewDirectory()
        };
        run.Writer = CreateWriter(run);
        try
        {
            // The second pass finds compressed segments, linked key files and retired values of the first one.
            for (int pass = 1; pass <= 2; pass++)
            {
                for (int segment = 0; segment < 5; segment++)
                {
                    for (int i = 0; i < 12; i++) Append(run, random.Next(10) == 0);
                    await run.Writer.RolloverAsync();
                }
                Append(run, false);
                var deleted = run.Entries.Where(e => !e.Removed && !e.Deleted).OrderBy(_ => random.Next()).Take(12).ToList();
                Assert.Equal(deleted.Count, await run.Writer.TryDeleteManyAsync(deleted.Select(e => e.Id)));
                foreach (var entry in deleted) entry.Deleted = true;

                int states = await CrashInMaintenance(run, int.MaxValue, $"pass {pass}");
                Assert.True(states > 10, $"Only {states} crash states.");
            }
        }
        finally
        {
            run.Writer.Dispose();
        }
    }

    /// <summary>
    /// Runs a maintenance pass and checks up to <paramref name="maxStates"/> randomly chosen states a crash during the pass can leave.
    /// Continues on the last one of them. Returns the number of possible states.
    /// </summary>
    private async Task<int> CrashInMaintenance(Run run, int maxStates, string context)
    {
        var captures = new List<Dictionary<string, byte[]>> { Capture(run.Directory) };
        run.MaintenanceStep = () => captures.Add(Capture(run.Directory));
        await run.Writer.RunMaintenanceAsync();
        run.MaintenanceStep = null;
        captures.Add(Capture(run.Directory));
        run.Writer.Dispose();

        var states = new List<CrashState> { new CrashState { Name = "before the pass", Files = captures[0] } };
        for (int i = 1; i < captures.Count; i++) AddStatesBetween(run.Random, captures[i - 1], captures[i], $"step {i}", states);
        await RecoverStates(run, states, maxStates, context);
        return states.Count;
    }

    /// <summary>Checks up to <paramref name="maxStates"/> randomly chosen states and continues on the last one of them. The writer must be closed.</summary>
    private async Task RecoverStates(Run run, List<CrashState> states, int maxStates, string context)
    {
        var chosen = maxStates >= states.Count ? states : states.OrderBy(_ => run.Random.Next()).Take(maxStates).ToList();
        // In parallel: every state has its own folder and random numbers.
        var recoveries = chosen.Select((state, i) => (State: state, Seed: run.Random.Next(), IsLast: i == chosen.Count - 1)).ToList();
        var recovered = await Task.WhenAll(recoveries.Select(r => Task.Run(async () =>
        {
            var result = await RecoverFrom(run, r.State, r.Seed, $"{context}, crash state '{r.State.Name}'");
            if (!r.IsLast) result.Writer.Dispose();
            return result;
        })));
        var last = recovered[recovered.Length - 1];
        run.Directory = last.Directory;
        run.Writer = last.Writer;
        // Both runs have the same configuration, but the writer reports its steps to the run it was created for.
        last.MaintenanceStep = () => run.MaintenanceStep?.Invoke();
        run.Entries.Clear();
        run.Entries.AddRange(last.Entries);
    }

    private async Task<Run> RecoverFrom(Run source, CrashState state, int seed, string context)
    {
        var run = new Run
        {
            Random = new Random(seed),
            RetiredSegment = state.RetiredSegment,
            Schema = source.Schema,
            SecureDelete = source.SecureDelete,
            Configure = source.Configure,
            Directory = NewDirectory(),
            NextValue = source.NextValue,
            NextSecond = source.NextSecond
        };
        run.Entries.AddRange(source.Entries.Select(e => new Entry { Id = e.Id, Sensor = e.Sensor, Value = e.Value, Second = e.Second, Deleted = e.Deleted, Drop = e.Drop, Removed = e.Removed }));
        foreach (var entry in run.Entries.Where(e => state.Deleted.Contains(e.Id))) entry.Deleted = true;
        Directory.CreateDirectory(run.Directory);
        foreach (var file in state.Files)
        {
            string path = Path.Combine(run.Directory, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, file.Value);
        }
        MarkRemoved(run);

        // Readers of other processes see the same states while the pass is running.
        await Verify(run, context + ", before recovery");
        run.Writer = CreateWriter(run);
        try
        {
            var files = Directory.GetFiles(run.Directory);
            Assert.DoesNotContain(files, file => file.EndsWith(LogCompressedSegment.TempExtension));
            foreach (var segment in files.Where(file => file.EndsWith(LogSegmentFiles.SegmentExtension)))
            {
                Assert.False(files.Any(file => file.StartsWith(segment + ".")), $"{context}: redundant data file {segment}");
            }
            await Verify(run, context + ", recovered");
            if (run.SecureDelete) AssertDeletedContentIsGone(run, state.Deleted, context);
            // The interrupted work is done by the next pass.
            await run.Writer.RunMaintenanceAsync();
            MarkRemoved(run);
            run.RetiredSegment = 0;
            await Verify(run, context + ", next pass");
            await VerifyArchive(run, context + ", next pass");
            return run;
        }
        catch
        {
            run.Writer.Dispose();
            throw;
        }
    }

    private static Dictionary<string, byte[]> Capture(string dir)
    {
        var files = new Dictionary<string, byte[]>();
        foreach (var file in Directory.GetFiles(dir))
        {
            string name = Path.GetFileName(file);
            if (name != LogWriter.WriterLockFileName) files.Add(name, ReadShared(file));
        }
        string archive = Path.Combine(dir, ArchiveFolderName);
        if (Directory.Exists(archive))
        {
            foreach (var file in Directory.GetFiles(archive)) files.Add(Path.Combine(ArchiveFolderName, Path.GetFileName(file)), ReadShared(file));
        }
        return files;
    }

    private static void AddStatesBetween(Random random, Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, string context, List<CrashState> states)
    {
        var changed = before.Keys.Union(after.Keys)
            // Archived segment files are handled together with the file they were moved from.
            .Where(name => !name.StartsWith(Path.Combine(ArchiveFolderName, LogSegmentFiles.Prefix + ".")))
            .Where(name => !before.TryGetValue(name, out var old) || !after.TryGetValue(name, out var current) || !old.AsSpan().SequenceEqual(current))
            .ToList();
        bool indexCompressed = changed.Any(name => name.EndsWith(LogSegmentFiles.IndexExtension) && after.ContainsKey(name));
        // At most one segment is removed between two captures, its values are retired first.
        uint removedSegment = changed.Where(name => name.EndsWith(LogSegmentFiles.IndexExtension) && !after.ContainsKey(name))
            .Select(name => LogSegmentFiles.TryParseSequence(name, out uint sequence) ? sequence : throw new InvalidDataException(name))
            .SingleOrDefault();
        uint retiredSegment = 0;
        var current = before;
        foreach (var name in changed.OrderBy(name => GetWriteOrder(name, before, after, indexCompressed)).ThenBy(name => name, StringComparer.Ordinal))
        {
            void Add(string description, Action<Dictionary<string, byte[]>> change)
            {
                current = new Dictionary<string, byte[]>(current);
                change(current);
                states.Add(new CrashState { Name = $"{context}: {name} {description}", Files = current, RetiredSegment = retiredSegment });
            }

            string archived = Path.Combine(ArchiveFolderName, name);
            if (!after.TryGetValue(name, out var content))
            {
                if (after.TryGetValue(archived, out content) && !before.ContainsKey(archived))
                {
                    // Within a volume a move is atomic, across volumes the file is copied and then deleted.
                    Add("copied partially", files => files[archived] = content.Take(random.Next(content.Length)).ToArray());
                    Add("copied", files => files[archived] = content);
                }
                Add("deleted", files => files.Remove(name));
                continue;
            }
            before.TryGetValue(name, out var old);
            bool appended = name == LogSegmentSummaryFile.FileName && old != null && content.AsSpan().StartsWith(old);
            if (appended || name == LogWriter.CompactionJournalFileName)
            {
                int start = appended ? old.Length : 0;
                Add("torn", files => files[name] = content.Take(start + random.Next(content.Length - start)).ToArray());
                Add("written", files => files[name] = content);
                continue;
            }
            string temp = name + LogCompressedSegment.TempExtension;
            Add("temp file incomplete", files => files[temp] = content.Take(random.Next(content.Length)).ToArray());
            // On open, a complete temp file replaces a missing original.
            if (name == RetiredValuesFileName && old == null) retiredSegment = removedSegment;
            Add("temp file complete", files => files[temp] = content);
            if (name == RetiredValuesFileName) retiredSegment = removedSegment;
            Add("replaced", files =>
            {
                files.Remove(temp);
                files[name] = content;
            });
        }
    }

    // Order of the changes between two step boundaries (FileFormats.md §12).
    private static int GetWriteOrder(string name, Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, bool indexCompressed)
    {
        bool deleted = !after.ContainsKey(name);
        // Without index compression, a changed summary file was compacted after a retention.
        if (name == LogSegmentSummaryFile.FileName) return indexCompressed ? 13 : 1;
        if (name == KeyStateFileName) return 2;
        // Metadata of the archive, before its first segment.
        if (name == Path.Combine(ArchiveFolderName, LogSchemaFile.FileName)) return 3;
        if (name == Path.Combine(ArchiveFolderName, LogPayloadTypeMap.FileName)) return 4;
        if (name == Path.Combine(ArchiveFolderName, HandleTableFileName)) return 5;
        if (name == RetiredValuesFileName) return 6;
        if (name == LogWriter.CompactionJournalFileName) return 15;
        if (!name.StartsWith(LogSegmentFiles.Prefix + ".")) throw new InvalidDataException($"Unexpected change of {name}.");
        if (deleted)
        {
            if (name.EndsWith(LogSegmentFiles.IndexExtension)) return 7;
            // segment.<seq>.<start>.idx
            string indexFile = string.Join(".", name.Split('.').Take(3)) + LogSegmentFiles.IndexExtension;
            if (!after.ContainsKey(indexFile)) return 8;
            // Replaced by the compressed file.
            if (name.EndsWith(LogSegmentFiles.SegmentExtension)) return 11;
        }
        else
        {
            if (name.EndsWith(LogSegmentFiles.KeyFileExtension)) return 0;
            if (name.EndsWith(LogSegmentFiles.IndexExtension) && before.ContainsKey(name)) return 12;
            if (name.Contains(LogSegmentFiles.SegmentExtension + ".")) return before.ContainsKey(name) ? 14 : 10;
        }
        throw new InvalidDataException($"Unexpected change of {name}.");
    }
}

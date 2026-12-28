using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Crashes inside a delete in a closed segment, and checks of the archive. A delete has no observable steps, so its states are derived from
// the folder before and after it, the ids and the write order of FileFormats.md §6.6 and §12.
public partial class LogCrashRecoveryTests
{
    private const uint DeleteSegment = 2;

    public static IEnumerable<object[]> DeleteCrashConfigurations()
    {
        // compress, segment written with secure delete, deleted with secure delete, framing
        yield return new object[] { false, false, false, LogRecordFraming.Binary };
        yield return new object[] { true, false, false, LogRecordFraming.Text };
        yield return new object[] { false, true, true, LogRecordFraming.Binary };
        yield return new object[] { false, true, true, LogRecordFraming.Text };
        yield return new object[] { true, true, true, LogRecordFraming.Binary };
        yield return new object[] { false, false, true, LogRecordFraming.Text };
        yield return new object[] { true, false, true, LogRecordFraming.Binary };
    }

    [Theory]
    [MemberData(nameof(DeleteCrashConfigurations))]
    public async Task CrashInDeleteOfClosedSegment_RecoversConsistently(bool compress, bool writtenSecure, bool secureDelete, LogRecordFraming framing)
    {
        var run = new Run
        {
            Random = new Random(2),
            SecureDelete = writtenSecure,
            Schema = new LogIndexSchema(
                fields: new[] { new LogFieldDefinition("sensor", LogFieldKind.Handle, 4), new LogFieldDefinition("value", LogFieldKind.Raw, 4) },
                typeIdSize: 1,
                headerMode: LogHeaderMode.Full,
                framing: framing),
            Directory = NewDirectory()
        };
        run.Configure = o =>
        {
            o.Maintenance.SecureDelete = run.SecureDelete;
            o.Maintenance.CompressAfter = compress ? TimeSpan.Zero : (TimeSpan?)null;
            o.Maintenance.CompressIndex = compress;
        };
        run.Writer = CreateWriter(run);
        try
        {
            for (int segment = 0; segment < 3; segment++)
            {
                for (int i = 0; i < 12; i++) Append(run, i == 5);
                await run.Writer.RolloverAsync();
            }
            Append(run, false);
            // Deleted before the segment gets the secure delete setting.
            await Delete(run, 3, 8);
            await run.Writer.RunMaintenanceAsync();
            if (secureDelete != writtenSecure)
            {
                run.Writer.Dispose();
                run.SecureDelete = secureDelete;
                run.Writer = CreateWriter(run);
            }
            Assert.Equal(compress, SegmentFilesOf(run.Directory, DeleteSegment).Any(IsCompressedFile));

            var before = Capture(run.Directory);
            // The model of the run doesn't get these deletions: the states contain different parts of them.
            var ids = new uint[] { 0, 1, 4, 11 }.Select(i => new LogEntryId(DeleteSegment, i)).ToList();
            Assert.Equal(ids.Count, await run.Writer.TryDeleteManyAsync(ids));
            var after = Capture(run.Directory);
            run.Writer.Dispose();

            var states = GetDeleteStates(run, before, after, ids);
            Assert.True(states.Count > ids.Count, $"Only {states.Count} crash states.");
            await RecoverStates(run, states, int.MaxValue, "delete");
        }
        finally
        {
            run.Writer.Dispose();
        }
    }

    private static async Task Delete(Run run, params uint[] entryIndexes)
    {
        var ids = entryIndexes.Select(i => new LogEntryId(DeleteSegment, i)).ToList();
        Assert.Equal(ids.Count, await run.Writer.TryDeleteManyAsync(ids));
        foreach (var entry in run.Entries.Where(e => ids.Contains(e.Id))) entry.Deleted = true;
    }

    private static List<CrashState> GetDeleteStates(Run run, Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, List<LogEntryId> ids)
    {
        var random = run.Random;
        var states = new List<CrashState> { new CrashState { Name = "before the delete", Files = before } };
        var current = before;
        var flagged = new List<LogEntryId>();
        void Add(string name, Action<Dictionary<string, byte[]>> change)
        {
            current = new Dictionary<string, byte[]>(current);
            change(current);
            states.Add(new CrashState { Name = name, Files = current, Deleted = flagged.ToArray() });
        }

        string segmentPrefix = $"{LogSegmentFiles.Prefix}.{DeleteSegment:D10}.";
        string indexFile = before.Keys.Single(name => name.StartsWith(segmentPrefix) && name.EndsWith(LogSegmentFiles.IndexExtension));
        string dataFile = before.Keys.Single(name => name.StartsWith(segmentPrefix) && (name.EndsWith(LogSegmentFiles.SegmentExtension) || IsCompressedFile(name)));
        bool compressed = IsCompressedFile(dataFile);
        var newIndex = after[indexFile];
        var newData = after[dataFile];
        Assert.Equal(before[indexFile].Length, newIndex.Length);
        LogIndexFileHeader header;
        int headerSize;
        using (var stream = new MemoryStream(newIndex))
        {
            header = LogIndexFileHeader.Read(stream);
            headerSize = (int)stream.Position;
        }

        byte[] journal = null;
        if (run.SecureDelete)
        {
            Assert.True(header.SecureDelete);
            if (!before[indexFile].AsSpan(0, headerSize).SequenceEqual(newIndex.AsSpan(0, headerSize)))
            {
                // Entries deleted earlier are cleared before the segment gets the setting. Compressing the segment has already cleared them.
                if (!compressed)
                {
                    var cleared = (byte[])before[dataFile].Clone();
                    foreach (var entry in run.Entries.Where(e => e.Deleted && e.Id.SegmentSequence == DeleteSegment))
                    {
                        var (start, end) = GetRecordRange(header, newIndex, headerSize, entry.Id.EntryIndex, cleared.Length);
                        Array.Copy(newData, start, cleared, start, end - start);
                    }
                    Assert.False(cleared.AsSpan().SequenceEqual(before[dataFile]));
                    Add("earlier deleted entries cleared partially", files => files[dataFile] = ChangePartially(random, before[dataFile], cleared));
                    Add("earlier deleted entries cleared", files => files[dataFile] = cleared);
                }
                Add("setting written", files => files[indexFile] = newIndex.Take(headerSize).Concat(before[indexFile].Skip(headerSize)).ToArray());
            }
            journal = ids.SelectMany(id => BitConverter.GetBytes(id.Value)).ToArray();
            Add("journal torn", files => files[LogWriter.ZeroingJournalFileName] = journal.Take(random.Next(journal.Length)).ToArray());
            Add("journal written", files => files[LogWriter.ZeroingJournalFileName] = journal);
        }

        // One bit per entry, in the index record or in the bitmap of a compressed index.
        int flags = 0;
        for (int i = headerSize; i < newIndex.Length; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                int mask = 1 << bit;
                if (((before[indexFile][i] ^ newIndex[i]) & mask) == 0) continue;
                int position = i;
                flagged.Add(ids[flags++]);
                Add($"flag {flags} set", files =>
                {
                    var index = (byte[])files[indexFile].Clone();
                    index[position] ^= (byte)mask;
                    files[indexFile] = index;
                });
            }
        }
        Assert.Equal(ids.Count, flags);

        if (run.SecureDelete)
        {
            if (compressed)
            {
                string temp = dataFile + LogCompressedSegment.TempExtension;
                Add("temp file incomplete", files => files[temp] = newData.Take(random.Next(newData.Length)).ToArray());
                Add("temp file complete", files => files[temp] = newData);
                Add("data file replaced", files =>
                {
                    files.Remove(temp);
                    files[dataFile] = newData;
                });
            }
            else
            {
                Add("cleared partially", files => files[dataFile] = ChangePartially(random, files[dataFile], newData));
                Add("cleared", files => files[dataFile] = newData);
            }
            Add("journal deleted", files => files.Remove(LogWriter.ZeroingJournalFileName));
        }
        else if (after.TryGetValue(LogWriter.CompactionJournalFileName, out var hints))
        {
            Assert.True(compressed);
            Add("hints torn", files => files[LogWriter.CompactionJournalFileName] = hints.Take(random.Next(hints.Length)).ToArray());
            Add("hints written", files => files[LogWriter.CompactionJournalFileName] = hints);
        }

        // The derived changes must lead to exactly what the delete left behind.
        Assert.Equal(after.Keys.OrderBy(name => name, StringComparer.Ordinal), current.Keys.OrderBy(name => name, StringComparer.Ordinal));
        foreach (var file in after) Assert.True(file.Value.AsSpan().SequenceEqual(current[file.Key]), $"Unexpected content of {file.Key}.");
        return states;
    }

    private static bool IsCompressedFile(string file) => file.EndsWith(".gz") || file.EndsWith(".zst");

    /// <summary> The first part of the changed bytes is new, the rest is old. </summary>
    private static byte[] ChangePartially(Random random, byte[] from, byte[] to)
    {
        Assert.Equal(from.Length, to.Length);
        var changed = Enumerable.Range(0, from.Length).Where(i => from[i] != to[i]).ToList();
        int end = changed[random.Next(changed.Count)];
        return to.Take(end).Concat(from.Skip(end)).ToArray();
    }

    private static (int Start, int End) GetRecordRange(LogIndexFileHeader header, byte[] index, int headerSize, uint entryIndex, int segmentLength)
    {
        int record = headerSize + (int)entryIndex * header.Schema.RecordSize;
        int start = (int)LogIndexRecordCodec.ReadPosition(header.Schema, index, record);
        int next = record + header.Schema.RecordSize;
        return (start, next < index.Length ? (int)LogIndexRecordCodec.ReadPosition(header.Schema, index, next) : segmentLength);
    }

    /// <summary> The segment data of securely deleted entries must be cleared, not just hidden. </summary>
    private static void AssertDeletedContentIsGone(Run run, IReadOnlyList<LogEntryId> deleted, string context)
    {
        Assert.False(File.Exists(Path.Combine(run.Directory, LogWriter.ZeroingJournalFileName)), context + ": journal left");
        foreach (var segment in deleted.GroupBy(id => id.SegmentSequence))
        {
            string dataFile = SegmentFilesOf(run.Directory, segment.Key).Single(file => file.EndsWith(LogSegmentFiles.SegmentExtension) || IsCompressedFile(file));
            var data = ReadShared(dataFile);
            if (IsCompressedFile(dataFile))
            {
                using var reader = LogCompressedSegmentReader.Open(new MemoryStream(data));
                data = new byte[reader.Length];
                Assert.Equal(data.Length, reader.Read(0, data, 0, data.Length));
            }
            string content = Encoding.UTF8.GetString(data);
            foreach (var entry in run.Entries.Where(e => e.Id.SegmentSequence == segment.Key))
            {
                Assert.True(content.Contains($"\"Value\":{entry.Value},") == !entry.Deleted, $"{context}: content of {entry.Id}, deleted {entry.Deleted}");
            }
        }
    }

    /// <summary> After a completed pass, the archive must contain every undeleted entry of the removed segments. </summary>
    private static async Task VerifyArchive(Run run, string context)
    {
        string archive = Path.Combine(run.Directory, ArchiveFolderName);
        if (!Directory.Exists(archive)) return;
        Assert.DoesNotContain(Directory.GetFiles(archive), file => file.EndsWith(LogCompressedSegment.TempExtension));
        var archived = run.Entries.Where(e => e.Removed && !e.Deleted).OrderBy(e => e.Id).ToList();
        using var archiveReader = new LogReader(archive, CreateRegistry(run.Schema, archive));
        AssertEntries(archived, await archiveReader.QueryAsync<Reading>(new LogQuery()), context + ": archive");

        using var liveReader = new LogReader(run.Directory, CreateRegistry(run.Schema, run.Directory));
        var all = new MultiLogReader(new ILogReader[] { archiveReader, liveReader });
        AssertEntries(run.Entries.Where(e => !e.Deleted).OrderBy(e => e.Id), await all.QueryAsync<Reading>(new LogQuery()), context + ": archive and log");
    }
}
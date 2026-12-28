using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;

namespace FeatureLoom.LogStorage;

// Recompaction: zeroes the records of entries deleted after their segment was compacted (see LogMaintenancePolicy.RecompactThreshold).
public sealed partial class LogWriter
{
    /// <summary>
    /// File name of the recompaction journal: ids (u64, little-endian) of entries deleted in compressed closed segments whose records may not be
    /// zeroed yet (see <see cref="LogMaintenancePolicy.RecompactThreshold"/>). Only a hint: lost, torn or foreign content is harmless, because
    /// readers never return deleted entries of compacted segments and only records of deleted entries are zeroed.
    /// </summary>
    public const string CompactionJournalFileName = "compaction.jnl";

    private enum RecompactionOutcome
    {
        Dropped,
        Pending,
        Recompacted
    }

    private string CompactionJournalPath => Path.Combine(directory, CompactionJournalFileName);

    private bool RecompactionEnabled => options.Maintenance.CompactClosedSegments && options.Maintenance.RecompactThreshold != null;

    // Called by non-secure closed-segment deletes, which hold maintenanceLock; it also guards the journal.
    // Not flushed: a lost entry only leaves a hidden record unzeroed.
    private void AppendToCompactionJournal(LogEntryId id)
    {
        var bytes = new byte[8];
        LittleEndian.WriteUInt64(bytes, 0, id.Value);
        try
        {
            using (var journal = new FileStream(CompactionJournalPath, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                journal.Write(bytes, 0, bytes.Length);
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            OptLog.WARNING()?.Build($"Recording deleted log entry {id} for recompaction failed; its record stays in the compressed segment.", e);
        }
    }

    /// <summary>
    /// Processes the recompaction journal: segments whose journaled deleted records reach the threshold are rewritten with these records zeroed;
    /// entries of other segments stay journaled, entries that need no zeroing (removed, uncompacted or damaged segments, entries not deleted) are dropped.
    /// Holds <see cref="maintenanceLock"/> throughout, so closed-segment deletes wait.
    /// </summary>
    /// <returns>Number of rewritten segments.</returns>
    private int RecompactSegments(uint active, CancellationToken token, bool automatic)
    {
        var recompacted = new List<uint>();
        try
        {
            RecompactSegments(active, token, automatic, recompacted);
        }
        finally
        {
            // Outside maintenanceLock, also if a later segment failed.
            foreach (uint sequence in recompacted) SendSegmentEvent(LogSegmentEventKind.Recompacted, sequence, directory);
        }
        return recompacted.Count;
    }

    private void RecompactSegments(uint active, CancellationToken token, bool automatic, List<uint> recompacted)
    {
        double threshold = options.Maintenance.RecompactThreshold.Value;
        using (maintenanceLock.Lock())
        {
            if (disposed) throw new OperationCanceledException("The log writer was disposed.");
            string path = CompactionJournalPath;
            if (!File.Exists(path)) return;
            byte[] data = File.ReadAllBytes(path);
            var bySegment = new SortedDictionary<uint, List<uint>>();
            for (int i = 0; i + 8 <= data.Length; i += 8)
            {
                var id = new LogEntryId(LittleEndian.ReadUInt64(data, i));
                // The active segment is never compressed; such entries are foreign.
                if (id.SegmentSequence >= active) continue;
                if (!bySegment.TryGetValue(id.SegmentSequence, out var entries)) bySegment.Add(id.SegmentSequence, entries = new List<uint>());
                entries.Add(id.EntryIndex);
            }

            bool cancelled = false;
            Exception failure = null;
            var kept = new List<LogEntryId>();
            foreach (var pair in bySegment)
            {
                uint sequence = pair.Key;
                var entries = pair.Value;
                var outcome = RecompactionOutcome.Pending;
                if (cancelled || token.IsCancellationRequested) cancelled = true;
                else
                {
                    try
                    {
                        outcome = TryRecompactSegment(sequence, entries, threshold);
                        if (outcome == RecompactionOutcome.Recompacted) recompacted.Add(sequence);
                    }
                    catch (InvalidDataException e)
                    {
                        // Damaged blocks are unreadable for readers as well; retrying would fail again.
                        outcome = RecompactionOutcome.Dropped;
                        OptLog.WARNING()?.Build($"Recompacting damaged log segment {sequence} in '{directory}' failed; its deleted records stay in the compressed file.", e);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        // Retried by the next pass.
                        if (automatic) OptLog.ERROR()?.Build($"Recompacting log segment {sequence} in '{directory}' failed; retrying with the next maintenance pass.", e);
                        else failure ??= e;
                    }
                }
                if (outcome != RecompactionOutcome.Pending) continue;
                foreach (uint entryIndex in entries) kept.Add(new LogEntryId(sequence, entryIndex));
            }

            if (kept.Count * 8 != data.Length) WriteCompactionJournal(path, kept);
            if (cancelled) token.ThrowIfCancellationRequested();
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>
    /// Recompacts one segment if the journaled deleted records reach the threshold. On <see cref="RecompactionOutcome.Pending"/>,
    /// <paramref name="entries"/> holds the (sorted, distinct) entries to keep journaled.
    /// </summary>
    private RecompactionOutcome TryRecompactSegment(uint sequence, List<uint> entries, double threshold)
    {
        string indexFile = LogSegmentFiles.FindIndexFile(directory, sequence);
        // Removed (e.g. by retention).
        if (indexFile == null) return RecompactionOutcome.Dropped;
        GetDataFiles(indexFile, out string segmentFile, out string compressedFile);
        // Uncompressed segments are compacted when they get compressed.
        if (segmentFile != null || compressedFile == null) return RecompactionOutcome.Dropped;
        long length;
        using (var reader = LogCompressedSegment.TryOpenFile(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension)))
        {
            // Readers return the payloads of deleted entries of uncompacted segments if asked to, so they must stay.
            if (reader == null || !reader.Footer.IsCompacted) return RecompactionOutcome.Dropped;
            length = reader.Length;
        }

        entries.Sort();
        var deleted = new List<uint>(entries.Count);
        var starts = new List<long>(entries.Count);
        var ends = new List<long>(entries.Count);
        long pending = 0;
        LogHeaderMode mode;
        using (var index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite))
        {
            var segmentSchema = index.Schema;
            mode = segmentSchema.HeaderMode;
            var record = new byte[segmentSchema.RecordSize];
            for (int i = 0; i < entries.Count; i++)
            {
                uint entryIndex = entries[i];
                if ((i > 0 && entryIndex == entries[i - 1]) || entryIndex >= index.Count) continue;
                index.ReadRecord(entryIndex, record);
                if (!IsDeleted(segmentSchema, record)) continue;
                int ranges = starts.Count;
                AddRecordRange(index, entryIndex, starts, ends);
                if (starts.Count == ranges) continue;
                deleted.Add(entryIndex);
                pending += Math.Max(0, Math.Min(ends[ranges], length) - starts[ranges]);
            }
        }
        if (deleted.Count == 0) return RecompactionOutcome.Dropped;
        if (pending < threshold * length)
        {
            entries.Clear();
            entries.AddRange(deleted);
            return RecompactionOutcome.Pending;
        }
        LogCompressedSegment.RewriteRecords(compressedFile, starts, ends, (block, offset, recordLength) => ZeroRecord(block, offset, recordLength, mode));
        return RecompactionOutcome.Recompacted;
    }

    // Not atomic: a torn journal only loses hints.
    private static void WriteCompactionJournal(string path, List<LogEntryId> entries)
    {
        if (entries.Count == 0)
        {
            File.Delete(path);
            return;
        }
        var bytes = new byte[entries.Count * 8];
        for (int i = 0; i < entries.Count; i++) LittleEndian.WriteUInt64(bytes, i * 8, entries[i].Value);
        File.WriteAllBytes(path, bytes);
    }
}

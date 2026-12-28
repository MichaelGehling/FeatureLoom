using System;
using System.Collections.Generic;
using System.IO;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

// Secure delete: zeroing of deleted records and the pending-zeroing journal (see LogReservedFlags.Deleted).
public sealed partial class LogWriter
{
    /// <summary>
    /// File name of the pending-zeroing journal: entry ids (u64, little-endian) whose records are being zeroed by a secure delete.
    /// Exists only while a secure delete is in progress or after a crash during one; replayed and deleted on open.
    /// </summary>
    public const string ZeroingJournalFileName = "zeroing.jnl";

    private const int ZeroBlockSize = 4096;
    private static readonly byte[] zeroBlock = new byte[ZeroBlockSize];

    // Serializes all deletes (they share the zeroing journal). Lock order: maintenanceLock -> deleteLock -> writeLock.
    // FeatureLock, because closed-segment deletes may rewrite a compressed file while holding it.
    private readonly FeatureLock deleteLock = new FeatureLock();

    /// <summary>Deletes entries, each segment in one pass (its files are opened, flushed and rewritten once).</summary>
    /// <param name="ids">Ascending, distinct ids.</param>
    /// <returns>Number of entries that existed and were not deleted yet.</returns>
    private int DeleteEntries(List<LogEntryId> ids)
    {
        int deleted = 0;
        // Ids from here on are done.
        int end = ids.Count;
        using (deleteLock.Lock())
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            uint active = activeHeader.SegmentSequence;
            while (end > 0 && ids[end - 1].SegmentSequence > active) end--;
            int first = end;
            while (first > 0 && ids[first - 1].SegmentSequence == active) first--;
            if (first < end) deleted = DeleteInActiveSegment(ids.GetRange(first, end - first));
            end = first;
        }
        // A closed segment stays closed. Without the write lock, appends don't wait for zeroing (which rewrites compressed files);
        // the maintenance lock keeps the segment from being compressed meanwhile. Both locks are released between segments.
        List<LogEntryId> removed = null;
        for (int i = 0; i < end;)
        {
            var segmentIds = GetSegmentRun(ids, i, end);
            i += segmentIds.Count;
            using (maintenanceLock.Lock())
            using (deleteLock.Lock())
            {
                CheckNotDisposed();
                string indexFile = LogSegmentFiles.FindIndexFile(directory, segmentIds[0].SegmentSequence);
                if (indexFile != null)
                {
                    // The copies first: if the delete is interrupted, it can be repeated as long as the entries aren't marked.
                    if (MayHaveRetiredValues(segmentIds[0].SegmentSequence)) DeleteRetiredValues(segmentIds);
                    deleted += DeleteInClosedSegment(indexFile, segmentIds);
                }
                else (removed ??= new List<LogEntryId>()).AddRange(segmentIds);
            }
        }
        // Removed by retention: the entries may live on as retired values of their keys.
        if (removed != null && keyConfig != null)
        {
            using (maintenanceLock.Lock())
            using (deleteLock.Lock())
            {
                CheckNotDisposed();
                deleted += DeleteRetiredValues(removed);
            }
        }
        return deleted;
    }

    // Ids of the segment of ids[start]; ids must be ascending.
    private static List<LogEntryId> GetSegmentRun(List<LogEntryId> ids, int start, int end)
    {
        int next = start + 1;
        while (next < end && ids[next].SegmentSequence == ids[start].SegmentSequence) next++;
        return ids.GetRange(start, next - start);
    }

    // Sorts and deduplicates in place.
    private static void SortDistinct(List<LogEntryId> ids)
    {
        ids.Sort();
        int count = 0;
        for (int i = 0; i < ids.Count; i++)
        {
            if (count == 0 || ids[i] != ids[count - 1]) ids[count++] = ids[i];
        }
        ids.RemoveRange(count, ids.Count - count);
    }

    private int DeleteInClosedSegment(string indexFile, List<LogEntryId> ids)
    {
        using (var index = LogIndexFile.Open(indexFile, FileAccess.ReadWrite, FileShare.Read))
        {
            var header = index.Header;
            var segmentSchema = index.Schema;
            var record = new byte[segmentSchema.RecordSize];
            var undeleted = new List<LogEntryId>(ids.Count);
            foreach (var id in ids)
            {
                if (id.EntryIndex >= index.Count) break;
                index.ReadRecord(id.EntryIndex, record);
                if (!IsDeleted(segmentSchema, record)) undeleted.Add(id);
            }
            if (undeleted.Count == 0) return 0;

            bool toDisk = options.Flush.FlushToDisk;
            if (!header.SecureDelete && !options.Maintenance.SecureDelete)
            {
                MarkDeleted(index, undeleted, record);
                index.Flush(toDisk);
                // Without a segment file the records are compressed; the pass checks whether the segment is compacted.
                if (RecompactionEnabled && !File.Exists(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension))) AppendToCompactionJournal(undeleted);
                return undeleted.Count;
            }

            // The records are in the segment file, its compressed file or, after an interrupted compression, both.
            GetDataFiles(indexFile, out string segmentFile, out string compressedFile);
            var starts = new List<long>();
            var ends = new List<long>();
            if (!header.SecureDelete)
            {
                // Already deleted entries are zeroed before the setting is persisted, so a set bit always means all deleted entries
                // are (or, per journal, will be) zeroed.
                CollectDeletedRanges(index, starts, ends);
                ZeroRecords(segmentFile, compressedFile, segmentSchema.HeaderMode, starts, ends);
                PersistSecureDelete(index);
                starts.Clear();
                ends.Clear();
            }
            bool newJournal = AppendToZeroingJournal(undeleted);
            MarkDeleted(index, undeleted, record);
            index.Flush(toDisk);
            foreach (var id in undeleted) AddRecordRange(index, id.EntryIndex, starts, ends);
            ZeroRecords(segmentFile, compressedFile, segmentSchema.HeaderMode, starts, ends);
            if (newJournal) DeleteZeroingJournal();
            return undeleted.Count;
        }
    }

    private static void MarkDeleted(LogIndexFile index, List<LogEntryId> ids, byte[] record)
    {
        foreach (var id in ids)
        {
            // In a compressed index only a bit of its bitmap is set.
            if (!index.IsCompressed) index.ReadRecord(id.EntryIndex, record);
            index.MarkDeleted(id.EntryIndex, record);
        }
    }

    // Existing data files of a closed segment; null if missing.
    private static void GetDataFiles(string indexFile, out string segmentFile, out string compressedFile)
    {
        segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        compressedFile = LogCompressedSegment.FindCompressedFile(segmentFile);
        if (!File.Exists(segmentFile)) segmentFile = null;
    }

    private int DeleteInActiveSegment(List<LogEntryId> ids)
    {
        var segmentSchema = activeHeader.Schema;
        int recordSize = segmentSchema.RecordSize;
        bool secure = activeHeader.SecureDelete;
        var record = new byte[recordSize];
        var undeleted = new List<LogEntryId>(ids.Count);
        // Kept in memory: alternating reads and writes would refill the stream's buffer for every entry while appends wait.
        var records = new MemoryStream();
        try
        {
            foreach (var id in ids)
            {
                if (id.EntryIndex >= entryCount) break;
                if (!TryReadUndeleted(indexStream, segmentSchema, indexHeaderSize, id.EntryIndex, record)) continue;
                undeleted.Add(id);
                records.Write(record, 0, recordSize);
            }
            if (undeleted.Count == 0) return 0;

            bool newJournal = secure && AppendToZeroingJournal(undeleted);
            WriteDeletedFlags(undeleted, records.GetBuffer());
            indexStream.Position = indexEnd;
            FlushStreams();
            if (secure)
            {
                foreach (var id in undeleted) ZeroEntry(indexStream, segmentStream, segmentSchema, indexHeaderSize, entryCount, segmentEnd, id.EntryIndex);
                segmentStream.Flush(options.Flush.FlushToDisk);
                if (newJournal) DeleteZeroingJournal();
            }
            return undeleted.Count;
        }
        finally
        {
            // Also after a failure: the next append must continue at the end.
            indexStream.Position = indexEnd;
            if (secure) segmentStream.Position = segmentEnd;
        }
    }

    private static bool TryReadUndeleted(FileStream index, LogIndexSchema segmentSchema, long headerSize, uint entryIndex, byte[] record)
    {
        ReadIndexRecord(index, headerSize, segmentSchema.RecordSize, entryIndex, record);
        return !IsDeleted(segmentSchema, record);
    }

    private static bool IsDeleted(LogIndexSchema segmentSchema, byte[] record) => (LogIndexRecordCodec.ReadFlags(segmentSchema, record, 0) & LogReservedFlags.Deleted) != 0;

    // For the active segment; records holds the current index records of ids.
    private void WriteDeletedFlags(List<LogEntryId> ids, byte[] records)
    {
        var segmentSchema = activeHeader.Schema;
        int recordSize = segmentSchema.RecordSize;
        for (int i = 0; i < ids.Count; i++)
        {
            int offset = i * recordSize;
            ulong flags = LogIndexRecordCodec.ReadFlags(segmentSchema, records, offset);
            LogIndexRecordCodec.WriteFlags(segmentSchema, records, offset, flags | LogReservedFlags.Deleted);
            // Setting the position flushes the write buffer, so adjacent records are written without it.
            if (i == 0 || ids[i].EntryIndex != ids[i - 1].EntryIndex + 1) indexStream.Position = indexHeaderSize + (long)ids[i].EntryIndex * recordSize;
            indexStream.Write(records, offset, recordSize);
        }
    }

    /// <summary>
    /// Collects the ranges of all deleted records; a record ends where the next one starts (<see cref="long.MaxValue"/> for the last one,
    /// clamped to the data length when zeroing).
    /// </summary>
    private static void CollectDeletedRanges(LogIndexFile index, List<long> starts, List<long> ends)
    {
        var segmentSchema = index.Schema;
        int recordSize = segmentSchema.RecordSize;
        int chunkRecords = Math.Max(1, 64 * 1024 / recordSize);
        var buffer = new byte[chunkRecords * recordSize];
        bool previousDeleted = false;
        long previousPosition = 0;
        for (long first = 0; first < index.Count; first += chunkRecords)
        {
            int n = (int)Math.Min(chunkRecords, index.Count - first);
            index.ReadRecords(first, n, buffer);
            for (int i = 0; i < n; i++)
            {
                int offset = i * recordSize;
                long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, buffer, offset);
                if (previousDeleted) AddRange(previousPosition, position, starts, ends);
                previousDeleted = (LogIndexRecordCodec.ReadFlags(segmentSchema, buffer, offset) & LogReservedFlags.Deleted) != 0;
                previousPosition = position;
            }
        }
        if (previousDeleted) AddRange(previousPosition, long.MaxValue, starts, ends);
    }

    private static void AddRecordRange(LogIndexFile index, uint entryIndex, List<long> starts, List<long> ends)
    {
        var segmentSchema = index.Schema;
        var record = new byte[segmentSchema.RecordSize];
        index.ReadRecord(entryIndex, record);
        long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, record, 0);
        long end = long.MaxValue;
        if (entryIndex + 1L < index.Count)
        {
            index.ReadRecord(entryIndex + 1L, record);
            end = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, record, 0);
        }
        AddRange(position, end, starts, ends);
    }

    // Ranges must be ascending for compressed files; damaged index positions are skipped.
    private static void AddRange(long start, long end, List<long> starts, List<long> ends)
    {
        if (end <= start || (starts.Count > 0 && start < starts[starts.Count - 1])) return;
        starts.Add(start);
        ends.Add(end);
    }

    /// <summary>Zeroes the record ranges (see <see cref="ZeroRecord(FileStream, LogHeaderMode, long, long)"/>) in the segment file and/or the compressed file.</summary>
    private void ZeroRecords(string segmentFile, string compressedFile, LogHeaderMode mode, List<long> starts, List<long> ends)
    {
        if (starts.Count == 0) return;
        if (segmentFile != null)
        {
            using (var segment = new FileStream(segmentFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                long length = segment.Length;
                for (int i = 0; i < starts.Count; i++) ZeroRecord(segment, mode, starts[i], Math.Min(ends[i], length));
                segment.Flush(options.Flush.FlushToDisk);
            }
        }
        // Rewritten via a temporary file that is flushed to disk before it replaces the original.
        if (compressedFile != null) LogCompressedSegment.RewriteRecords(compressedFile, starts, ends, (block, offset, length) => ZeroRecord(block, offset, length, mode));
    }

    private void PersistSecureDelete(LogIndexFile index)
    {
        index.Header.SecureDelete = true;
        index.WriteHeader();
        index.Flush(options.Flush.FlushToDisk);
    }

    // Zeroes the record of entryIndex; it ends where the next record starts (or at segmentLength for the last one).
    private static void ZeroEntry(FileStream index, FileStream segment, LogIndexSchema segmentSchema, long headerSize, long count, long segmentLength, uint entryIndex)
    {
        int recordSize = segmentSchema.RecordSize;
        var record = new byte[recordSize];
        ReadIndexRecord(index, headerSize, recordSize, entryIndex, record);
        long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, record, 0);
        long end = segmentLength;
        if (entryIndex + 1L < count)
        {
            ReadIndexRecord(index, headerSize, recordSize, entryIndex + 1L, record);
            end = Math.Min(end, (long)LogIndexRecordCodec.ReadPosition(segmentSchema, record, 0));
        }
        ZeroRecord(segment, segmentSchema.HeaderMode, position, end);
    }

    /// <summary>
    /// Zeroes the record in [<paramref name="position"/>, <paramref name="end"/>) except its length information (payload length and,
    /// in Full modes, meta length), so record lengths stay parseable for recovery. The CRC is zeroed as well: for small payloads it
    /// could reveal the content. A record whose prefix can't be parsed is zeroed completely.
    /// </summary>
    private static void ZeroRecord(FileStream segment, LogHeaderMode mode, long position, long end)
    {
        if (position < 0 || end <= position) return;
        long zeroStart = position;
        if (mode != LogHeaderMode.None)
        {
            int available = (int)Math.Min(LogBinaryRecordFraming.MaxLengthPrefixSize, end - position);
            var prefix = new byte[available];
            segment.Position = position;
            if (LogFileIO.TryReadExactly(segment, prefix, available) &&
                LogBinaryRecordFraming.TryGetPrefixSize(mode, prefix, 0, available, out int prefixSize) == LogRecordReadStatus.Ok)
            {
                // Bytes 4..7 hold the CRC in all modes with a header.
                WriteZeros(segment, position + 4, 4);
                zeroStart = position + prefixSize;
            }
        }
        WriteZeros(segment, zeroStart, end - zeroStart);
    }

    /// <summary>Same as <see cref="ZeroRecord(FileStream, LogHeaderMode, long, long)"/> for a record in a decompressed block (also used by compaction).</summary>
    internal static void ZeroRecord(byte[] data, int offset, int length, LogHeaderMode mode)
    {
        int zeroStart = offset;
        if (mode != LogHeaderMode.None)
        {
            int available = Math.Min(LogBinaryRecordFraming.MaxLengthPrefixSize, length);
            if (LogBinaryRecordFraming.TryGetPrefixSize(mode, data, offset, available, out int prefixSize) == LogRecordReadStatus.Ok)
            {
                Array.Clear(data, offset + 4, Math.Max(0, Math.Min(4, length - 4)));
                zeroStart = offset + prefixSize;
            }
        }
        int end = offset + length;
        if (end > zeroStart) Array.Clear(data, zeroStart, end - zeroStart);
    }

    private static void WriteZeros(FileStream stream, long position, long count)
    {
        stream.Position = position;
        while (count > 0)
        {
            int n = (int)Math.Min(count, ZeroBlockSize);
            stream.Write(zeroBlock, 0, n);
            count -= n;
        }
    }

    private string ZeroingJournalPath => Path.Combine(directory, ZeroingJournalFileName);

    /// <returns>
    /// False if the journal already had entries: they belong to a delete that failed after setting its flags (e.g. an IO error), so the
    /// journal must be kept for the next open.
    /// </returns>
    private bool AppendToZeroingJournal(List<LogEntryId> ids) => AppendToJournal(ZeroingJournalPath, ids, options.Flush.FlushToDisk);

    /// <summary>Appends ids to a journal file (u64, little-endian), overwriting a partially written id at its end.</summary>
    /// <returns>True if the journal had no complete id before.</returns>
    private static bool AppendToJournal(string path, List<LogEntryId> ids, bool toDisk)
    {
        var bytes = ToJournalBytes(ids);
        using (var journal = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            long end = journal.Length - journal.Length % 8;
            journal.Position = end;
            journal.Write(bytes, 0, bytes.Length);
            journal.Flush(toDisk);
            return end == 0;
        }
    }

    private static byte[] ToJournalBytes(List<LogEntryId> ids)
    {
        var bytes = new byte[ids.Count * 8];
        for (int i = 0; i < ids.Count; i++) LittleEndian.WriteUInt64(bytes, i * 8, ids[i].Value);
        return bytes;
    }

    // Not flushed: if the deletion is lost, the next open just re-zeroes the journaled entries (idempotent).
    private void DeleteZeroingJournal() => File.Delete(ZeroingJournalPath);

    /// <summary>
    /// Re-zeroes the entries of an interrupted secure delete. Only entries that are flagged deleted in a secure-delete segment are
    /// zeroed (those must be zero anyway), so torn or foreign journal content is harmless.
    /// </summary>
    private void ReplayZeroingJournal()
    {
        string path = ZeroingJournalPath;
        if (!File.Exists(path)) return;
        var data = File.ReadAllBytes(path);
        bool toDisk = options.Flush.FlushToDisk;
        var ids = new List<LogEntryId>(data.Length / 8);
        for (int i = 0; i + 8 <= data.Length; i += 8) ids.Add(new LogEntryId(LittleEndian.ReadUInt64(data, i)));
        SortDistinct(ids);
        for (int i = 0; i < ids.Count;)
        {
            var segmentIds = GetSegmentRun(ids, i, ids.Count);
            i += segmentIds.Count;
            if (segmentIds[0].SegmentSequence != activeHeader.SegmentSequence) RezeroClosedEntries(segmentIds);
            else foreach (var id in segmentIds) RezeroActiveEntry(id.EntryIndex, toDisk);
        }
        File.Delete(path);
    }

    private void RezeroActiveEntry(uint entryIndex, bool toDisk)
    {
        if (!activeHeader.SecureDelete || entryIndex >= entryCount) return;
        var segmentSchema = activeHeader.Schema;
        var record = new byte[segmentSchema.RecordSize];
        if (!TryReadUndeleted(indexStream, segmentSchema, indexHeaderSize, entryIndex, record))
        {
            ZeroEntry(indexStream, segmentStream, segmentSchema, indexHeaderSize, entryCount, segmentEnd, entryIndex);
            segmentStream.Position = segmentEnd;
            segmentStream.Flush(toDisk);
        }
        indexStream.Position = indexEnd;
    }

    private void RezeroClosedEntries(List<LogEntryId> ids)
    {
        string indexFile = LogSegmentFiles.FindIndexFile(directory, ids[0].SegmentSequence);
        if (indexFile == null) return;
        LogIndexFile index;
        try
        {
            index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (InvalidDataException)
        {
            return;
        }
        using (index)
        {
            if (!index.Header.SecureDelete) return;
            var segmentSchema = index.Schema;
            var record = new byte[segmentSchema.RecordSize];
            var starts = new List<long>();
            var ends = new List<long>();
            foreach (var id in ids)
            {
                if (id.EntryIndex >= index.Count) break;
                try
                {
                    index.ReadRecord(id.EntryIndex, record);
                    if (IsDeleted(segmentSchema, record)) AddRecordRange(index, id.EntryIndex, starts, ends);
                }
                catch (InvalidDataException)
                {
                    // Damaged index block: readers can't read the entry either.
                }
            }
            GetDataFiles(indexFile, out string segmentFile, out string compressedFile);
            if (TryRezeroRecords(segmentFile, compressedFile, segmentSchema.HeaderMode, starts, ends) || starts.Count == 1) return;
            // One damaged block fails the whole rewrite; the records in intact blocks must be zeroed nevertheless.
            for (int i = 0; i < starts.Count; i++) TryRezeroRecords(segmentFile, compressedFile, segmentSchema.HeaderMode, starts.GetRange(i, 1), ends.GetRange(i, 1));
        }
    }

    private bool TryRezeroRecords(string segmentFile, string compressedFile, LogHeaderMode mode, List<long> starts, List<long> ends)
    {
        try
        {
            ZeroRecords(segmentFile, compressedFile, mode, starts, ends);
            return true;
        }
        catch (InvalidDataException e)
        {
            // A damaged compressed file must not prevent opening the log; its damaged blocks are unreadable for readers as well.
            OptLog.WARNING()?.Build($"Zeroing {starts.Count} deleted entries in damaged compressed segment '{compressedFile}' failed.", e);
            return false;
        }
    }
}

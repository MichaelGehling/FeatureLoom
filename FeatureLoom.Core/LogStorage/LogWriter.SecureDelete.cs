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

    private bool TryDelete(LogEntryId id)
    {
        uint active;
        using (deleteLock.Lock())
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            active = activeHeader.SegmentSequence;
            if (id.SegmentSequence == active) return TryDeleteInActiveSegment(id);
        }
        if (id.SegmentSequence > active) return false;
        // A closed segment stays closed. Without the write lock, appends don't wait for zeroing (which rewrites compressed files);
        // the maintenance lock keeps the segment from being compressed meanwhile.
        using (maintenanceLock.Lock())
        using (deleteLock.Lock())
        {
            CheckNotDisposed();
            return TryDeleteInClosedSegment(id);
        }
    }

    private bool TryDeleteInClosedSegment(LogEntryId id)
    {
        string indexFile = FindIndexFile(id.SegmentSequence);
        // Removed by retention: the entry may live on as retired value of its key.
        if (indexFile == null) return TryDeleteRetiredValue(id);
        using (var index = LogIndexFile.Open(indexFile, FileAccess.ReadWrite, FileShare.Read))
        {
            var header = index.Header;
            var segmentSchema = index.Schema;
            long count = index.Count;
            if (id.EntryIndex >= count) return false;
            var record = new byte[segmentSchema.RecordSize];
            index.ReadRecord(id.EntryIndex, record);
            if (IsDeleted(segmentSchema, record)) return false;

            bool toDisk = options.Flush.FlushToDisk;
            if (!header.SecureDelete && !options.Maintenance.SecureDelete)
            {
                index.MarkDeleted(id.EntryIndex, record);
                index.Flush(toDisk);
                // Without a segment file the records are compressed; the pass checks whether the segment is compacted.
                if (RecompactionEnabled && !File.Exists(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension))) AppendToCompactionJournal(id);
                return true;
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
            AppendToZeroingJournal(id);
            index.MarkDeleted(id.EntryIndex, record);
            index.Flush(toDisk);
            AddRecordRange(index, id.EntryIndex, starts, ends);
            ZeroRecords(segmentFile, compressedFile, segmentSchema.HeaderMode, starts, ends);
            DeleteZeroingJournal();
            return true;
        }
    }

    // Existing data files of a closed segment; null if missing.
    private static void GetDataFiles(string indexFile, out string segmentFile, out string compressedFile)
    {
        segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        compressedFile = LogCompressedSegment.FindCompressedFile(segmentFile);
        if (!File.Exists(segmentFile)) segmentFile = null;
    }

    private bool TryDeleteInActiveSegment(LogEntryId id)
    {
        if (id.EntryIndex >= entryCount) return false;
        var segmentSchema = activeHeader.Schema;
        var record = new byte[segmentSchema.RecordSize];
        bool undeleted = TryReadUndeleted(indexStream, segmentSchema, indexHeaderSize, id.EntryIndex, record);
        if (undeleted)
        {
            bool secure = activeHeader.SecureDelete;
            if (secure) AppendToZeroingJournal(id);
            WriteDeletedFlag(indexStream, segmentSchema, indexHeaderSize, id.EntryIndex, record);
            indexStream.Position = indexEnd;
            FlushStreams();
            if (secure)
            {
                ZeroEntry(indexStream, segmentStream, segmentSchema, indexHeaderSize, entryCount, segmentEnd, id.EntryIndex);
                segmentStream.Position = segmentEnd;
                segmentStream.Flush(options.Flush.FlushToDisk);
                DeleteZeroingJournal();
            }
        }
        indexStream.Position = indexEnd;
        return undeleted;
    }

    private string FindIndexFile(uint sequence)
    {
        var files = System.IO.Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(sequence));
        return files.Length == 1 ? files[0] : null;
    }

    private static bool TryReadUndeleted(FileStream index, LogIndexSchema segmentSchema, long headerSize, uint entryIndex, byte[] record)
    {
        ReadIndexRecord(index, headerSize, segmentSchema.RecordSize, entryIndex, record);
        return !IsDeleted(segmentSchema, record);
    }

    private static bool IsDeleted(LogIndexSchema segmentSchema, byte[] record) => (LogIndexRecordCodec.ReadFlags(segmentSchema, record, 0) & LogReservedFlags.Deleted) != 0;

    private static void WriteDeletedFlag(FileStream index, LogIndexSchema segmentSchema, long headerSize, uint entryIndex, byte[] record)
    {
        ulong flags = LogIndexRecordCodec.ReadFlags(segmentSchema, record, 0);
        LogIndexRecordCodec.WriteFlags(segmentSchema, record, 0, flags | LogReservedFlags.Deleted);
        index.Position = headerSize + (long)entryIndex * segmentSchema.RecordSize;
        index.Write(record, 0, record.Length);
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
            if (ReadExactly(segment, prefix, available) &&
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

    private void AppendToZeroingJournal(LogEntryId id)
    {
        var bytes = new byte[8];
        LittleEndian.WriteUInt64(bytes, 0, id.Value);
        using (var journal = new FileStream(ZeroingJournalPath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            journal.Write(bytes, 0, bytes.Length);
            journal.Flush(options.Flush.FlushToDisk);
        }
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
        for (int i = 0; i + 8 <= data.Length; i += 8)
        {
            var id = new LogEntryId(LittleEndian.ReadUInt64(data, i));
            if (id.SegmentSequence == activeHeader.SegmentSequence) RezeroActiveEntry(id.EntryIndex, toDisk);
            else RezeroClosedEntry(id);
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

    private void RezeroClosedEntry(LogEntryId id)
    {
        string indexFile = FindIndexFile(id.SegmentSequence);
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
            if (id.EntryIndex >= index.Count) return;
            var record = new byte[segmentSchema.RecordSize];
            try
            {
                index.ReadRecord(id.EntryIndex, record);
            }
            catch (InvalidDataException)
            {
                return;
            }
            if (!IsDeleted(segmentSchema, record)) return;
            GetDataFiles(indexFile, out string segmentFile, out string compressedFile);
            var starts = new List<long>();
            var ends = new List<long>();
            AddRecordRange(index, id.EntryIndex, starts, ends);
            try
            {
                ZeroRecords(segmentFile, compressedFile, segmentSchema.HeaderMode, starts, ends);
            }
            catch (InvalidDataException e)
            {
                // A damaged compressed file must not prevent opening the log; its damaged blocks are unreadable for readers as well.
                OptLog.WARNING()?.Build($"Zeroing deleted entry {id} in damaged compressed segment '{compressedFile}' failed.", e);
            }
        }
    }
}

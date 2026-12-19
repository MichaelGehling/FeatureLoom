using System;
using System.IO;
using FeatureLoom.Helpers;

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

    private bool TryDelete(LogEntryId id)
    {
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            if (id.SegmentSequence == activeHeader.SegmentSequence) return TryDeleteInActiveSegment(id);

            string indexFile = FindIndexFile(id.SegmentSequence);
            if (indexFile == null) return false;
            using (var index = new FileStream(indexFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                var header = LogIndexFileHeader.Read(index);
                long headerSize = index.Position;
                var segmentSchema = header.Schema;
                long count = (index.Length - headerSize) / segmentSchema.RecordSize;
                if (id.EntryIndex >= count) return false;
                var record = new byte[segmentSchema.RecordSize];
                if (!TryReadUndeleted(index, segmentSchema, headerSize, id.EntryIndex, record)) return false;

                bool toDisk = options.Flush.FlushToDisk;
                if (!header.SecureDelete && !options.Maintenance.SecureDelete)
                {
                    WriteDeletedFlag(index, segmentSchema, headerSize, id.EntryIndex, record);
                    index.Flush(toDisk);
                    return true;
                }

                using (var segment = new FileStream(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    if (!header.SecureDelete) EnableSecureDelete(index, segment, header, headerSize, count);
                    AppendToZeroingJournal(id);
                    WriteDeletedFlag(index, segmentSchema, headerSize, id.EntryIndex, record);
                    index.Flush(toDisk);
                    ZeroEntry(index, segment, segmentSchema, headerSize, count, segment.Length, id.EntryIndex);
                    segment.Flush(toDisk);
                }
                DeleteZeroingJournal();
                return true;
            }
        }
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
        return (LogIndexRecordCodec.ReadFlags(segmentSchema, record, 0) & LogReservedFlags.Deleted) == 0;
    }

    private static void WriteDeletedFlag(FileStream index, LogIndexSchema segmentSchema, long headerSize, uint entryIndex, byte[] record)
    {
        ulong flags = LogIndexRecordCodec.ReadFlags(segmentSchema, record, 0);
        LogIndexRecordCodec.WriteFlags(segmentSchema, record, 0, flags | LogReservedFlags.Deleted);
        index.Position = headerSize + (long)entryIndex * segmentSchema.RecordSize;
        index.Write(record, 0, record.Length);
    }

    /// <summary>
    /// Turns on secure delete for a closed segment: its already deleted entries are zeroed and flushed before the header bit is
    /// persisted, so a set bit always means all deleted entries are (or, per journal, will be) zeroed.
    /// </summary>
    private void EnableSecureDelete(FileStream index, FileStream segment, LogIndexFileHeader header, long headerSize, long count)
    {
        bool toDisk = options.Flush.FlushToDisk;
        var segmentSchema = header.Schema;
        int recordSize = segmentSchema.RecordSize;
        long segmentLength = segment.Length;
        var record = new byte[recordSize];
        bool previousDeleted = false;
        long previousPosition = 0;
        // Sequential scan; a deleted record ends where the next one starts (or at the segment end).
        index.Position = headerSize;
        for (long i = 0; i < count; i++)
        {
            if (!ReadExactly(index, record, recordSize)) throw new InvalidDataException("Index record is truncated.");
            long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, record, 0);
            if (previousDeleted) ZeroRecord(segment, segmentSchema.HeaderMode, previousPosition, Math.Min(position, segmentLength));
            previousDeleted = (LogIndexRecordCodec.ReadFlags(segmentSchema, record, 0) & LogReservedFlags.Deleted) != 0;
            previousPosition = position;
        }
        if (previousDeleted) ZeroRecord(segment, segmentSchema.HeaderMode, previousPosition, segmentLength);
        segment.Flush(toDisk);

        header.SecureDelete = true;
        var headerBytes = header.ToBytes();
        if (headerBytes.Length != headerSize) throw new InvalidDataException("Index header size changed unexpectedly.");
        index.Position = 0;
        index.Write(headerBytes, 0, headerBytes.Length);
        index.Flush(toDisk);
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
            else RezeroClosedEntry(id, toDisk);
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

    private void RezeroClosedEntry(LogEntryId id, bool toDisk)
    {
        string indexFile = FindIndexFile(id.SegmentSequence);
        if (indexFile == null) return;
        using (var index = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            LogIndexFileHeader header;
            try
            {
                header = LogIndexFileHeader.Read(index);
            }
            catch (InvalidDataException)
            {
                return;
            }
            if (!header.SecureDelete) return;
            long headerSize = index.Position;
            var segmentSchema = header.Schema;
            long count = (index.Length - headerSize) / segmentSchema.RecordSize;
            if (id.EntryIndex >= count) return;
            var record = new byte[segmentSchema.RecordSize];
            if (TryReadUndeleted(index, segmentSchema, headerSize, id.EntryIndex, record)) return;
            string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
            if (!File.Exists(segmentFile)) return;
            using (var segment = new FileStream(segmentFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                ZeroEntry(index, segment, segmentSchema, headerSize, count, segment.Length, id.EntryIndex);
                segment.Flush(toDisk);
            }
        }
    }
}

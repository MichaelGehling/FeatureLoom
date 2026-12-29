using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Threading;

namespace FeatureLoom.LogStorage;

public sealed partial class LogReader
{
    /// <summary>
    /// Open files of one segment for reads without per-call allocations. Reads re-check the index length, so entries appended by a
    /// concurrent writer become visible. Concurrent reads are allowed (see <see cref="LogReadFile"/>).
    /// Searches: LogReader.SegmentHandle.Search.cs, zone map: LogReader.SegmentHandle.ZoneMap.cs.
    /// </summary>
    private sealed partial class SegmentHandle
    {
        // Per-thread buffers: no shared mutable state between concurrent readers.
        [ThreadStatic] private static byte[] tsRecordBuffer;
        [ThreadStatic] private static byte[] tsPayloadBuffer;

        private readonly LogIndexFileHeader header;
        private readonly int headerSize;
        private readonly LogReadFile indexFile;
        // Set for compressed indexes (closed segments only). Reads decode whole blocks (the last two are cached) and are serialized by its own lock.
        private readonly LogCompressedIndexReader compressedIndex;
        // Null for compressed segments.
        private readonly LogReadFile segmentFile;
        // Set for compressed segments (closed segments only); the uncompressed segment file is not open then.
        // Reads through it are serialized by its own lock and decompress whole blocks; the last block is cached.
        private readonly LogCompressedSegmentReader compressed;
        // The segment had no entries when it was opened. The writer changes the base time in the header before it writes the first entry, so the
        // header read here may be outdated once entries exist: the handle stays empty and is replaced on the next use (see IsOutdated).
        private readonly bool openedEmpty;

        private int usage;
        private int disposeRequested;
        private int closed;
        private long lastUseMs;

        private SegmentHandle(string indexPath, LogIndexFileHeader header, int headerSize, LogReadFile indexFile, LogCompressedIndexReader compressedIndex,
            LogReadFile segmentFile, LogCompressedSegmentReader compressed, bool openedEmpty)
        {
            this.openedEmpty = openedEmpty;
            this.header = header;
            this.headerSize = headerSize;
            this.indexFile = indexFile;
            this.compressedIndex = compressedIndex;
            this.segmentFile = segmentFile;
            this.compressed = compressed;
            zoneMapPath = Path.ChangeExtension(indexPath, LogSegmentFiles.ZoneMapExtension);
            KeyFilePath = Path.ChangeExtension(indexPath, LogSegmentFiles.KeyFileExtension);
        }

        /// <summary>Opens the files of a segment; null if the index or segment file doesn't exist (e.g. removed meanwhile).</summary>
        /// <exception cref="InvalidDataException">The index header is invalid or belongs to another segment, or a compressed file is damaged.</exception>
        public static SegmentHandle TryOpen(string indexPath, uint sequence, LogSchemaCache schemas)
        {
            LogReadFile index = null, segment = null;
            try
            {
                // The header is read through the opened file itself: a separate stream would cost another file open.
                index = new LogReadFile(indexPath);
                // Determined before reading the header: if there is an entry already, the header is final.
                long length = index.GetLength();
                var header = ReadHeader(index, schemas, out int headerSize);
                bool openedEmpty = !header.CompressedRecords && length < headerSize + header.Schema.RecordSize;
                if (header.SegmentSequence != sequence) throw new InvalidDataException($"Index file '{indexPath}' has sequence {header.SegmentSequence}, expected {sequence}.");
                var compressedIndex = header.CompressedRecords ? LogCompressedIndexReader.Open(header, headerSize, index.GetLength(), index.ReadAtMost) : null;
                string segmentPath = Path.ChangeExtension(indexPath, LogSegmentFiles.SegmentExtension);
                LogCompressedSegmentReader compressed = null;
                try
                {
                    segment = new LogReadFile(segmentPath);
                }
                catch (FileNotFoundException)
                {
                    // A closed segment may have been replaced by its compressed file, which is renamed into place before the
                    // segment file is deleted, so one of them always exists.
                    compressed = LogCompressedSegment.TryOpenFile(segmentPath);
                    if (compressed == null) throw;
                }
                return new SegmentHandle(indexPath, header, headerSize, index, compressedIndex, segment, compressed, openedEmpty);
            }
            catch (FileNotFoundException)
            {
                index?.Dispose();
                return null;
            }
            catch
            {
                index?.Dispose();
                segment?.Dispose();
                throw;
            }
        }

        // Typical headers are a few hundred bytes, so one read usually suffices.
        private const int InitialHeaderRead = 1024;

        private static LogIndexFileHeader ReadHeader(LogReadFile file, LogSchemaCache schemas, out int headerSize)
        {
            var buffer = new byte[InitialHeaderRead];
            int read = file.ReadAtMost(0, buffer, 0, buffer.Length);
            // Bytes 6..9 hold the header size; Parse validates it (and everything else) against the bytes actually read.
            if (read >= 10)
            {
                uint size = LittleEndian.ReadUInt32(buffer, 6);
                if (size > read && size <= LogIndexFileHeader.MaxSize)
                {
                    Array.Resize(ref buffer, (int)size);
                    read += file.ReadAtMost(read, buffer, read, buffer.Length - read);
                }
                else if (size < read) read = (int)size;
            }
            if (read != buffer.Length) Array.Resize(ref buffer, read);
            var header = LogIndexFileHeader.Parse(buffer, schemas);
            headerSize = buffer.Length;
            return header;
        }

        // Called under the reader's handleLock, so it cannot race with eviction.
        public void Acquire(long nowMs)
        {
            Interlocked.Increment(ref usage);
            Volatile.Write(ref lastUseMs, nowMs);
        }

        public void Release()
        {
            // Interlocked operations are full fences, so either Release or DisposeWhenUnused observes the other's write.
            if (Interlocked.Decrement(ref usage) == 0 && Volatile.Read(ref disposeRequested) != 0) CloseOnce();
        }

        // Called under handleLock; new usages also require handleLock, so an idle handle cannot be acquired concurrently.
        public bool IsIdle(long nowMs, long timeoutMs) => Volatile.Read(ref usage) == 0 && nowMs - Volatile.Read(ref lastUseMs) >= timeoutMs;

        /// <summary>Closes the files now, or when the last running read releases the handle.</summary>
        public void DisposeWhenUnused()
        {
            Interlocked.Exchange(ref disposeRequested, 1);
            if (Volatile.Read(ref usage) == 0) CloseOnce();
        }

        private void CloseOnce()
        {
            if (Interlocked.CompareExchange(ref closed, 1, 0) != 0) return;
            indexFile.Dispose();
            segmentFile?.Dispose();
            compressed?.Dispose();
            CloseZoneMapFile();
        }

        public LogIndexFileHeader Header => header;
        public LogIndexSchema Schema => header.Schema;
        public int HeaderSize => headerSize;

        /// <summary>Path of the segment's key file (see <see cref="LogKeyStatePolicy"/>); it may not exist.</summary>
        public string KeyFilePath { get; }

        /// <summary>
        /// Number of complete index records; a torn record at the tail (concurrent append) is ignored. Always 0 if the segment was empty when
        /// the handle was opened (see <see cref="IsOutdated"/>).
        /// </summary>
        public uint GetCount() => openedEmpty ? 0 : compressedIndex != null ? (uint)compressedIndex.Count : CountRecords();

        private uint CountRecords() => (uint)((indexFile.GetLength() - headerSize) / header.Schema.RecordSize);

        /// <summary>True if the segment was empty when the handle was opened, but has entries now: the segment must be opened again to see them.</summary>
        public bool IsOutdated() => openedEmpty && CountRecords() != 0;

        /// <summary>True if the index records are compressed; then the index file was replaced and later deletes go to its deleted bitmap.</summary>
        public bool IsIndexCompressed => compressedIndex != null;

        /// <summary>Length of the open index file.</summary>
        public long GetIndexFileLength() => indexFile.GetLength();

        /// <summary>Uncompressed length of the segment file.</summary>
        public long GetSegmentLength() => compressed != null ? compressed.Length : segmentFile.GetLength();

        /// <summary>Records of deleted entries are (or may be) zeroed: secure-delete segments and compacted compressed segments.</summary>
        public bool DeletedRecordsZeroed => header.SecureDelete || (compressed != null && compressed.Footer.IsCompacted);

        /// <summary>Reads <paramref name="count"/> index bytes (whole records) at <paramref name="fileOffset"/> into the start of <paramref name="buffer"/>.</summary>
        public bool ReadIndex(long fileOffset, byte[] buffer, int count) =>
            compressedIndex != null ? ReadCompressedIndex(fileOffset, buffer, count) : indexFile.TryReadExactly(fileOffset, buffer, count);

        /// <summary>Reads <paramref name="count"/> segment bytes at <paramref name="fileOffset"/> into the start of <paramref name="buffer"/>.</summary>
        public bool ReadSegment(long fileOffset, byte[] buffer, int count) =>
            compressed != null ? ReadCompressed(fileOffset, buffer, count) : segmentFile.TryReadExactly(fileOffset, buffer, count);

        // Index reads address whole records; offsets are mapped to record numbers.
        private bool ReadCompressedIndex(long offset, byte[] buffer, int count)
        {
            int recordSize = header.Schema.RecordSize;
            long relative = offset - headerSize;
            if (relative < 0 || relative % recordSize != 0 || count % recordSize != 0) return false;
            long first = relative / recordSize;
            int n = count / recordSize;
            if (first + n > compressedIndex.Count) return false;
            try
            {
                compressedIndex.Read(first, n, buffer, 0);
                return true;
            }
            catch (InvalidDataException)
            {
                // A damaged block reads like damaged records: the entries are skipped.
                return false;
            }
        }

        // Reads record entryIndex and its successor (if any) of a compressed index; returns the number of records read.
        private int ReadCompressedRecordPair(uint entryIndex, byte[] buffer)
        {
            long n = Math.Min(2, compressedIndex.Count - entryIndex);
            if (n <= 0) return 0;
            try
            {
                compressedIndex.Read(entryIndex, (int)n, buffer, 0);
                return (int)n;
            }
            catch (InvalidDataException)
            {
                return 0;
            }
        }

        private bool ReadCompressed(long offset, byte[] buffer, int count)
        {
            try
            {
                return compressed.Read(offset, buffer, 0, count) == count;
            }
            catch (InvalidDataException)
            {
                // A damaged block reads like damaged records: the entries are skipped.
                return false;
            }
        }

        /// <summary>
        /// Point read of one entry; false if it doesn't exist, is deleted, damaged or of a type that isn't selected. Only in the last case
        /// <paramref name="otherTypeId"/> is set.
        /// </summary>
        public bool TryRead<T>(uint entryIndex, TypeSelection<T> types, out LogEntry<T> entry, out ushort? otherTypeId)
        {
            entry = default;
            otherTypeId = null;
            if (openedEmpty) return false;
            var schema = header.Schema;
            int recordSize = schema.RecordSize;

            var recordBuffer = tsRecordBuffer;
            if (recordBuffer == null || recordBuffer.Length < 2 * recordSize) tsRecordBuffer = recordBuffer = new byte[2 * recordSize];
            // Reading the record and its successor in one go also tells whether they exist, without querying the index length.
            // A torn successor (concurrent append) counts as absent, like in GetCount.
            int read = compressedIndex != null
                ? ReadCompressedRecordPair(entryIndex, recordBuffer) * recordSize
                : indexFile.ReadAtMost(headerSize + (long)entryIndex * recordSize, recordBuffer, 0, 2 * recordSize);
            if (read < recordSize) return false;
            bool hasNext = read == 2 * recordSize;

            ulong flags = LogIndexRecordCodec.ReadFlags(schema, recordBuffer, 0);
            if ((flags & LogReservedFlags.Deleted) != 0) return false;
            ushort typeId = LogIndexRecordCodec.ReadTypeId(schema, recordBuffer, 0);
            if (!types.Contains(typeId))
            {
                otherTypeId = typeId;
                return false;
            }

            long position = (long)LogIndexRecordCodec.ReadPosition(schema, recordBuffer, 0);
            // Records are contiguous: the next indexed position (or the file end) bounds this record.
            long end = hasNext ? (long)LogIndexRecordCodec.ReadPosition(schema, recordBuffer, recordSize) : GetSegmentLength();
            long length = end - position;
            if (position < 0 || length < 0 || length > int.MaxValue) return false;

            var payloadBuffer = tsPayloadBuffer;
            if (payloadBuffer == null || payloadBuffer.Length < length) tsPayloadBuffer = payloadBuffer = new byte[Math.Max(length, Math.Max(256, (payloadBuffer?.Length ?? 0) * 2L))];
            if (!ReadSegment(position, payloadBuffer, (int)length)) return false;

            LogRecord record = default;
            if (LogRecordFramer.TryRead(schema, payloadBuffer, 0, (int)length, ref record) != LogRecordReadStatus.Ok) return false;
            // Decoding happens before the thread-local buffer can be reused, since this thread does not yield.
            if (!types.TryDecode(typeId, record.Payload, out T payload)) return false;

            var timestamp = header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(recordBuffer, 0));
            entry = new LogEntry<T>(new LogEntryInfo(new LogEntryId(header.SegmentSequence, entryIndex), timestamp, flags, typeId), payload);
            return true;
        }
    }
}

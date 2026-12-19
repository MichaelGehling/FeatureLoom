using FeatureLoom.Synchronization;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.LogStorage;

public sealed partial class LogReader
{
    private readonly MicroLock handleLock = new MicroLock();
    private readonly Dictionary<uint, SegmentHandle> handles = new Dictionary<uint, SegmentHandle>();
    private readonly List<uint> evictionList = new List<uint>();
    private long nextEvictionCheckTicks;

    /// <summary>
    /// Cached segment handles that were not used for this time are closed, so long-running readers
    /// do not accumulate open files. Checked lazily on handle access; no timer is involved.
    /// Default: 1 minute. <see cref="TimeSpan.Zero"/> or negative disables eviction.
    /// </summary>
    public TimeSpan HandleIdleTimeout { get; set; } = TimeSpan.FromMinutes(1);

    private SegmentList segmentList = SegmentList.Empty;
    private LogSegmentSummaryCache summaryCache;
    private DateTime segmentListStamp;
    private bool segmentListValid;
    private long segmentListChangeVersion;
    private long nextSegmentListCheckMs;
    private TimeSpan segmentListRefreshInterval = TimeSpan.FromSeconds(1);
    private static readonly DateTime MissingFileTime = DateTime.FromFileTimeUtc(0);

    /// <summary>
    /// Maximum delay until segments created or removed by another process (or a writer using a differently resolved path)
    /// become visible to queries. Within this interval, queries reuse the cached segment list instead of checking the folder's
    /// last-write time and probing for the next segment (comparatively expensive file system calls). Segments created by a <see cref="LogWriter"/> of the same
    /// process are visible immediately, as are new entries in existing segments.
    /// Default: 1 second. <see cref="TimeSpan.Zero"/> checks on every query; <see cref="Timeout.InfiniteTimeSpan"/> never checks
    /// (only same-process writers and segments found missing trigger a refresh).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative value other than <see cref="Timeout.InfiniteTimeSpan"/>.</exception>
    public TimeSpan SegmentListRefreshInterval
    {
        get => segmentListRefreshInterval;
        set
        {
            if (value < TimeSpan.Zero && value != Timeout.InfiniteTimeSpan) throw new ArgumentOutOfRangeException(nameof(value));
            using (handleLock.Lock())
            {
                segmentListRefreshInterval = value;
                // Applies the new interval from the next query on.
                nextSegmentListCheckMs = NowMs();
            }
        }
    }

    /// <summary>
    /// Returns the sorted sequences of existing segments with their valid summaries. The list is cached and refreshed when a writer of this process
    /// signals a change, a segment was found missing, or (throttled by <see cref="SegmentListRefreshInterval"/>) the folder's
    /// last-write time changed (creating or deleting files updates it) or a segment following the newest known one exists,
    /// so queries usually avoid any file system call.
    /// </summary>
    private SegmentList GetSegmentList()
    {
        long now = NowMs();
        using (handleLock.Lock())
        {
            // Read before checking the folder: a change signaled during the refresh triggers another refresh next time.
            long version = segmentListChanges.Version;
            bool forced = !segmentListValid || version != segmentListChangeVersion;
            if (!forced && now - nextSegmentListCheckMs < 0) return segmentList;

            // A missing directory yields the minimum file time (no exception), saving a separate Exists check per query.
            var stamp = System.IO.Directory.GetLastWriteTimeUtc(Directory);
            ScheduleNextSegmentListCheck(now);
            segmentListChangeVersion = version;
            if (!forced && stamp == segmentListStamp && !MayHaveNewSegment(stamp)) return segmentList;

            segmentListStamp = stamp;
            segmentListValid = true;
            if (stamp == MissingFileTime) return segmentList = SegmentList.Empty;

            var list = new List<KeyValuePair<uint, FileInfo>>();
            foreach (var file in new DirectoryInfo(Directory).GetFiles(LogSegmentFiles.IndexSearchPattern))
            {
                if (LogSegmentFiles.TryParseSequence(file.Name, out uint sequence)) list.Add(new KeyValuePair<uint, FileInfo>(sequence, file));
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            var sequences = new uint[list.Count];
            for (int i = 0; i < sequences.Length; i++) sequences[i] = list[i].Key;
            // Loaded after listing: the writer appends a segment's summary before it creates the next segment.
            return segmentList = new SegmentList(sequences, GetValidSummaries(list));
        }
    }

    /// <summary>
    /// Checks for a segment following the newest known one although the folder's last-write time did not change: on Windows the
    /// time is read from the parent folder's entry, which NTFS may update lazily, so a rollover of another process could stay
    /// unnoticed. Name lookups are always current. Must be called under handleLock.
    /// </summary>
    private bool MayHaveNewSegment(DateTime stamp)
    {
        if (stamp == MissingFileTime) return false;
        var sequences = segmentList.Sequences;
        // Listing an empty log folder is as cheap as probing.
        if (sequences.Length == 0) return true;
        try
        {
            return System.IO.Directory.GetFiles(Directory, LogSegmentFiles.GetIndexSearchPattern(unchecked(sequences[sequences.Length - 1] + 1))).Length != 0;
        }
        catch (DirectoryNotFoundException)
        {
            // Removed since the check: the next check sees the missing folder.
            return false;
        }
    }

    // Must be called under handleLock.
    private LogSegmentSummary[] GetValidSummaries(List<KeyValuePair<uint, FileInfo>> files)
    {
        if (files.Count < 2) return null;
        summaryCache ??= new LogSegmentSummaryCache(Path.Combine(Directory, LogSegmentSummaryFile.FileName));
        summaryCache.Refresh();
        if (summaryCache.Count == 0) return null;
        LogSegmentSummary[] summaries = null;
        // The last segment may be active (and the length of an open file may be stale in its directory entry), so it is never skipped by summary.
        for (int i = 0; i < files.Count - 1; i++)
        {
            var summary = summaryCache.Get(files[i].Key);
            if (summary == null || !IsValidSummary(summary, files[i].Value)) continue;
            summaries ??= new LogSegmentSummary[files.Count];
            summaries[i] = summary;
        }
        return summaries;
    }

    /// <summary>A summary describes the index file only while the file is unchanged: any append or truncation changes its length.</summary>
    private static bool IsValidSummary(LogSegmentSummary summary, FileInfo indexFile)
    {
        if (!LogSegmentFiles.TryParseStartTime(indexFile.Name, out var startTime) || startTime.Ticks != summary.StartTimeTicks) return false;
        try
        {
            return indexFile.Length == summary.IndexLength;
        }
        catch (IOException)
        {
            // Removed since listing (the length may be loaded lazily).
            return false;
        }
    }

    /// <summary>Immutable snapshot of the segment list.</summary>
    private sealed class SegmentList
    {
        public static readonly SegmentList Empty = new SegmentList(Array.Empty<uint>(), null);

        public SegmentList(uint[] sequences, LogSegmentSummary[] summaries)
        {
            Sequences = sequences;
            Summaries = summaries;
        }

        public uint[] Sequences { get; }
        /// <summary>Valid summary per segment (null entries if none), or null if no segment has one.</summary>
        public LogSegmentSummary[] Summaries { get; }
    }

    // Must be called under handleLock.
    private void ScheduleNextSegmentListCheck(long now)
    {
        var interval = segmentListRefreshInterval;
        long intervalMs = interval == Timeout.InfiniteTimeSpan ? long.MaxValue / 2 : (long)Math.Min(interval.TotalMilliseconds, int.MaxValue);
        nextSegmentListCheckMs = now + intervalMs;
    }

    private void InvalidateSegmentList()
    {
        using (handleLock.Lock()) segmentListValid = false;
    }

    private static class NotFound<T>
    {
        public static readonly Task<(bool found, LogEntry<T> entry)> Task = System.Threading.Tasks.Task.FromResult((false, default(LogEntry<T>)));
    }

    /// <summary>
    /// Returns the cached handle of a segment with an acquired usage reference, opening it on first use.
    /// Null if the segment does not exist. The caller must call <see cref="SegmentHandle.Release"/> after use.
    /// </summary>
    private SegmentHandle AcquireHandle(uint sequence)
    {
        long now = NowMs();
        using (handleLock.Lock())
        {
            CheckNotDisposed();
            if (handles.TryGetValue(sequence, out var handle) || TryOpenHandle(sequence, out handle)) handle.Acquire(now);
            // Evict after acquiring, so the requested handle is protected (in use, fresh timestamp) and not closed and reopened.
            EvictIdleHandles(now);
            return handle;
        }
    }

    // Must be called under handleLock.
    private bool TryOpenHandle(uint sequence, out SegmentHandle handle)
    {
        handle = null;
        if (!System.IO.Directory.Exists(Directory)) return false;
        var files = System.IO.Directory.GetFiles(Directory, LogSegmentFiles.GetIndexSearchPattern(sequence));
        if (files.Length != 1) return false;
        handle = SegmentHandle.TryOpen(files[0], sequence);
        if (handle == null) return false;
        handles.Add(sequence, handle);
        return true;
    }

    // Monotonic milliseconds; int TickCount would wrap after ~25 days.
    private static long NowMs() =>
#if NET
        Environment.TickCount64;
#else
        System.Diagnostics.Stopwatch.GetTimestamp() / (System.Diagnostics.Stopwatch.Frequency / 1000);
#endif

    // Must be called under handleLock. Handles in use (usage count > 0) are never closed, so lock-free reads stay safe.
    private void EvictIdleHandles(long now)
    {
        var timeout = HandleIdleTimeout;
        if (timeout <= TimeSpan.Zero || handles.Count == 0) return;
        // Only scan periodically to keep the hot path cheap.
        if (now - nextEvictionCheckTicks < 0) return;
        long timeoutMs = (long)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
        nextEvictionCheckTicks = now + Math.Max(1, timeoutMs / 4);

        foreach (var pair in handles)
        {
            if (pair.Value.IsIdle(now, timeoutMs)) evictionList.Add(pair.Key);
        }
        foreach (var sequence in evictionList)
        {
            handles[sequence].Dispose();
            handles.Remove(sequence);
        }
        evictionList.Clear();
    }

    private void DisposeHandles()
    {
        using (handleLock.Lock())
        {
            // Called after 'disposed' is set, so no new reads start; running reads finish on their handles first.
            foreach (var handle in handles.Values) handle.DisposeWhenUnused();
            handles.Clear();
        }
    }

    /// <summary>
    /// Zone map entries of a segment loaded so far. Immutable view: entries [0, EntryCount) of <see cref="Data"/> are never changed,
    /// so it can be used without locks while later loads publish new snapshots.
    /// </summary>
    private sealed class ZoneMapSnapshot
    {
        public ZoneMapSnapshot(LogZoneMapLayout layout, int blockSize, byte[] data, int entryCount, long coveredRecords, bool complete)
        {
            Layout = layout;
            BlockSize = blockSize;
            Data = data;
            EntryCount = entryCount;
            CoveredRecords = coveredRecords;
            Complete = complete;
        }

        public LogZoneMapLayout Layout { get; }
        public int BlockSize { get; }
        public byte[] Data { get; }
        public int EntryCount { get; }
        /// <summary>Index records [0, CoveredRecords) are summarized; entry i covers [i * BlockSize, (i + 1) * BlockSize).</summary>
        public long CoveredRecords { get; }
        /// <summary>The final (partial) block of a closed segment is loaded; no further entries follow.</summary>
        public bool Complete { get; }
    }

    /// <summary>
    /// Open read handles of one segment for point reads without per-call allocations.
    /// Reads re-check the index length, so entries appended by a concurrent writer become visible.
    /// On .NET 8+ reads use explicit offsets (RandomAccess) with thread-local buffers, so concurrent reads need no lock.
    /// On older targets the shared FileStream position requires serializing reads with a MicroLock.
    /// </summary>
    private sealed class SegmentHandle
    {
        private int usage;
        private int disposeRequested;
        private int closed;
        private long lastUseMs;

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

        public void Dispose() => DisposeWhenUnused();

        private void CloseOnce()
        {
            if (Interlocked.CompareExchange(ref closed, 1, 0) == 0) CloseFiles();
        }
        public LogIndexFileHeader Header => header;
        public LogIndexSchema Schema => header.Schema;
        public int HeaderSize => headerSize;

        /// <summary>Number of complete index records; a torn record at the tail (concurrent append) is ignored.</summary>
        public uint GetCount() => (uint)((GetIndexLength() - headerSize) / header.Schema.RecordSize);

        public long GetSegmentLength() => GetSegmentFileLength();

        /// <summary>Reads <paramref name="count"/> index bytes at <paramref name="fileOffset"/> into the start of <paramref name="buffer"/>.</summary>
        public bool ReadIndex(long fileOffset, byte[] buffer, int count) => ReadIndexAt(fileOffset, buffer, count);

        /// <summary>Reads <paramref name="count"/> segment bytes at <paramref name="fileOffset"/> into the start of <paramref name="buffer"/>.</summary>
        public bool ReadSegment(long fileOffset, byte[] buffer, int count) => ReadSegmentAt(fileOffset, buffer, count);

        /// <summary>
        /// Binary searches the first entry with timestamp &gt;= <paramref name="time"/> (or <paramref name="count"/> if none).
        /// Relies on non-decreasing timestamps within a segment, which the writer guarantees.
        /// </summary>
        public bool TryFindFirstAtOrAfter(DateTime time, uint count, byte[] probeBuffer, out uint index)
        {
            index = 0;
            if (time <= header.BaseTime) return true;
            int recordSize = header.Schema.RecordSize;
            uint lo = 0, hi = count;
            while (lo < hi)
            {
                uint mid = lo + (hi - lo) / 2;
                if (!ReadIndexAt(headerSize + (long)mid * recordSize, probeBuffer, recordSize)) return false;
                if (header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(probeBuffer, 0)) < time) lo = mid + 1;
                else hi = mid;
            }
            index = lo;
            return true;
        }

        /// <summary>
        /// Binary searches the first entry in [<paramref name="lo"/>, <paramref name="hi"/>) whose field value is &gt;= <paramref name="threshold"/>
        /// (&lt;= for <paramref name="descending"/> fields), or <paramref name="hi"/> if none. Relies on the order the writer enforces
        /// for <see cref="LogFieldKind.Ascending"/> / <see cref="LogFieldKind.Descending"/> fields.
        /// </summary>
        public bool TryFindFirstField(int fieldIndex, ulong threshold, bool descending, uint lo, uint hi, byte[] probeBuffer, out uint index)
        {
            index = lo;
            var schema = header.Schema;
            int recordSize = schema.RecordSize;
            while (lo < hi)
            {
                uint mid = lo + (hi - lo) / 2;
                if (!ReadIndexAt(headerSize + (long)mid * recordSize, probeBuffer, recordSize)) return false;
                ulong value = LogIndexRecordCodec.ReadField(schema, probeBuffer, 0, fieldIndex);
                if (descending ? value > threshold : value < threshold) lo = mid + 1;
                else hi = mid;
            }
            index = lo;
            return true;
        }

        private readonly MicroLock zoneMapLock = new MicroLock();
        private string zoneMapFile;
        private ZoneMapSnapshot zoneMap;
        private uint zoneMapAttemptCount = uint.MaxValue;
        private bool zoneMapIgnored;

        /// <summary>
        /// Returns the zone map entries loaded so far (null if there is no usable zone map), loading new entries first if the
        /// index has grown by a block since the last attempt. <paramref name="mayBeActive"/> is false for segments known to be closed,
        /// whose final partial block is summarized too. Load attempts are only repeated when <paramref name="count"/> changes.
        /// </summary>
        public ZoneMapSnapshot GetZoneMap(uint count, bool mayBeActive)
        {
            var snapshot = Volatile.Read(ref zoneMap);
            if (!NeedsZoneMapLoad(snapshot, count, mayBeActive)) return snapshot;
            using (zoneMapLock.Lock())
            {
                snapshot = zoneMap;
                if (!NeedsZoneMapLoad(snapshot, count, mayBeActive)) return snapshot;
                zoneMapAttemptCount = count;
                try
                {
                    if (snapshot == null)
                    {
                        if (!TryOpenZoneMap()) return null;
                        var headerBytes = new byte[LogZoneMap.HeaderSize];
                        // A shorter file is still being created; retry later.
                        if (ReadZoneMapAt(0, headerBytes, 0, headerBytes.Length) < headerBytes.Length) return null;
                        if (!LogZoneMap.TryParseHeader(headerBytes, headerBytes.Length, header, out int blockSize))
                        {
                            zoneMapIgnored = true;
                            CloseZoneMapFile();
                            return null;
                        }
                        snapshot = new ZoneMapSnapshot(new LogZoneMapLayout(header.Schema), blockSize, Array.Empty<byte>(), 0, 0, false);
                    }
                    snapshot = LoadZoneMapEntries(snapshot);
                }
                catch (IOException)
                {
                    // Optional accelerator: keep what was loaded so far and retry later.
                }
                Volatile.Write(ref zoneMap, snapshot);
                return snapshot;
            }
        }

        private bool NeedsZoneMapLoad(ZoneMapSnapshot snapshot, uint count, bool mayBeActive)
        {
            if (zoneMapIgnored || count == Volatile.Read(ref zoneMapAttemptCount)) return false;
            if (snapshot == null) return true;
            if (snapshot.Complete) return false;
            long uncovered = (long)count - snapshot.CoveredRecords;
            // The active segment only gets entries for complete blocks.
            return mayBeActive ? uncovered >= snapshot.BlockSize : uncovered > 0;
        }

        // Entries are immutable once written: new ones are appended to the data array (or a grown copy), so older snapshots stay valid.
        private ZoneMapSnapshot LoadZoneMapEntries(ZoneMapSnapshot snapshot)
        {
            int entrySize = snapshot.Layout.EntrySize;
            long offset = LogZoneMap.HeaderSize + (long)snapshot.EntryCount * entrySize;
            long available = (GetZoneMapLength() - offset) / entrySize;
            if (available <= 0) return snapshot;
            // Bounds a corrupt file length; a segment can't have more blocks than records.
            available = Math.Min(available, (uint.MaxValue / snapshot.BlockSize) + 1 - snapshot.EntryCount);
            long required = ((long)snapshot.EntryCount + available) * entrySize;
            if (required > int.MaxValue) return snapshot;
            var data = snapshot.Data;
            if (data.Length < required)
            {
                var grown = new byte[Math.Max(required, Math.Min(int.MaxValue, data.Length * 2L))];
                Buffer.BlockCopy(data, 0, grown, 0, snapshot.EntryCount * entrySize);
                data = grown;
            }
            int dataOffset = snapshot.EntryCount * entrySize;
            int read = ReadZoneMapAt(offset, data, dataOffset, (int)(available * entrySize));

            int entryCount = snapshot.EntryCount;
            long covered = snapshot.CoveredRecords;
            bool complete = false;
            // Stops at the first torn (concurrently written) or invalid entry; a torn one is completed by a later load.
            for (int pos = dataOffset; pos + entrySize <= dataOffset + read; pos += entrySize)
            {
                if (!LogZoneMap.IsValidEntry(data, pos, entrySize)) break;
                uint records = LittleEndian.ReadUInt32(data, pos);
                if (records == 0 || records > snapshot.BlockSize) break;
                entryCount++;
                covered += records;
                // Only the final entry of a closed segment summarizes a partial block.
                if (records < snapshot.BlockSize)
                {
                    complete = true;
                    break;
                }
            }
            if (entryCount == snapshot.EntryCount) return snapshot;
            return new ZoneMapSnapshot(snapshot.Layout, snapshot.BlockSize, data, entryCount, covered, complete);
        }

        private bool TryOpenZoneMap()
        {
            if (HasZoneMapFile) return true;
            try
            {
                OpenZoneMapFile(zoneMapFile);
                return true;
            }
            catch (FileNotFoundException)
            {
                // Zone maps disabled or a segment written before they existed; retried when the segment grows.
                return false;
            }
        }

#if NET
        private Microsoft.Win32.SafeHandles.SafeFileHandle zoneMapHandle;
        private bool HasZoneMapFile => zoneMapHandle != null;
        private void OpenZoneMapFile(string file) => zoneMapHandle = OpenRead(file);
        private void CloseZoneMapFile()
        {
            zoneMapHandle?.Dispose();
            zoneMapHandle = null;
        }
        private long GetZoneMapLength() => RandomAccess.GetLength(zoneMapHandle);
        private int ReadZoneMapAt(long fileOffset, byte[] buffer, int offset, int count) => ReadAtMost(zoneMapHandle, buffer.AsSpan(offset, count), fileOffset);

        private long GetIndexLength() => RandomAccess.GetLength(indexHandle);
        private long GetSegmentFileLength() => RandomAccess.GetLength(segmentHandle);
        private bool ReadIndexAt(long offset, byte[] buffer, int count) => ReadExactly(indexHandle, buffer.AsSpan(0, count), offset);
        private bool ReadSegmentAt(long offset, byte[] buffer, int count) => ReadExactly(segmentHandle, buffer.AsSpan(0, count), offset);
#else
        private FileStream zoneMapStream;
        private bool HasZoneMapFile => zoneMapStream != null;
        private void OpenZoneMapFile(string file) => zoneMapStream = OpenRead(file);
        private void CloseZoneMapFile()
        {
            zoneMapStream?.Dispose();
            zoneMapStream = null;
        }
        // Only used under zoneMapLock; the zone map stream is not shared with other reads.
        private long GetZoneMapLength() => zoneMapStream.Length;
        private int ReadZoneMapAt(long fileOffset, byte[] buffer, int offset, int count)
        {
            zoneMapStream.Position = fileOffset;
            int total = 0;
            while (total < count)
            {
                int n = zoneMapStream.Read(buffer, offset + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private long GetIndexLength() { using (readLock.Lock()) return indexStream.Length; }
        private long GetSegmentFileLength() { using (readLock.Lock()) return segmentStream.Length; }
        private bool ReadIndexAt(long offset, byte[] buffer, int count) => ReadAt(indexStream, offset, buffer, count);
        private bool ReadSegmentAt(long offset, byte[] buffer, int count) => ReadAt(segmentStream, offset, buffer, count);

        // The streams' position is shared state, so positioned reads are serialized.
        private bool ReadAt(FileStream stream, long offset, byte[] buffer, int count)
        {
            using (readLock.Lock())
            {
                stream.Position = offset;
                return ReadExactly(stream, buffer, count);
            }
        }
#endif

        private readonly LogIndexFileHeader header;
        private readonly int headerSize;
#if NET
        // Despite the 'Win32' namespace (historic naming), SafeFileHandle, File.OpenHandle and RandomAccess are fully
        // cross-platform on .NET Core/.NET 5+: on Unix the handle wraps a file descriptor and RandomAccess.Read maps to pread,
        // so offset-based, lock-free reads work identically on Windows, Linux and macOS.
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle indexHandle;
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle segmentHandle;

        // Per-thread buffers: no shared mutable state between concurrent readers.
        [ThreadStatic] private static byte[] tsRecordBuffer;
        [ThreadStatic] private static byte[] tsPayloadBuffer;

        private SegmentHandle(Microsoft.Win32.SafeHandles.SafeFileHandle indexHandle, Microsoft.Win32.SafeHandles.SafeFileHandle segmentHandle, LogIndexFileHeader header, int headerSize)
        {
            this.indexHandle = indexHandle;
            this.segmentHandle = segmentHandle;
            this.header = header;
            this.headerSize = headerSize;
        }

        public static SegmentHandle TryOpen(string indexFile, uint sequence)
        {
            Microsoft.Win32.SafeHandles.SafeFileHandle index = null, segment = null;
            try
            {
                // The header is read through the read handle itself: a separate stream would cost another file open.
                index = OpenRead(indexFile);
                var header = ReadHeader(index, out int headerSize);
                if (header.SegmentSequence != sequence) throw new InvalidDataException($"Index file '{indexFile}' has sequence {header.SegmentSequence}, expected {sequence}.");
                segment = OpenRead(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension));
                return new SegmentHandle(index, segment, header, headerSize) { zoneMapFile = Path.ChangeExtension(indexFile, LogSegmentFiles.ZoneMapExtension) };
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

        private static LogIndexFileHeader ReadHeader(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out int headerSize)
        {
            var buffer = new byte[InitialHeaderRead];
            int read = ReadAtMost(handle, buffer, 0);
            // Bytes 6..9 hold the header size; Parse validates it (and everything else) against the bytes actually read.
            if (read >= 10)
            {
                uint size = LittleEndian.ReadUInt32(buffer, 6);
                if (size > read && size <= LogIndexFileHeader.MaxSize)
                {
                    Array.Resize(ref buffer, (int)size);
                    read += ReadAtMost(handle, buffer.AsSpan(read), read);
                }
                else if (size < read) read = (int)size;
            }
            if (read != buffer.Length) Array.Resize(ref buffer, read);
            var header = LogIndexFileHeader.Parse(buffer);
            headerSize = buffer.Length;
            return header;
        }

        // FileOptions.RandomAccess is only an access-pattern hint and is ignored where unsupported.
        // FileShare is advisory on Unix; ReadWrite|Delete lets the writer append and maintenance delete files while we read.
        // On Unix a deleted file stays readable through an open handle until it is disposed.
        private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenRead(string file) =>
            File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);

        public bool TryRead<T>(uint entryIndex, LogPayloadType<T> payloadType, ushort expectedTypeId, out LogEntry<T> entry)
        {
            entry = default;
            var schema = header.Schema;
            int recordSize = schema.RecordSize;

            var recordBuffer = tsRecordBuffer;
            if (recordBuffer == null || recordBuffer.Length < 2 * recordSize) tsRecordBuffer = recordBuffer = new byte[2 * recordSize];
            // Reading the record and its successor in one go also tells whether they exist, without querying the index length.
            // A torn successor (concurrent append) counts as absent, like in GetCount.
            long indexOffset = headerSize + (long)entryIndex * recordSize;
            int read = ReadAtMost(indexHandle, recordBuffer.AsSpan(0, 2 * recordSize), indexOffset);
            if (read < recordSize) return false;
            bool hasNext = read == 2 * recordSize;

            ulong flags = LogIndexRecordCodec.ReadFlags(schema, recordBuffer, 0);
            if ((flags & LogReservedFlags.Deleted) != 0) return false;
            ushort typeId = LogIndexRecordCodec.ReadTypeId(schema, recordBuffer, 0);
            if (typeId != expectedTypeId) return false;

            long position = (long)LogIndexRecordCodec.ReadPosition(schema, recordBuffer, 0);
            // Records are contiguous: the next indexed position (or the file end) bounds this record.
            long end = hasNext ? (long)LogIndexRecordCodec.ReadPosition(schema, recordBuffer, recordSize) : RandomAccess.GetLength(segmentHandle);
            long length = end - position;
            if (position < 0 || length < 0 || length > int.MaxValue) return false;

            var payloadBuffer = tsPayloadBuffer;
            if (payloadBuffer == null || payloadBuffer.Length < length) tsPayloadBuffer = payloadBuffer = new byte[Math.Max(length, Math.Max(256, (payloadBuffer?.Length ?? 0) * 2L))];
            if (!ReadExactly(segmentHandle, payloadBuffer.AsSpan(0, (int)length), position)) return false;

            LogRecord record = default;
            if (LogBinaryRecordFraming.TryRead(schema, payloadBuffer, 0, (int)length, ref record) != LogRecordReadStatus.Ok) return false;
            // Decoding happens before the thread-local buffer can be reused, since this thread does not yield.
            if (!payloadType.Codec.TryDecode(record.Payload, out T payload)) return false;

            var timestamp = header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(recordBuffer, 0));
            entry = new LogEntry<T>(new LogEntryInfo(new LogEntryId(header.SegmentSequence, entryIndex), timestamp, flags, typeId), payload);
            return true;
        }

        private static bool ReadExactly(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> buffer, long fileOffset) => ReadAtMost(handle, buffer, fileOffset) == buffer.Length;

        /// <summary>Reads until <paramref name="buffer"/> is full or the file ends; returns the number of bytes read.</summary>
        private static int ReadAtMost(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> buffer, long fileOffset)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = RandomAccess.Read(handle, buffer.Slice(total), fileOffset + total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private void CloseFiles()
        {
            indexHandle.Dispose();
            segmentHandle.Dispose();
            CloseZoneMapFile();
        }
#else
        private readonly MicroLock readLock = new MicroLock();
        private readonly FileStream indexStream;
        private readonly FileStream segmentStream;
        private readonly byte[] recordBuffer;
        private byte[] payloadBuffer = new byte[256];
        private LogRecord record;

        private SegmentHandle(FileStream indexStream, FileStream segmentStream, LogIndexFileHeader header, int headerSize)
        {
            this.indexStream = indexStream;
            this.segmentStream = segmentStream;
            this.header = header;
            this.headerSize = headerSize;
            recordBuffer = new byte[header.Schema.RecordSize * 2];
        }

        public static SegmentHandle TryOpen(string indexFile, uint sequence)
        {
            FileStream index = null, segment = null;
            try
            {
                index = OpenRead(indexFile);
                var header = LogIndexFileHeader.Read(index);
                if (header.SegmentSequence != sequence) throw new InvalidDataException($"Index file '{indexFile}' has sequence {header.SegmentSequence}, expected {sequence}.");
                int headerSize = (int)index.Position;
                segment = OpenRead(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension));
                return new SegmentHandle(index, segment, header, headerSize) { zoneMapFile = Path.ChangeExtension(indexFile, LogSegmentFiles.ZoneMapExtension) };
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

        // bufferSize 1 disables the internal FileStream buffer: reads are exact-sized and random.
        private static FileStream OpenRead(string file) =>
            new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);

        public bool TryRead<T>(uint entryIndex, LogPayloadType<T> payloadType, ushort expectedTypeId, out LogEntry<T> entry)
        {
            entry = default;
            var schema = header.Schema;
            int recordSize = schema.RecordSize;
            using (readLock.Lock())
            {
                // Reading the record and its successor in one go also tells whether they exist (see the .NET variant).
                indexStream.Position = headerSize + (long)entryIndex * recordSize;
                int read = ReadAtMost(indexStream, recordBuffer, 2 * recordSize);
                if (read < recordSize) return false;
                bool hasNext = read == 2 * recordSize;

                ulong flags = LogIndexRecordCodec.ReadFlags(schema, recordBuffer, 0);
                if ((flags & LogReservedFlags.Deleted) != 0) return false;
                ushort typeId = LogIndexRecordCodec.ReadTypeId(schema, recordBuffer, 0);
                if (typeId != expectedTypeId) return false;

                long position = (long)LogIndexRecordCodec.ReadPosition(schema, recordBuffer, 0);
                // Records are contiguous: the next indexed position (or the file end) bounds this record.
                long end = hasNext ? (long)LogIndexRecordCodec.ReadPosition(schema, recordBuffer, recordSize) : segmentStream.Length;
                long length = end - position;
                if (position < 0 || length < 0 || length > int.MaxValue) return false;
                if (payloadBuffer.Length < length) payloadBuffer = new byte[Math.Max(length, payloadBuffer.Length * 2L)];
                segmentStream.Position = position;
                if (!ReadExactly(segmentStream, payloadBuffer, (int)length)) return false;

                if (LogBinaryRecordFraming.TryRead(schema, payloadBuffer, 0, (int)length, ref record) != LogRecordReadStatus.Ok) return false;
                if (!payloadType.Codec.TryDecode(record.Payload, out T payload)) return false;

                var timestamp = header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(recordBuffer, 0));
                entry = new LogEntry<T>(new LogEntryInfo(new LogEntryId(header.SegmentSequence, entryIndex), timestamp, flags, typeId), payload);
                return true;
            }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int count) => ReadAtMost(stream, buffer, count) == count;

        /// <summary>Reads until <paramref name="count"/> bytes are read or the stream ends; returns the number of bytes read.</summary>
        private static int ReadAtMost(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = stream.Read(buffer, offset, count - offset);
                if (n <= 0) break;
                offset += n;
            }
            return offset;
        }

        private void CloseFiles()
        {
            using (readLock.Lock())
            {
                indexStream.Dispose();
                segmentStream.Dispose();
            }
            CloseZoneMapFile();
        }
#endif
    }
}

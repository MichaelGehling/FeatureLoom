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
    // Segments and summaries with equal schemas share one instance, so queries can reuse filters across segments. Used under handleLock.
    private readonly LogSchemaCache schemaCache = new LogSchemaCache();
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
    private long indexReplacedVersion;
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
            if (stamp == MissingFileTime)
            {
                RetireRemovedHandles(Array.Empty<uint>(), null);
                return segmentList = SegmentList.Empty;
            }

            var list = new List<KeyValuePair<uint, FileInfo>>();
            foreach (var file in new DirectoryInfo(Directory).GetFiles(LogSegmentFiles.IndexSearchPattern))
            {
                if (LogSegmentFiles.TryParseSequence(file.Name, out uint sequence)) list.Add(new KeyValuePair<uint, FileInfo>(sequence, file));
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            var sequences = new uint[list.Count];
            for (int i = 0; i < sequences.Length; i++) sequences[i] = list[i].Key;
            RetireRemovedHandles(sequences, list);
            // Loaded after listing: the writer appends a segment's summary before it creates the next segment.
            return segmentList = new SegmentList(sequences, GetValidSummaries(list));
        }
    }

    /// <summary>
    /// Disposes cached handles of segments that are no longer listed (e.g. removed by retention), so direct reads
    /// (<see cref="TryReadAsync{T}"/>) stop serving their entries. Running reads finish first: a handle in use closes on release.
    /// Handles beyond the newest listed segment are kept: they may belong to a segment created after listing.
    /// Handles of closed segments whose uncompressed index was replaced by a compressed one (its listed length differs) are disposed too:
    /// later deletes only reach the new file's deleted bitmap. If a writer of this process rebuilt damaged indexes, all handles are disposed.
    /// Must be called under handleLock.
    /// </summary>
    private void RetireRemovedHandles(uint[] sequences, List<KeyValuePair<uint, FileInfo>> files)
    {
        long replacedVersion = segmentListChanges.ReplacedVersion;
        bool replaced = replacedVersion != indexReplacedVersion;
        indexReplacedVersion = replacedVersion;
        if (handles.Count == 0) return;
        uint newest = sequences.Length == 0 ? 0 : sequences[sequences.Length - 1];
        foreach (var pair in handles)
        {
            if (replaced)
            {
                evictionList.Add(pair.Key);
                continue;
            }
            if (sequences.Length != 0 && pair.Key >= newest) continue;
            int i = Array.BinarySearch(sequences, pair.Key);
            if (i < 0 || IsReplacedIndex(pair.Value, files[i].Value)) evictionList.Add(pair.Key);
        }
        foreach (var sequence in evictionList)
        {
            handles[sequence].DisposeWhenUnused();
            handles.Remove(sequence);
        }
        evictionList.Clear();
    }

    private static bool IsReplacedIndex(SegmentHandle handle, FileInfo indexFile)
    {
        if (handle.IsIndexCompressed) return false;
        try
        {
            return indexFile.Length != handle.GetIndexFileLength();
        }
        catch (IOException)
        {
            // Removed since listing (the length may be loaded lazily); the next listing retires the handle.
            return false;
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
        summaryCache ??= new LogSegmentSummaryCache(Path.Combine(Directory, LogSegmentSummaryFile.FileName), schemaCache);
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
            if (handles.TryGetValue(sequence, out var handle) && handle.IsOutdated())
            {
                handle.DisposeWhenUnused();
                handles.Remove(sequence);
                handle = null;
            }
            if (handle != null || TryOpenHandle(sequence, out handle)) handle.Acquire(now);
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
        string indexFile = LogSegmentFiles.FindIndexFile(Directory, sequence);
        if (indexFile == null) return false;
        handle = SegmentHandle.TryOpen(indexFile, sequence, schemaCache);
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
            handles[sequence].DisposeWhenUnused();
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
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

// Retention (see LogRetentionPolicy): removal of the oldest closed segments in the maintenance pass.
// Order per segment: the index file first (readers list index files, so the segment disappears at once), then all other files of the
// segment. Files of sequences below the oldest remaining index file can therefore only be leftovers of an interrupted removal; they are
// deleted on open and in each retention pass. With an archive folder, removing means moving (see LogWriter.Archive.cs): leftovers are
// moved if the archive holds the segment's index file, and kept while the archive folder is missing.
public sealed partial class LogWriter
{
    private sealed class SegmentFileSet
    {
        public uint Sequence;
        // Null if the segment has no index file (leftover or incomplete).
        public string IndexFile;
        public long Size;
        public readonly List<string> Files = new List<string>();
    }

    /// <summary>Removes the oldest closed segments that exceed the retention limits; returns the number of removed segments.</summary>
    private int ApplyRetention(uint active, long activeSize, CancellationToken token, bool automatic, ref TimeSpan? nextDue)
    {
        var policy = options.Retention;
        var segments = ListSegmentFileSets();
        int first = RemoveLeftovers(segments);
        if (first < 0) return 0;

        // Closed segments (with index file) in ascending order; the total includes every other segment file and the active segment.
        var closed = new List<SegmentFileSet>();
        long total = activeSize;
        for (int i = first; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.Sequence == active) continue;
            total += segment.Size;
            if (segment.Sequence < active && segment.IndexFile != null) closed.Add(segment);
        }

        int remove = 0;
        if (policy.MaxSegmentCount.HasValue && closed.Count > policy.MaxSegmentCount.Value) remove = closed.Count - policy.MaxSegmentCount.Value;
        if (policy.MaxTotalSize.HasValue)
        {
            for (int i = 0; i < remove; i++) total -= closed[i].Size;
            while (remove < closed.Count && total > policy.MaxTotalSize.Value) total -= closed[remove++].Size;
        }
        if (policy.MaxAge.HasValue)
        {
            var maxAge = policy.MaxAge.Value;
            // Timestamps don't decrease across segments, so the first segment that is not expired ends the check.
            while (remove < closed.Count)
            {
                TimeSpan age = DateTime.UtcNow - GetNewestEntryTime(closed[remove].IndexFile);
                if (age >= maxAge)
                {
                    remove++;
                    continue;
                }
                // Entries with future timestamps expire no earlier than MaxAge from now.
                TimeSpan remaining = age < TimeSpan.Zero ? maxAge : maxAge - age;
                if (nextDue == null || remaining < nextDue.Value) nextDue = remaining;
                break;
            }
        }
        if (policy.MinFreeDiskSpace.HasValue)
        {
            remove = AddRemovalsForFreeSpace(policy, closed, remove);
            if (nextDue == null || policy.FreeDiskSpaceCheckInterval < nextDue.Value) nextDue = policy.FreeDiskSpaceCheckInterval;
        }

        string archive = policy.ArchiveDirectory;
        int removed = 0;
        for (int i = 0; i < remove; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (i == 0 && archive != null) PrepareArchive(archive);
                if (TryRemoveClosedSegment(closed[i], archive)) removed++;
            }
            catch (Exception e) when (automatic && IsRetentionFailure(e))
            {
                // Newer segments are kept as well, so the log stays contiguous.
                OptLog.ERROR()?.Build($"{(archive != null ? "Archiving" : "Removing")} log segment '{closed[i].IndexFile}' by retention failed; retrying in {MaintenanceRetryWait}.", e);
                if (nextDue == null || MaintenanceRetryWait < nextDue.Value) nextDue = MaintenanceRetryWait;
                break;
            }
        }
        if (removed > 0)
        {
            CompactSegmentSummaries(closed[removed - 1].Sequence + 1);
            if (keyConfig != null) PurgeKeyState(closed[removed - 1].Sequence + 1);
        }
        return removed;
    }

    // Expected failures of an automatic pass, retried later (ObjectDisposedException is an InvalidOperationException, but ends the loop).
    private static bool IsRetentionFailure(Exception e) =>
        e is IOException || e is UnauthorizedAccessException || e is InvalidDataException ||
        (e is InvalidOperationException && !(e is ObjectDisposedException));

    // Set once a free-space problem was logged, reset when there is enough free space again: a lasting shortage logs once, not every check.
    private volatile bool freeSpaceWarningLogged;

    /// <summary>
    /// Free disk space safeguard (see <see cref="LogRetentionPolicy.MinFreeDiskSpace"/>): extends the <paramref name="remove"/> oldest closed
    /// segments already due by further ones until their size covers the shortfall. Returns the new number of segments to remove.
    /// </summary>
    private int AddRemovalsForFreeSpace(LogRetentionPolicy policy, List<SegmentFileSet> closed, int remove)
    {
        long min = policy.MinFreeDiskSpace.Value;
        long? free = GetFreeDiskSpace(policy, directory);
        if (free == null)
        {
            WarnFreeSpaceOnce($"The free disk space of the log folder '{directory}' can't be determined; {nameof(LogRetentionPolicy.MinFreeDiskSpace)} is not applied.");
            return remove;
        }
        if (free.Value >= min)
        {
            freeSpaceWarningLogged = false;
            return remove;
        }

        long shortfall = min - free.Value;
        long freed = 0;
        for (int i = 0; i < remove; i++) freed += closed[i].Size;
        string archive = policy.ArchiveDirectory;
        long archiveFree = long.MaxValue;
        if (archive != null)
        {
            // Moving to the same volume frees nothing: its free space is below the minimum as well, so the check below stops at once.
            archiveFree = (GetFreeDiskSpace(policy, archive) ?? 0) - freed;
        }
        int target = remove;
        while (target < closed.Count && freed < shortfall)
        {
            long size = closed[target].Size;
            if (archive != null && archiveFree - size < min) break;
            archiveFree -= size;
            freed += size;
            target++;
        }
        if (target > remove)
        {
            OptLog.WARNING()?.Build($"Free disk space of the log folder '{directory}' is {free.Value} bytes, below {nameof(LogRetentionPolicy.MinFreeDiskSpace)} ({min}); " +
                $"{(archive != null ? "archiving" : "removing")} {target - remove} more of the oldest closed segments.");
        }
        if (freed < shortfall)
        {
            WarnFreeSpaceOnce(archive != null && target < closed.Count
                ? $"Free disk space of the log folder '{directory}' is below {nameof(LogRetentionPolicy.MinFreeDiskSpace)} ({min}), but the archive folder '{archive}' has no room for more segments; they are kept."
                : $"Free disk space of the log folder '{directory}' is below {nameof(LogRetentionPolicy.MinFreeDiskSpace)} ({min}) even without its closed segments; only the active segment is left.");
        }
        return target;
    }

    private static long? GetFreeDiskSpace(LogRetentionPolicy policy, string folder)
    {
        if (policy.FreeDiskSpaceProvider != null) return policy.FreeDiskSpaceProvider(folder);
        return DiskSpace.TryGetAvailableFreeSpace(folder, out long bytes) ? bytes : (long?)null;
    }

    private void WarnFreeSpaceOnce(string message)
    {
        if (freeSpaceWarningLogged) return;
        freeSpaceWarningLogged = true;
        OptLog.WARNING()?.Build(message);
    }

    // Newest index timestamp of a closed segment (its header base time if it is empty). A damaged index falls back to its last write time.
    private static DateTime GetNewestEntryTime(string indexFile)
    {
        try
        {
            using var index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var header = index.Header;
            if (index.Count == 0) return header.BaseTime;
            var record = new byte[index.Schema.RecordSize];
            index.ReadRecord(index.Count - 1, record);
            return header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(record, 0));
        }
        catch (InvalidDataException)
        {
            return File.GetLastWriteTimeUtc(indexFile);
        }
    }

    /// <summary>
    /// Deletes all files of a closed segment, or moves them to <paramref name="archive"/> if not null, the index file first.
    /// False if it was already removed (e.g. by a concurrent pass).
    /// </summary>
    /// <exception cref="IOException">The index file can't be deleted or moved; the segment is kept.</exception>
    private bool TryRemoveClosedSegment(SegmentFileSet segment, string archive)
    {
        // Excludes compression and closed-segment deletes of the segment; appends are not blocked.
        List<string> deletedFiles = null;
        using (maintenanceLock.Lock())
        using (deleteLock.Lock())
        {
            // Dispose sets the flag while holding maintenanceLock.
            if (disposed) throw new OperationCanceledException("The log writer was disposed.");
            if (!File.Exists(segment.IndexFile)) return false;
            if (keyConfig != null) RetireKeyValues(segment);
            if (archive != null) MoveToArchive(segment.IndexFile, archive);
            else File.Delete(segment.IndexFile);
            failedCompressions.Remove(segment.Sequence);
            if (archive == null && HasSegmentEventSinks) deletedFiles = new List<string> { segment.IndexFile };
            // Listed again: a compression may have replaced the data file since the pass listed it.
            foreach (var file in System.IO.Directory.GetFiles(directory, LogSegmentFiles.GetAllFilesSearchPattern(segment.Sequence)))
            {
                RemoveOrArchive(file, archive);
                if (deletedFiles != null && !file.EndsWith(LogCompressedSegment.TempExtension, StringComparison.Ordinal)) deletedFiles.Add(file);
            }
        }
        // Lets readers of this process refresh their segment list without polling the file system.
        segmentListChanges.NotifyChanged();
        if (archive != null) LogSegmentListChanges.Get(archive).NotifyChanged();
        if (archive != null) SendSegmentEvent(LogSegmentEventKind.Archived, segment.Sequence, archive);
        else SendSegmentEvent(LogSegmentEventKind.Deleted, segment.Sequence, directory, deletedFiles);
        return true;
    }

    /// <summary>Lists all segment files of the folder grouped by sequence, in ascending order.</summary>
    private List<SegmentFileSet> ListSegmentFileSets()
    {
        var bySequence = new Dictionary<uint, SegmentFileSet>();
        foreach (var file in new DirectoryInfo(directory).GetFiles(LogSegmentFiles.AllFilesSearchPattern))
        {
            if (!LogSegmentFiles.TryParseAnySegmentFileSequence(file.Name, out uint sequence)) continue;
            if (!bySequence.TryGetValue(sequence, out var set)) bySequence[sequence] = set = new SegmentFileSet { Sequence = sequence };
            set.Files.Add(file.FullName);
            try
            {
                set.Size += file.Length;
            }
            catch (IOException)
            {
                // Removed since listing (the length may be loaded lazily).
            }
            if (file.Name.EndsWith(LogSegmentFiles.IndexExtension, StringComparison.Ordinal) && LogSegmentFiles.TryParseSequence(file.Name, out _)) set.IndexFile = file.FullName;
        }
        var list = new List<SegmentFileSet>(bySequence.Values);
        list.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        return list;
    }

    /// <summary>
    /// Removes the files of all sequences below the oldest index file (leftovers of interrupted removals, see class comment): moves them to
    /// the archive if it holds the segment's index file, keeps them while the configured archive folder is missing, deletes them otherwise.
    /// Returns the list position of the oldest segment with an index file, or -1 if there is none.
    /// </summary>
    private int RemoveLeftovers(List<SegmentFileSet> segments)
    {
        int first = segments.FindIndex(s => s.IndexFile != null);
        if (first <= 0) return first;
        string archive = options.Retention?.ArchiveDirectory;
        bool archiveExists = archive != null && System.IO.Directory.Exists(archive);
        using (maintenanceLock.Lock())
        {
            for (int i = 0; i < first; i++)
            {
                // Possibly archived data whose index file is unreachable now (e.g. an unmounted archive volume).
                if (archive != null && !archiveExists) continue;
                bool archived = archiveExists && System.IO.Directory.GetFiles(archive, LogSegmentFiles.GetIndexSearchPattern(segments[i].Sequence)).Length != 0;
                foreach (var file in segments[i].Files) RemoveOrArchive(file, archived ? archive : null);
            }
        }
        return first;
    }

    /// <summary>Removes leftovers of segment removals interrupted by a crash; called on open.</summary>
    private void RecoverRemovedSegments() => RemoveLeftovers(ListSegmentFileSets());

    /// <summary>
    /// Rewrites <c>segments.sum</c> without the entries of removed segments (sequence below <paramref name="firstKept"/>) once they outnumber
    /// the remaining ones, so the file doesn't grow forever. The rewritten file gets a new file id, so readers reload it. Optional: IO errors
    /// only leave the stale entries, which are ignored anyway.
    /// </summary>
    private void CompactSegmentSummaries(uint firstKept)
    {
        string path = SummaryFilePath;
        string tempFile = path + LogCompressedSegment.TempExtension;
        try
        {
            // Appends happen at rollover under the write lock.
            using (writeLock.Lock())
            {
                if (disposed || !File.Exists(path)) return;
                byte[] data;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
                {
                    if (stream.Length > int.MaxValue) return;
                    data = new byte[stream.Length];
                    if (!ReadExactly(stream, data, data.Length)) return;
                }
                if (!LogSegmentSummaryFile.TryParseHeader(data, data.Length, out var fileLogId) || fileLogId != logId) return;

                int stale = 0, live = 0;
                int pos = LogSegmentSummaryFile.HeaderSize;
                int entryLength;
                while ((entryLength = LogSegmentSummaryFile.GetValidEntryLength(data, pos, data.Length - pos)) > 0)
                {
                    if (ReadSummarySequence(data, pos) < firstKept) stale++;
                    else live++;
                    pos += entryLength;
                }
                if (stale == 0 || stale < live) return;

                using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
                {
                    var header = LogSegmentSummaryFile.CreateHeader(logId);
                    output.Write(header, 0, header.Length);
                    pos = LogSegmentSummaryFile.HeaderSize;
                    while ((entryLength = LogSegmentSummaryFile.GetValidEntryLength(data, pos, data.Length - pos)) > 0)
                    {
                        if (ReadSummarySequence(data, pos) >= firstKept) output.Write(data, pos, entryLength);
                        pos += entryLength;
                    }
                    output.Flush(options.Flush.FlushToDisk);
                }
                // Atomic; works while readers hold the file open (they share delete access).
                File.Replace(tempFile, path, null);
                summaryFileEnd = -1;
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            OptLog.WARNING()?.Build($"Compacting '{path}' failed.", e);
            TryDeleteFile(tempFile);
        }
    }

    // Entry layout: u32 entry length | u32 segment sequence | ...
    private static uint ReadSummarySequence(byte[] data, int entryOffset) => LittleEndian.ReadUInt32(data, entryOffset + 4);
}

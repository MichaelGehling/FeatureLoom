using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

// Maintenance of closed segments: retention (see LogWriter.Retention.cs), compression (see LogMaintenancePolicy.CompressAfter) and recovery of
// interrupted compressions.
public sealed partial class LogWriter
{
    // Held while the files of a closed segment are replaced (compression), modified (closed-segment deletes) or removed (retention).
    // Lock order: maintenanceLock -> deleteLock -> writeLock. FeatureLock, because it may be held for a whole segment compression.
    private readonly FeatureLock maintenanceLock = new FeatureLock();
    private readonly CancellationTokenSource maintenanceCts = new CancellationTokenSource();
    // Set on rollover and initially, so the automatic loop checks for due segments.
    private readonly AsyncManualResetEvent maintenanceSignal = new AsyncManualResetEvent(true);
    // Segments whose automatic compression failed; skipped by the automatic loop (logged once) until the writer is reopened. Guarded by maintenanceLock.
    private readonly HashSet<uint> failedCompressions = new HashSet<uint>();
    // Closed segments whose index was compressed or found not compressible (already compressed, empty or failed) by this writer, so passes
    // don't reopen their index files. Guarded by maintenanceLock.
    private readonly HashSet<uint> checkedIndexes = new HashSet<uint>();
    private Task maintenanceLoop;

    // Upper bound for the loop's sleep: also limits TimeSpan arithmetic and covers clock changes.
    private static readonly TimeSpan MaxMaintenanceWait = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaintenanceRetryWait = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Runs a maintenance pass now: removes the closed segments exceeding the retention limits (see <see cref="LogStorageOptions.Retention"/>), then
    /// compresses all closed segments that are due according to <see cref="LogMaintenancePolicy.CompressAfter"/> (none if it is null), then
    /// recompacts compressed segments with enough entries deleted since their compaction (see <see cref="LogMaintenancePolicy.RecompactThreshold"/>).
    /// Runs on the thread pool; concurrent passes (e.g. the automatic one, see <see cref="LogMaintenancePolicy.AutoRun"/>) never compress or
    /// remove the same segment twice.
    /// </summary>
    /// <param name="cancellationToken">Cancels the pass; a segment being compressed stays uncompressed.</param>
    /// <returns>Number of segments compressed, removed and recompacted by this pass.</returns>
    /// <exception cref="OperationCanceledException">The pass was cancelled or the writer was disposed meanwhile.</exception>
    /// <exception cref="ObjectDisposedException">The writer is disposed.</exception>
    /// <exception cref="InvalidDataException">A segment can't be compressed because its index is damaged or doesn't match the segment file; it stays uncompressed.</exception>
    /// <exception cref="IOException">
    /// The index file of a segment to remove can't be deleted or archived (or the archive can't be prepared); it and all newer segments are kept.
    /// Or a segment to recompact can't be rewritten; the other segments are recompacted and it is retried by the next pass.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="LogRetentionPolicy.ArchiveDirectory"/> holds another log; no segment is removed.
    /// </exception>
    public Task<LogMaintenanceResult> RunMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        using (writeLock.Lock()) CheckNotDisposed();
        return Task.Run(() =>
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, maintenanceCts.Token))
            {
                return RunMaintenancePass(linked.Token, false, out _);
            }
        }, cancellationToken);
    }

    private void ValidateMaintenanceOptions()
    {
        int blockSize = options.Maintenance.CompressionBlockSize;
        if (blockSize <= 0 || blockSize > LogCompressedSegment.MaxTargetBlockSize)
            throw new ArgumentException($"{nameof(LogMaintenancePolicy.CompressionBlockSize)} must be in 1..{LogCompressedSegment.MaxTargetBlockSize}.", nameof(options));
        if (options.Maintenance.CompressAfter < TimeSpan.Zero)
            throw new ArgumentException($"{nameof(LogMaintenancePolicy.CompressAfter)} must not be negative.", nameof(options));
        if (options.Maintenance.RecompactThreshold is double threshold && !(threshold >= 0 && threshold <= 1))
            throw new ArgumentException($"{nameof(LogMaintenancePolicy.RecompactThreshold)} must be between 0 and 1.", nameof(options));
        var retention = options.Retention;
        if (retention == null) return;
        if (retention.MaxAge < TimeSpan.Zero) throw new ArgumentException($"{nameof(LogRetentionPolicy.MaxAge)} must not be negative.", nameof(options));
        if (retention.MaxSegmentCount < 0) throw new ArgumentException($"{nameof(LogRetentionPolicy.MaxSegmentCount)} must not be negative.", nameof(options));
        if (retention.MaxTotalSize < 0) throw new ArgumentException($"{nameof(LogRetentionPolicy.MaxTotalSize)} must not be negative.", nameof(options));
        if (retention.MinFreeDiskSpace < 0) throw new ArgumentException($"{nameof(LogRetentionPolicy.MinFreeDiskSpace)} must not be negative.", nameof(options));
        if (retention.FreeDiskSpaceCheckInterval <= TimeSpan.Zero)
            throw new ArgumentException($"{nameof(LogRetentionPolicy.FreeDiskSpaceCheckInterval)} must be positive.", nameof(options));
        if (retention.ArchiveDirectory != null &&
            (string.IsNullOrWhiteSpace(retention.ArchiveDirectory) || IsSameDirectory(retention.ArchiveDirectory, options.Directory)))
            throw new ArgumentException($"{nameof(LogRetentionPolicy.ArchiveDirectory)} must be a folder other than the log folder.", nameof(options));
    }

    // Case-insensitive: rejects more than necessary on case-sensitive file systems, never less.
    private static bool IsSameDirectory(string a, string b) =>
        string.Equals(NormalizeDirectory(a), NormalizeDirectory(b), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDirectory(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private bool HasRetentionLimits => options.Retention?.HasLimits == true;

    private void StartMaintenance()
    {
        if ((options.Maintenance.CompressAfter == null && !HasRetentionLimits && keyConfig == null) || !options.Maintenance.AutoRun) return;
        maintenanceLoop = Task.Run(MaintenanceLoopAsync);
    }

    // Cancels running passes and waits for the automatic loop; passes started via RunMaintenanceAsync end when they release maintenanceLock.
    private void StopMaintenance()
    {
        maintenanceCts.Cancel();
        // The loop catches all exceptions and uses no captured context, so blocking is safe.
        maintenanceLoop?.GetAwaiter().GetResult();
    }

    private async Task MaintenanceLoopAsync()
    {
        var token = maintenanceCts.Token;
        while (!token.IsCancellationRequested)
        {
            // Reset before the pass: a rollover during the pass sets it again and the next wait returns immediately.
            maintenanceSignal.Reset();
            TimeSpan wait;
            try
            {
                RunMaintenancePass(token, true, out var nextDue);
                wait = nextDue ?? MaxMaintenanceWait;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build($"Log maintenance in '{directory}' failed; retrying in {MaintenanceRetryWait}.", e);
                wait = MaintenanceRetryWait;
            }
            if (wait > MaxMaintenanceWait) wait = MaxMaintenanceWait;
            // Zero would return immediately without waiting for anything; a short minimum avoids spinning on a clock jump.
            if (wait < TimeSpan.FromMilliseconds(10)) wait = TimeSpan.FromMilliseconds(10);
            await maintenanceSignal.WaitAsync(wait, token).ConfiguredAwait();
        }
    }

    /// <summary>
    /// Applies retention, then compresses all due closed segments; <paramref name="nextDue"/> is the time until the next segment expires or
    /// becomes due for compression (or a failed removal is retried).
    /// </summary>
    /// <param name="automatic">Failures are logged and remembered instead of thrown, and remembered failures are skipped.</param>
    private LogMaintenanceResult RunMaintenancePass(CancellationToken token, bool automatic, out TimeSpan? nextDue)
    {
        nextDue = null;
        var compressAfter = options.Maintenance.CompressAfter;
        bool retain = HasRetentionLimits;
        bool recompact = RecompactionEnabled;
        if (compressAfter == null && !retain && keyConfig == null && !recompact) return default;
        uint active;
        long activeSize;
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            active = activeHeader.SegmentSequence;
            activeSize = segmentEnd + indexEnd + (zoneMapStream != null ? zoneMapEnd : 0);
        }

        // Merged first: retention only removes segments covered by the key state.
        if (keyConfig != null) MergeKeyStateInPass(active, token, automatic, ref nextDue);
        int removed = retain ? ApplyRetention(active, activeSize, token, automatic, ref nextDue) : 0;
        int compressedIndexes = 0;
        int compressed = compressAfter != null ? CompressDueSegments(compressAfter.Value, active, token, automatic, ref nextDue, ref compressedIndexes) : 0;
        int recompacted = recompact ? RecompactSegments(active, token, automatic) : 0;
        return new LogMaintenanceResult(compressed, removed, compressedIndexes, recompacted);
    }

    private int CompressDueSegments(TimeSpan compressAfter, uint active, CancellationToken token, bool automatic, ref TimeSpan? nextDue, ref int compressedIndexes)
    {
        var segments = ListSegments();
        bool compressIndex = options.Maintenance.CompressIndex;
        int compressed = 0;
        for (int i = 0; i < segments.Count && segments[i].Sequence < active; i++)
        {
            token.ThrowIfCancellationRequested();
            uint sequence = segments[i].Sequence;
            string indexFile = segments[i].IndexFile;
            string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
            if (File.Exists(segmentFile))
            {
                // A segment is closed when its successor is created; the successor's start time is in its file name.
                DateTime closed = i + 1 < segments.Count && segments[i + 1].HasStartTime ? segments[i + 1].StartTime : File.GetLastWriteTimeUtc(segmentFile);
                TimeSpan age = DateTime.UtcNow - closed;
                if (age < compressAfter)
                {
                    SetIfEarlier(ref nextDue, compressAfter - age);
                    continue;
                }
                if (TryCompressClosedSegment(sequence, indexFile, segmentFile, token, automatic))
                {
                    compressed++;
                    SendSegmentEvent(LogSegmentEventKind.Compressed, sequence, directory);
                }
            }
            // Also if the segment was compressed earlier (e.g. before CompressIndex was enabled).
            if (compressIndex && TryCompressClosedIndex(sequence, indexFile, token, automatic))
            {
                compressedIndexes++;
                SendSegmentEvent(LogSegmentEventKind.IndexCompressed, sequence, directory);
            }
        }
        return compressed;
    }

    private static void SetIfEarlier(ref TimeSpan? nextDue, TimeSpan due)
    {
        if (nextDue == null || due < nextDue.Value) nextDue = due;
    }

    // To be called while holding maintenanceLock: Dispose sets the flag while holding it, so the writer isn't disposed until the lock is released.
    private void ThrowIfDisposedDuringMaintenance()
    {
        if (disposed) throw new OperationCanceledException("The log writer was disposed.");
    }

    private bool TryCompressClosedIndex(uint sequence, string indexFile, CancellationToken token, bool automatic) =>
        TryCompressFile(sequence, indexFile, checkedIndexes, token, automatic, () =>
        {
            if (checkedIndexes.Contains(sequence)) return false;
            try
            {
                long oldLength = new FileInfo(indexFile).Length;
                bool done = LogCompressedIndex.CompressIndex(indexFile, options.Maintenance.Compression, 0, token);
                checkedIndexes.Add(sequence);
                if (!done) return false;
                UpdateSegmentSummaryIndexLength(sequence, oldLength, new FileInfo(indexFile).Length);
                // Readers of this process retire handles of the replaced index right away (other processes on their next segment list refresh).
                segmentListChanges.NotifyChanged();
                return true;
            }
            catch (FileNotFoundException)
            {
                // Removed meanwhile (e.g. by retention).
                return false;
            }
        });

    private bool TryCompressClosedSegment(uint sequence, string indexFile, string segmentFile, CancellationToken token, bool automatic) =>
        TryCompressFile(sequence, segmentFile, failedCompressions, token, automatic, () =>
        {
            if (automatic && failedCompressions.Contains(sequence)) return false;
            RecoverCompressedSegment(segmentFile);
            if (!File.Exists(segmentFile)) return false;
            LogCompressedSegment.CompressSegment(indexFile, options.Maintenance.Compression, options.Maintenance.CompressionBlockSize, token, options.Maintenance.CompactClosedSegments);
            failedCompressions.Remove(sequence);
            return true;
        });

    /// <summary>
    /// Runs a compression step while holding maintenanceLock. Failures in automatic passes are logged and remembered in
    /// <paramref name="skipped"/>, in explicit passes they are thrown.
    /// </summary>
    private bool TryCompressFile(uint sequence, string file, HashSet<uint> skipped, CancellationToken token, bool automatic, Func<bool> compress)
    {
        using (maintenanceLock.Lock())
        {
            ThrowIfDisposedDuringMaintenance();
            token.ThrowIfCancellationRequested();
            try
            {
                return compress();
            }
            catch (Exception e) when (automatic && !(e is OperationCanceledException))
            {
                skipped.Add(sequence);
                OptLog.ERROR()?.Build($"Compressing log file '{file}' failed; it stays uncompressed until the log is reopened.", e);
                return false;
            }
        }
    }

    private struct SegmentFileInfo
    {
        public uint Sequence;
        public string IndexFile;
        public bool HasStartTime;
        public DateTime StartTime;
    }

    private List<SegmentFileInfo> ListSegments()
    {
        var segments = new List<SegmentFileInfo>();
        foreach (var file in System.IO.Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern))
        {
            string name = Path.GetFileName(file);
            if (!LogSegmentFiles.TryParseSequence(name, out uint sequence)) continue;
            bool hasStart = LogSegmentFiles.TryParseStartTime(name, out var start);
            segments.Add(new SegmentFileInfo { Sequence = sequence, IndexFile = file, HasStartTime = hasStart, StartTime = start });
        }
        segments.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        return segments;
    }

    /// <summary>
    /// Cleans up interrupted compressions of closed segments on open: deletes leftover temporary files and, where both the segment file and
    /// its compressed file exist, deletes the redundant one.
    /// </summary>
    private void RecoverCompressedSegments()
    {
        uint active = activeHeader.SegmentSequence;
        // Interrupted index compressions; the index itself is only replaced when complete.
        foreach (var tempFile in System.IO.Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern + LogCompressedSegment.TempExtension))
        {
            if (tempFile.EndsWith(LogSegmentFiles.IndexExtension + LogCompressedSegment.TempExtension, StringComparison.OrdinalIgnoreCase)) TryDeleteFile(tempFile);
        }
        foreach (var codec in LogSegmentCompressions.Registered)
        {
            string compressedPattern = LogSegmentFiles.Prefix + ".*" + LogSegmentFiles.SegmentExtension + codec.FileExtension;
            foreach (var tempFile in System.IO.Directory.GetFiles(directory, compressedPattern + LogCompressedSegment.TempExtension))
            {
                // Patterns with 3-character extensions also match longer extensions.
                if (tempFile.EndsWith(codec.FileExtension + LogCompressedSegment.TempExtension, StringComparison.OrdinalIgnoreCase)) TryDeleteFile(tempFile);
            }
            foreach (var compressedFile in System.IO.Directory.GetFiles(directory, compressedPattern))
            {
                if (!compressedFile.EndsWith(codec.FileExtension, StringComparison.OrdinalIgnoreCase)) continue;
                string segmentFile = compressedFile.Substring(0, compressedFile.Length - codec.FileExtension.Length);
                if (!LogSegmentFiles.TryParseSequence(Path.GetFileName(segmentFile), out uint sequence) || sequence >= active) continue;
                RecoverCompressedSegment(segmentFile);
            }
        }
    }

    // Both files exist after a crash between rename and deletion of the segment file (or a failed deletion): a compressed file is only renamed
    // into place when complete, so a valid one of the right length replaces the segment file; otherwise the compressed file is discarded.
    private void RecoverCompressedSegment(string segmentFile)
    {
        if (!File.Exists(segmentFile)) return;
        string compressedFile = LogCompressedSegment.FindCompressedFile(segmentFile);
        if (compressedFile == null) return;
        bool valid;
        try
        {
            using (var compressed = LogCompressedSegment.TryOpenFile(segmentFile))
            {
                valid = compressed != null && compressed.Length == new FileInfo(segmentFile).Length;
            }
        }
        catch (InvalidDataException)
        {
            valid = false;
        }
        if (valid) File.Delete(segmentFile);
        else File.Delete(compressedFile);
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            OptLog.WARNING()?.Build($"Deleting leftover file '{file}' failed.", e);
        }
    }
}

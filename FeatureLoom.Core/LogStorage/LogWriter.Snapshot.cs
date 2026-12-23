using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

// Snapshot: a consistent copy of the log while appends continue. Closed segments are immutable while maintenanceLock and deleteLock are
// held (no compression, retention or delete); the active segment is copied up to the end captured under writeLock, so later appends are
// excluded. Its prefix is never modified, except the index header of an empty segment, which is therefore read under writeLock.
public sealed partial class LogWriter
{
    private const int SnapshotCopyBufferSize = 64 * 1024;

    /// <summary>
    /// Copies the log into <paramref name="targetDirectory"/> while appends continue: all entries appended before the call (including
    /// queued asynchronous appends) and none appended later, with their current deleted state. The copy is a complete log folder that a
    /// <see cref="LogReader"/> reads and a <see cref="LogWriter"/> continues; it is independent of this log (backups, test data, export).
    /// </summary>
    /// <remarks>
    /// Runs on the thread pool. Maintenance (compression, retention) and deletes wait until the copy is complete, appends don't.
    /// Disposing the writer waits for a running snapshot. On failure or cancellation the copied files are removed again.
    /// </remarks>
    /// <param name="targetDirectory">Folder of the copy; must not exist or be empty, and must not be the log folder.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    /// <returns>
    /// The end of the snapshot: the copy contains exactly the entries with smaller ids, and a <see cref="LogReader"/> of the copy returns
    /// it as its end id.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="targetDirectory"/> is empty or the log folder.</exception>
    /// <exception cref="IOException"><paramref name="targetDirectory"/> is not empty, or a file can't be copied.</exception>
    /// <exception cref="ObjectDisposedException">The writer is disposed.</exception>
    /// <exception cref="OperationCanceledException">The snapshot was cancelled.</exception>
    public async Task<LogEntryId> CreateSnapshotAsync(string targetDirectory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory)) throw new ArgumentException("The target folder must be set.", nameof(targetDirectory));
        if (IsSameDirectory(targetDirectory, directory)) throw new ArgumentException("The target folder must not be the log folder.", nameof(targetDirectory));
        using (writeLock.Lock()) CheckNotDisposed();
        await DrainAsync(cancellationToken).ConfiguredAwait();
        return await Task.Run(() => CreateSnapshot(targetDirectory, cancellationToken), cancellationToken).ConfiguredAwait();
    }

    /// <summary>The prefix of an active segment file to copy; <see cref="Data"/> holds it already if it was read under writeLock.</summary>
    private struct ActiveFilePrefix
    {
        public string Path;
        public long Length;
        public byte[] Data;
    }

    private LogEntryId CreateSnapshot(string target, CancellationToken token)
    {
        bool createdFolder = !System.IO.Directory.Exists(target);
        if (!createdFolder)
        {
            using var entries = System.IO.Directory.EnumerateFileSystemEntries(target).GetEnumerator();
            if (entries.MoveNext()) throw new IOException($"The snapshot folder '{target}' is not empty.");
        }
        System.IO.Directory.CreateDirectory(target);
        var created = new List<string>();
        try
        {
            LogEntryId end;
            LogMetadataFiles metadata;
            var buffer = new byte[SnapshotCopyBufferSize];
            using (maintenanceLock.Lock())
            using (deleteLock.Lock())
            {
                var active = new List<ActiveFilePrefix>(3);
                using (writeLock.Lock())
                {
                    CheckNotDisposed();
                    segmentStream.Flush();
                    indexStream.Flush();
                    FlushZoneMap(false);
                    end = new LogEntryId(activeHeader.SegmentSequence, entryCount);
                    bool read = entryCount == 0;
                    active.Add(CaptureActivePrefix(segmentStream.Name, segmentEnd, read));
                    active.Add(CaptureActivePrefix(indexStream.Name, indexEnd, read));
                    if (zoneMapStream != null) active.Add(CaptureActivePrefix(zoneMapStream.Name, zoneMapEnd, read));
                    metadata = CaptureMetadataFiles(true);
                }

                foreach (var segment in ListSegmentFileSets())
                {
                    // Leftovers of interrupted removals and incomplete sets have no index file; the active segment is copied below.
                    if (segment.Sequence >= end.SegmentSequence || segment.IndexFile == null) continue;
                    foreach (var file in segment.Files)
                    {
                        if (file.EndsWith(LogCompressedSegment.TempExtension, StringComparison.Ordinal)) continue;
                        token.ThrowIfCancellationRequested();
                        CopyFilePrefix(file, GetArchivePath(target, file), -1, buffer, created, token);
                    }
                }
                foreach (var prefix in active)
                {
                    token.ThrowIfCancellationRequested();
                    string targetFile = GetArchivePath(target, prefix.Path);
                    if (prefix.Data != null) WriteNewFile(targetFile, prefix.Data, created);
                    else CopyFilePrefix(prefix.Path, targetFile, prefix.Length, buffer, created, token);
                }
            }
            // The schema last: a folder without it is no usable log (e.g. after a crash during the copy).
            WriteNewFile(Path.Combine(target, LogPayloadTypeMap.FileName), metadata.TypeMap, created);
            WriteNewFile(Path.Combine(target, LogHandleTableFile.FileName), metadata.HandleTable, created);
            WriteNewFile(Path.Combine(target, LogSegmentSummaryFile.FileName), metadata.Summaries, created);
            WriteNewFile(Path.Combine(target, LogKeyStateFiles.StateFileName), metadata.KeyState, created);
            WriteNewFile(Path.Combine(target, LogKeyStateFiles.RetiredFileName), metadata.RetiredValues, created);
            WriteNewFile(Path.Combine(target, LogSchemaFile.FileName), metadata.Schema, created);
            return end;
        }
        catch
        {
            foreach (var file in created) TryDeleteFile(file);
            if (createdFolder)
            {
                try
                {
                    System.IO.Directory.Delete(target);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    OptLog.WARNING()?.Build($"Removing the folder of the failed snapshot '{target}' failed.", e);
                }
            }
            throw;
        }
    }

    private static ActiveFilePrefix CaptureActivePrefix(string path, long length, bool read) => new ActiveFilePrefix
    {
        Path = path,
        Length = length,
        Data = read ? ReadSharedFile(path, length) ?? throw new IOException($"'{path}' doesn't exist.") : null,
    };

    /// <summary>Copies the first <paramref name="length"/> bytes (all if negative) of a file that may be written meanwhile, flushed to disk.</summary>
    private static void CopyFilePrefix(string source, string target, long length, byte[] buffer, List<string> created, CancellationToken token)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        if (length < 0) length = input.Length;
        else if (input.Length < length) throw new IOException($"'{source}' is shorter than expected.");
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        created.Add(target);
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) throw new IOException($"'{source}' was truncated while it was copied.");
            output.Write(buffer, 0, read);
            remaining -= read;
        }
        output.Flush(true);
    }

    private static void WriteNewFile(string path, byte[] data, List<string> created)
    {
        if (data == null) return;
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        created.Add(path);
        output.Write(data, 0, data.Length);
        output.Flush(true);
    }
}

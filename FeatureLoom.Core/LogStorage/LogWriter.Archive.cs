using System;
using System.IO;
using FeatureLoom.Logging;

namespace FeatureLoom.LogStorage;

// Archiving (see LogRetentionPolicy.ArchiveDirectory) and the file helpers shared with snapshots (see LogWriter.Snapshot.cs).
// An archive has the layout of a log folder: segment files plus copies of the metadata files, so a LogReader can read it.
public sealed partial class LogWriter
{
    /// <summary>Bytes of the metadata files a copy of the log needs; null for files that don't exist.</summary>
    private sealed class LogMetadataFiles
    {
        public byte[] Schema;
        public byte[] TypeMap;
        public byte[] HandleTable;
        public byte[] Summaries;
        public byte[] KeyState;
        public byte[] RetiredValues;
    }

    /// <summary>
    /// Reads the metadata files consistently with the written entries: every type and handle referenced by a written record is included.
    /// Must be called under writeLock.
    /// </summary>
    private LogMetadataFiles CaptureMetadataFiles(bool includeSummaries)
    {
        long handleTableLength = -1;
        if (handleTableStream != null)
        {
            // Entries may still be in the stream buffer; only the length the writer tracks is valid (a failed append truncates the rest).
            handleTableStream.Flush();
            handleTableLength = handleTableEnd;
        }
        return new LogMetadataFiles
        {
            Schema = ReadSharedFile(Path.Combine(directory, LogSchemaFile.FileName), -1),
            TypeMap = ReadSharedFile(Path.Combine(directory, LogPayloadTypeMap.FileName), -1),
            HandleTable = handleTableStream != null ? ReadSharedFile(Path.Combine(directory, LogHandleTableFile.FileName), handleTableLength) : null,
            Summaries = includeSummaries ? ReadSharedFile(SummaryFilePath, -1) : null,
            // Only written under maintenanceLock, which snapshots hold.
            KeyState = includeSummaries && keyConfig != null ? ReadSharedFile(KeyStatePath, -1) : null,
            RetiredValues = includeSummaries && keyConfig != null ? ReadSharedFile(RetiredValuesPath, -1) : null,
        };
    }

    /// <summary>Reads a file (at most <paramref name="maxLength"/> bytes, all if negative) while others may write it; null if it doesn't exist.</summary>
    private static byte[] ReadSharedFile(string path, long maxLength)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            long length = maxLength < 0 ? stream.Length : Math.Min(maxLength, stream.Length);
            if (length > int.MaxValue) throw new IOException($"'{path}' is too large to be copied.");
            var data = new byte[length];
            if (!ReadExactly(stream, data, data.Length)) throw new IOException($"'{path}' was truncated while it was read.");
            return data;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates the archive folder (if needed), rejects an archive of another log and updates its metadata files, so archived records never
    /// reference unknown types or handles. Called once per retention pass before the first segment is moved.
    /// </summary>
    /// <exception cref="InvalidOperationException">The archive belongs to another log.</exception>
    private void PrepareArchive(string archive)
    {
        System.IO.Directory.CreateDirectory(archive);
        if (LogSchemaFile.TryLoad(archive, out _, out Guid archiveLogId) && archiveLogId != logId)
            throw new InvalidOperationException($"The archive folder '{archive}' holds another log (log id {archiveLogId} instead of {logId}).");
        LogMetadataFiles metadata;
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            metadata = CaptureMetadataFiles(false);
        }
        // The schema first: it claims the folder for this log.
        WriteFileIfChanged(Path.Combine(archive, LogSchemaFile.FileName), metadata.Schema);
        WriteFileIfChanged(Path.Combine(archive, LogPayloadTypeMap.FileName), metadata.TypeMap);
        WriteFileIfChanged(Path.Combine(archive, LogHandleTableFile.FileName), metadata.HandleTable);
    }

    /// <summary>Replaces a file atomically (temp file, flushed to disk, then replace), unless it already has the content.</summary>
    private static void WriteFileIfChanged(string path, byte[] data)
    {
        if (data == null) return;
        var existing = ReadSharedFile(path, -1);
        if (existing != null && BytesEqual(existing, data)) return;
        string tempFile = path + LogCompressedSegment.TempExtension;
        try
        {
            using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                output.Write(data, 0, data.Length);
                output.Flush(true);
            }
            // Works while readers hold the file open (they share delete access).
            if (existing != null) File.Replace(tempFile, path, null);
            else File.Move(tempFile, path);
        }
        catch
        {
            TryDeleteFile(tempFile);
            throw;
        }
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static string GetArchivePath(string archive, string file) => Path.Combine(archive, Path.GetFileName(file));

    /// <summary>Moves a file into the archive, replacing an existing one (left behind by an interrupted move). Copies across volumes.</summary>
    private static void MoveToArchive(string file, string archive)
    {
        string target = GetArchivePath(archive, file);
#if NET
        File.Move(file, target, true);
#else
        if (File.Exists(target)) File.Delete(target);
        File.Move(file, target);
#endif
    }

    private static void TryMoveToArchive(string file, string archive)
    {
        try
        {
            MoveToArchive(file, archive);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // The index file is archived already, so the next retention pass or open completes the move.
            OptLog.WARNING()?.Build($"Moving '{file}' to the archive '{archive}' failed; retrying later.", e);
        }
    }

    // Files of segments being removed: archived (if configured), temp files are always deleted.
    private static void RemoveOrArchive(string file, string archive)
    {
        if (archive == null || file.EndsWith(LogCompressedSegment.TempExtension, StringComparison.Ordinal)) TryDeleteFile(file);
        else TryMoveToArchive(file, archive);
    }
}

using System;
using System.Collections.Generic;
using System.IO;

namespace FeatureLoom.LogStorage;

// Handle fields: source values are interned in the log's lookup table (handles.tbl, see LogHandleTableFile).
// Crash consistency: a new table entry is flushed to the OS before the index record referencing it is written, and the table is
// fsynced before index data at FlushStreams (with FlushToDisk) and at every rollover. After a power loss, the active segment can still
// reference handles whose table entries were lost; they are restored from the record headers on open, or at least never reassigned.
public sealed partial class LogWriter
{
    private int[] handleFields;
    private LogHandleTable handleTable;
    // Per schema field (null/0 for other kinds).
    private LogHandleTable.Field[] handleTableFields;
    private ulong[] nextHandles;
    // Last source instance and its stored handle per field: repeated sources skip the dictionary lookup.
    private string[] lastHandleSources;
    private ulong[] lastHandles;
    private FileStream handleTableStream;
    private long handleTableEnd;
    private bool handleTableUnsynced;

    private void InitHandleFields()
    {
        var list = new List<int>();
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Kind == LogFieldKind.Handle) list.Add(i);
        }
        handleFields = list.ToArray();
        if (handleFields.Length == 0) return;
        handleTableFields = new LogHandleTable.Field[schema.Fields.Count];
        nextHandles = new ulong[schema.Fields.Count];
        lastHandleSources = new string[schema.Fields.Count];
        lastHandles = new ulong[schema.Fields.Count];
    }

    /// <summary>
    /// Value to store for <paramref name="source"/> in Handle field <paramref name="fieldIndex"/>: 0 for null/empty, the interned handle,
    /// or <paramref name="maxValue"/> (overflow handle) if the handle doesn't fit the field.
    /// </summary>
    private ulong GetHandle(int fieldIndex, string source, ulong maxValue)
    {
        if (string.IsNullOrEmpty(source)) return 0;
        if (ReferenceEquals(source, lastHandleSources[fieldIndex])) return lastHandles[fieldIndex];
        var tableField = handleTableFields[fieldIndex];
        if (tableField == null || !tableField.TryGetHandle(source, out ulong handle))
        {
            // A full field stores new values as overflow; they get a handle once the field grows.
            handle = nextHandles[fieldIndex] < maxValue ? AddHandle(fieldIndex, nextHandles[fieldIndex], source, true) : maxValue;
        }
        if (handle > maxValue) handle = maxValue;
        lastHandleSources[fieldIndex] = source;
        lastHandles[fieldIndex] = handle;
        return handle;
    }

    /// <summary>Appends <paramref name="source"/> with <paramref name="handle"/> to the table (and the field declaration if needed).</summary>
    private ulong AddHandle(int fieldIndex, ulong handle, string source, bool flushToOs)
    {
        string name = schema.Fields[fieldIndex].Name;
        var tableField = handleTableFields[fieldIndex];
        byte[] fieldEntry = null;
        ushort slot;
        if (tableField == null)
        {
            if (handleTable.FieldCount > ushort.MaxValue) throw new InvalidOperationException("The lookup table has too many fields.");
            slot = (ushort)handleTable.FieldCount;
            fieldEntry = LogHandleTableFile.CreateFieldEntry(slot, name);
        }
        else slot = tableField.Slot;
        var valueEntry = LogHandleTableFile.CreateValueEntry(slot, handle, source);

        try
        {
            if (fieldEntry != null) handleTableStream.Write(fieldEntry, 0, fieldEntry.Length);
            handleTableStream.Write(valueEntry, 0, valueEntry.Length);
            // Before the index record referencing the handle is written: a process crash can't lose the entry.
            if (flushToOs) handleTableStream.Flush();
        }
        catch
        {
            TryTruncate(handleTableStream, handleTableEnd);
            throw;
        }
        handleTableEnd += (fieldEntry?.Length ?? 0) + valueEntry.Length;
        handleTableUnsynced = true;
        if (tableField == null) handleTableFields[fieldIndex] = tableField = handleTable.AddField(name);
        tableField.TryAdd(source, handle);
        if (handle >= nextHandles[fieldIndex]) nextHandles[fieldIndex] = handle + 1;
        return handle;
    }

    /// <summary>Fsyncs pending table entries (before index data that may reference them becomes durable).</summary>
    private void SyncHandleTable()
    {
        if (!handleTableUnsynced) return;
        handleTableStream.Flush(true);
        handleTableUnsynced = false;
    }

    /// <summary>
    /// Opens or creates the lookup table if the schema has Handle fields. A torn or invalid tail is truncated. A missing, corrupt or
    /// foreign table is rebuilt from the record headers of all segments; otherwise only the active segment is checked for handles
    /// whose entries were lost (see class comment).
    /// </summary>
    /// <param name="activeIndexFile">Index file of the recovered active segment; null if the log has no segments yet.</param>
    private void OpenHandleTable(string activeIndexFile)
    {
        if (handleFields.Length == 0) return;
        if (handleTableStream != null)
        {
            // Opened before to repair index files; the active segment may have been one of them.
            if (activeIndexFile != null) RepairHandleTable(new[] { activeIndexFile });
            return;
        }
        string path = Path.Combine(directory, LogHandleTableFile.FileName);
        handleTableStream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096);
        handleTable = new LogHandleTable();
        long length = handleTableStream.Length;
        if (length > int.MaxValue) throw new InvalidDataException($"'{LogHandleTableFile.FileName}' is too large.");
        bool valid = false;
        if (length >= LogHandleTableFile.HeaderSize)
        {
            var data = new byte[length];
            handleTableStream.Position = 0;
            valid = LogFileIO.TryReadExactly(handleTableStream, data, data.Length) &&
                LogHandleTableFile.TryParseHeader(data, data.Length, out Guid tableLogId) && tableLogId == logId;
            if (valid)
            {
                handleTableEnd = LogHandleTableFile.HeaderSize + handleTable.Load(data, LogHandleTableFile.HeaderSize, data.Length - LogHandleTableFile.HeaderSize);
                if (handleTableEnd != length) handleTableStream.SetLength(handleTableEnd);
            }
        }
        if (!valid)
        {
            handleTable = new LogHandleTable();
            handleTableStream.SetLength(0);
            var header = LogHandleTableFile.CreateHeader(logId);
            handleTableStream.Write(header, 0, header.Length);
            handleTableStream.Flush(true);
            handleTableEnd = header.Length;
        }
        handleTableStream.Position = handleTableEnd;

        foreach (int i in handleFields)
        {
            var tableField = handleTable.GetField(schema.Fields[i].Name);
            handleTableFields[i] = tableField;
            nextHandles[i] = (tableField?.MaxHandle ?? 0) + 1;
        }

        IEnumerable<string> files = valid
            ? (activeIndexFile != null ? new[] { activeIndexFile } : Array.Empty<string>())
            : System.IO.Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern);
        RepairHandleTable(files);
    }

    /// <summary>
    /// Restores table entries for handles referenced by the index files but missing in the table (beyond its max handle per field),
    /// using the sources in the record headers. Handles that can't be restored are still never reassigned.
    /// </summary>
    private void RepairHandleTable(IEnumerable<string> indexFiles)
    {
        int fieldCount = schema.Fields.Count;
        var tableMax = new ulong[fieldCount];
        var seenMax = new ulong[fieldCount];
        var missing = new SortedDictionary<ulong, string>[fieldCount];
        foreach (int i in handleFields) tableMax[i] = handleTableFields[i]?.MaxHandle ?? 0;
        foreach (var file in indexFiles) ScanSegmentHandles(file, tableMax, seenMax, missing);

        bool added = false;
        foreach (int i in handleFields)
        {
            if (missing[i] != null)
            {
                // Ascending order keeps handles increasing within the table.
                foreach (var pair in missing[i])
                {
                    if (pair.Value == null || handleTableFields[i]?.Contains(pair.Value) == true) continue;
                    AddHandle(i, pair.Key, pair.Value, false);
                    added = true;
                }
            }
            if (seenMax[i] >= nextHandles[i]) nextHandles[i] = seenMax[i] + 1;
        }
        if (added)
        {
            handleTableStream.Flush(true);
            handleTableUnsynced = false;
        }
    }

    private void ScanSegmentHandles(string indexFile, ulong[] tableMax, ulong[] seenMax, SortedDictionary<ulong, string>[] missing)
    {
        Stream segment = null;
        try
        {
            using var index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var segmentSchema = index.Schema;
            // Writer field index -> segment field index of the same Handle field, or -1.
            var mapped = new int[schema.Fields.Count];
            bool any = false;
            foreach (int i in handleFields)
            {
                mapped[i] = segmentSchema.TryGetFieldIndex(schema.Fields[i].Name, out int segmentIndex) && segmentSchema.Fields[segmentIndex].Kind == LogFieldKind.Handle ? segmentIndex : -1;
                any |= mapped[i] >= 0;
            }
            if (!any) return;

            int recordSize = segmentSchema.RecordSize;
            long count = index.Count;
            int chunkRecords = Math.Max(1, StreamBufferSize / recordSize);
            var buffer = new byte[chunkRecords * recordSize];
            string[] sources = null;
            for (long first = 0; first < count; first += chunkRecords)
            {
                int n = (int)Math.Min(chunkRecords, count - first);
                index.ReadRecords(first, n, buffer);
                for (int r = 0; r < n; r++)
                {
                    int offset = r * recordSize;
                    foreach (int i in handleFields)
                    {
                        int segmentIndex = mapped[i];
                        if (segmentIndex < 0) continue;
                        ulong value = LogIndexRecordCodec.ReadField(segmentSchema, buffer, offset, segmentIndex);
                        if (value == 0 || value >= segmentSchema.Fields[segmentIndex].MaxValue) continue;
                        if (value > seenMax[i]) seenMax[i] = value;
                        if (value <= tableMax[i]) continue;
                        missing[i] ??= new SortedDictionary<ulong, string>();
                        if (missing[i].TryGetValue(value, out string known) && known != null) continue;
                        if (segment == null) segment = OpenClosedSegmentForRead(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension));
                        sources ??= new string[segmentSchema.Fields.Count];
                        long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, buffer, offset);
                        missing[i][value] = TryReadSource(segment, segmentSchema, position, segmentIndex, sources);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            // Unreadable segments can't reference recoverable handles; readers can't read them either.
        }
        finally
        {
            segment?.Dispose();
        }
    }

    // The segment file or, if the segment was compressed, a stream over its compressed file.
    private static Stream OpenClosedSegmentForRead(string segmentFile)
    {
        try
        {
            return new FileStream(segmentFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        }
        catch (FileNotFoundException)
        {
            var compressed = LogCompressedSegment.TryOpenFile(segmentFile) ?? throw new FileNotFoundException("Segment file not found.", segmentFile);
            return new LogCompressedSegmentStream(compressed);
        }
    }

    private static string TryReadSource(Stream segment, LogIndexSchema segmentSchema, long position, int fieldIndex, string[] sources)
    {
        if (!segmentSchema.HasFullHeader) return null;
        long length = ReadRecordLength(segment, segmentSchema, position, segment.Length);
        if (length <= 0 || length > int.MaxValue) return null;
        var data = new byte[length];
        segment.Position = position;
        if (!LogFileIO.TryReadExactly(segment, data, data.Length)) return null;
        Array.Clear(sources, 0, sources.Length);
        var record = new LogRecord { FieldSources = sources };
        if (LogBinaryRecordFraming.TryRead(segmentSchema, data, 0, data.Length, ref record) != LogRecordReadStatus.Ok) return null;
        string source = sources[fieldIndex];
        return string.IsNullOrEmpty(source) ? null : source;
    }

    private void CloseHandleTable()
    {
        handleTableStream?.Dispose();
        handleTableStream = null;
    }
}

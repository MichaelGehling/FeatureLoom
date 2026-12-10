using System;
using System.IO;

namespace FeatureLoom.LogStorage;

// Order enforcement of Ascending / Descending fields. The last stored values are carried across rollovers and restored on open,
// so the order holds for the whole log; readers rely on it per segment for binary search.
public sealed partial class LogWriter
{
    private int[] monotonicFields;
    private ulong[] lastMonotonicValues;
    private bool[] hasLastMonotonicValue;

    private void InitMonotonicFields()
    {
        int n = 0;
        foreach (var field in schema.Fields)
        {
            if (IsMonotonic(field.Kind)) n++;
        }
        monotonicFields = new int[n];
        lastMonotonicValues = new ulong[n];
        hasLastMonotonicValue = new bool[n];
        n = 0;
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            if (IsMonotonic(schema.Fields[i].Kind)) monotonicFields[n++] = i;
        }
    }

    private static bool IsMonotonic(LogFieldKind kind) => kind == LogFieldKind.Ascending || kind == LogFieldKind.Descending;

    /// <summary>Clamps or rejects values in <see cref="fieldValues"/> that would break the order of monotonic fields.</summary>
    private void ApplyMonotonicOrder()
    {
        for (int m = 0; m < monotonicFields.Length; m++)
        {
            if (!hasLastMonotonicValue[m]) continue;
            int i = monotonicFields[m];
            ulong value = fieldValues[i];
            ulong last = lastMonotonicValues[m];
            bool descending = schema.Fields[i].Kind == LogFieldKind.Descending;
            if (descending ? value <= last : value >= last) continue;
            if (options.MonotonicFieldViolation == LogMonotonicFieldViolation.Reject)
                throw new ArgumentException($"Value {value} of {schema.Fields[i].Kind} field '{schema.Fields[i].Name}' is {(descending ? "larger" : "smaller")} than the previous value {last}.");
            fieldValues[i] = last;
        }
    }

    /// <summary>Remembers the values of the entry just written.</summary>
    private void RememberMonotonicValues()
    {
        for (int m = 0; m < monotonicFields.Length; m++)
        {
            lastMonotonicValues[m] = fieldValues[monotonicFields[m]];
            hasLastMonotonicValue[m] = true;
        }
    }

    /// <summary>
    /// Restores the last values from the last entry of the recovered active segment, or of the previous segment if the active one is empty.
    /// Fields are mapped by name and kind. If the previous segment can't be read, the order only holds from the active segment on.
    /// </summary>
    private void RestoreMonotonicValues()
    {
        if (monotonicFields.Length == 0) return;
        if (entryCount > 0)
        {
            var record = new byte[activeHeader.Schema.RecordSize];
            ReadIndexRecord(indexStream, indexHeaderSize, record.Length, entryCount - 1, record);
            indexStream.Position = indexEnd;
            RestoreMonotonicValues(activeHeader.Schema, record);
            return;
        }

        uint previous = activeHeader.SegmentSequence - 1;
        if (previous == 0) return;
        try
        {
            var files = System.IO.Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(previous));
            if (files.Length != 1) return;
            using var stream = new FileStream(files[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = LogIndexFileHeader.Read(stream);
            long headerSize = stream.Position;
            int recordSize = header.Schema.RecordSize;
            long count = (stream.Length - headerSize) / recordSize;
            if (count == 0) return;
            var record = new byte[recordSize];
            ReadIndexRecord(stream, headerSize, recordSize, count - 1, record);
            RestoreMonotonicValues(header.Schema, record);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            // Optional continuity; the active segment stays ordered on its own.
        }
    }

    private void RestoreMonotonicValues(LogIndexSchema segmentSchema, byte[] record)
    {
        for (int m = 0; m < monotonicFields.Length; m++)
        {
            var field = schema.Fields[monotonicFields[m]];
            if (!segmentSchema.TryGetFieldIndex(field.Name, out int index) || segmentSchema.Fields[index].Kind != field.Kind) continue;
            lastMonotonicValues[m] = LogIndexRecordCodec.ReadField(segmentSchema, record, 0, index);
            hasLastMonotonicValue[m] = true;
        }
    }
}

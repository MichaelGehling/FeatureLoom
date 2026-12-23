using System;
using System.IO;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

// Segment summary file (segments.sum) maintenance: at rollover, the zone map of the closed segment is merged into one summary entry.
// Optional accelerator: IO errors only skip summaries, they never fail appends.
public sealed partial class LogWriter
{
    // Validated end of the summary file; a different file length on the next append triggers revalidation.
    private long summaryFileEnd = -1;

    private string SummaryFilePath => Path.Combine(directory, LogSegmentSummaryFile.FileName);

    /// <summary>Appends the summary of the active segment before it is closed by a rollover. Requires a complete zone map.</summary>
    private void AppendSegmentSummary()
    {
        if (zoneMapStream == null || entryCount == 0) return;
        try
        {
            var entry = CreateSegmentSummaryEntry();
            if (entry != null) WriteSegmentSummaryEntry(entry);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            summaryFileEnd = -1;
        }
    }

    private byte[] CreateSegmentSummaryEntry()
    {
        var layout = zoneMapBuilder.Layout;
        int entrySize = layout.EntrySize;
        long entriesLength = zoneMapEnd - LogZoneMap.HeaderSize;
        if (entriesLength <= 0 || entriesLength % entrySize != 0) return null;

        // Setting the position flushes the write buffer, so all written entries are read back.
        zoneMapStream.Position = LogZoneMap.HeaderSize;
        var merged = new LogZoneMapBuilder(layout);
        int chunkEntries = Math.Max(1, 64 * 1024 / entrySize);
        var chunk = new byte[(int)Math.Min(entriesLength, (long)chunkEntries * entrySize)];
        long remaining = entriesLength / entrySize;
        while (remaining > 0)
        {
            int entries = (int)Math.Min(chunkEntries, remaining);
            if (!ReadExactly(zoneMapStream, chunk, entries * entrySize)) return null;
            for (int i = 0; i < entries; i++)
            {
                if (!LogZoneMap.IsValidEntry(chunk, i * entrySize, entrySize)) return null;
                merged.AddEntry(chunk, i * entrySize);
            }
            remaining -= entries;
        }
        zoneMapStream.Position = zoneMapEnd;
        // Only a zone map covering exactly all records describes the segment.
        if (merged.Count != entryCount) return null;
        var zoneMapEntry = new byte[entrySize];
        merged.WriteEntry(zoneMapEntry, 0);

        var segmentSchema = activeHeader.Schema;
        var record = new byte[segmentSchema.RecordSize];
        ReadIndexRecord(indexStream, indexHeaderSize, record.Length, 0, record);
        var first = activeHeader.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(record, 0));
        ReadIndexRecord(indexStream, indexHeaderSize, record.Length, entryCount - 1, record);
        var last = activeHeader.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(record, 0));
        indexStream.Position = indexEnd;

        if (!LogSegmentFiles.TryParseStartTime(Path.GetFileName(indexStream.Name), out var startTime)) return null;
        return LogSegmentSummaryFile.CreateEntry(activeHeader.SegmentSequence, startTime, indexEnd, first, last, segmentSchema, zoneMapEntry);
    }

    private void WriteSegmentSummaryEntry(byte[] entry)
    {
        using (var stream = new FileStream(SummaryFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1))
        {
            if (summaryFileEnd < 0 || stream.Length != summaryFileEnd) summaryFileEnd = PrepareSummaryFile(stream);
            stream.Position = summaryFileEnd;
            // Invalidated first: a failing write leaves a torn tail that the next append truncates.
            long end = summaryFileEnd + entry.Length;
            summaryFileEnd = -1;
            stream.Write(entry, 0, entry.Length);
            stream.Flush(options.Flush.FlushToDisk);
            summaryFileEnd = end;
        }
    }

    /// <summary>
    /// Validates an existing summary file and returns the end of its valid entries, truncating a torn or corrupt tail.
    /// A missing, foreign (other log id) or corrupt header makes the file start over.
    /// </summary>
    private long PrepareSummaryFile(FileStream stream)
    {
        long length = stream.Length;
        if (length >= LogSegmentSummaryFile.HeaderSize && length <= int.MaxValue)
        {
            var data = new byte[length];
            stream.Position = 0;
            if (ReadExactly(stream, data, data.Length) && LogSegmentSummaryFile.TryParseHeader(data, data.Length, out var fileLogId) && fileLogId == logId)
            {
                int pos = LogSegmentSummaryFile.HeaderSize;
                int entryLength;
                while ((entryLength = LogSegmentSummaryFile.GetValidEntryLength(data, pos, data.Length - pos)) > 0) pos += entryLength;
                if (pos != length) stream.SetLength(pos);
                return pos;
            }
        }
        var header = LogSegmentSummaryFile.CreateHeader(logId);
        stream.SetLength(0);
        stream.Position = 0;
        stream.Write(header, 0, header.Length);
        return header.Length;
    }

    /// <summary>
    /// Re-appends the summary of a closed segment whose index file was rewritten with the same records (index compression): summaries are bound
    /// to the index file length and the last entry per sequence wins. Without a summary matching <paramref name="oldLength"/> nothing is appended.
    /// </summary>
    private void UpdateSegmentSummaryIndexLength(uint sequence, long oldLength, long newLength)
    {
        // writeLock serializes with the rollover's AppendSegmentSummary (summaryFileEnd and the file itself).
        using (writeLock.Lock())
        {
            try
            {
                byte[] entry = null;
                using (var stream = new FileStream(SummaryFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1))
                {
                    long length = stream.Length;
                    if (length > int.MaxValue) return;
                    var data = new byte[length];
                    if (!ReadExactly(stream, data, data.Length) || !LogSegmentSummaryFile.TryParseHeader(data, data.Length, out var fileLogId) || fileLogId != logId) return;
                    int pos = LogSegmentSummaryFile.HeaderSize;
                    int entryLength;
                    while ((entryLength = LogSegmentSummaryFile.GetValidEntryLength(data, pos, data.Length - pos)) > 0)
                    {
                        if (LogSegmentSummaryFile.ReadEntrySequence(data, pos) == sequence)
                        {
                            entry = LogSegmentSummaryFile.ReadEntryIndexLength(data, pos) == oldLength
                                ? LogSegmentSummaryFile.WithIndexLength(data, pos, entryLength, newLength)
                                : null;
                        }
                        pos += entryLength;
                    }
                }
                if (entry != null) WriteSegmentSummaryEntry(entry);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                summaryFileEnd = -1;
            }
        }
    }

    /// <summary>Sequences restart in an empty log folder, so summaries of removed segments must not survive.</summary>
    private void DeleteSegmentSummaries()
    {
        try
        {
            File.Delete(SummaryFilePath);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // Stale entries are rejected anyway: their start times and index lengths don't match the new segments.
        }
        summaryFileEnd = -1;
    }
}

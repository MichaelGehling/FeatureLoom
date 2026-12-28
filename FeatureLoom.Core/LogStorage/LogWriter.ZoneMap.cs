using System;
using System.IO;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

// Zone map (.zmp) maintenance of the active segment. Zone maps are an optional accelerator: IO errors disable them for the
// rest of the segment instead of failing appends; recovery on the next open repairs and completes them.
public sealed partial class LogWriter
{
    private FileStream zoneMapStream;
    private LogZoneMapBuilder zoneMapBuilder;
    private byte[] zoneMapEntry;
    private int zoneMapBlockSize;
    private long zoneMapEnd;

    private static void ValidateZoneMapBlockSize(int blockSize)
    {
        if (blockSize != 0 && (blockSize < LogZoneMap.MinBlockSize || blockSize > LogZoneMap.MaxBlockSize))
            throw new ArgumentException($"{nameof(LogStorageOptions.ZoneMapBlockSize)} must be 0 or between {LogZoneMap.MinBlockSize} and {LogZoneMap.MaxBlockSize}.", "options");
    }

    /// <summary>Creates the zone map of a new segment. Called before the index file is created, so readers that see the index also see the zone map.</summary>
    private void CreateZoneMap(string baseName, LogIndexFileHeader header)
    {
        int blockSize = options.ZoneMapBlockSize;
        if (blockSize == 0) return;
        var layout = new LogZoneMapLayout(header.Schema);
        var stream = new FileStream(baseName + LogSegmentFiles.ZoneMapExtension, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, StreamBufferSize);
        try
        {
            var headerBytes = LogZoneMap.CreateHeader(header.LogId, header.SegmentSequence, blockSize, layout.EntrySize);
            stream.Write(headerBytes, 0, headerBytes.Length);
            // Visible to readers before the index exists; a reader seeing an incomplete header would ignore the zone map.
            stream.Flush();
            ActivateZoneMap(stream, layout, blockSize, headerBytes.Length);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void ActivateZoneMap(FileStream stream, LogZoneMapLayout layout, int blockSize, long end)
    {
        zoneMapStream = stream;
        zoneMapBuilder = new LogZoneMapBuilder(layout);
        if (zoneMapEntry == null || zoneMapEntry.Length != layout.EntrySize) zoneMapEntry = new byte[layout.EntrySize];
        zoneMapBlockSize = blockSize;
        zoneMapEnd = end;
    }

    /// <summary>Adds the record just appended (described by <see cref="metadata"/> and <see cref="fieldValues"/>) to the current block.</summary>
    private void AddToZoneMap(bool flush)
    {
        zoneMapBuilder.Add(metadata.Flags, metadata.TypeId, fieldValues);
        if (zoneMapBuilder.Count < zoneMapBlockSize) return;
        WriteZoneMapEntry();
        if (flush) FlushZoneMap(options.Flush.FlushToDisk);
    }

    private void WriteZoneMapEntry()
    {
        zoneMapBuilder.WriteEntry(zoneMapEntry, 0);
        zoneMapBuilder.Reset();
        try
        {
            zoneMapStream.Write(zoneMapEntry, 0, zoneMapEntry.Length);
            zoneMapEnd += zoneMapEntry.Length;
        }
        catch
        {
            DisableZoneMap();
        }
    }

    /// <summary>Summarizes the partial last block, so closed segments are completely covered. Called before rollover.</summary>
    private void WriteFinalZoneMapEntry()
    {
        if (zoneMapBuilder != null && zoneMapBuilder.Count > 0) WriteZoneMapEntry();
    }

    private void FlushZoneMap(bool toDisk)
    {
        if (zoneMapStream == null) return;
        try
        {
            zoneMapStream.Flush(toDisk);
        }
        catch
        {
            DisableZoneMap();
        }
    }

    private void DisableZoneMap()
    {
        var stream = zoneMapStream;
        zoneMapStream = null;
        zoneMapBuilder = null;
        if (stream == null) return;
        // Best effort: drop a partially written entry (readers verify entry checksums anyway).
        TryTruncate(stream, zoneMapEnd);
        try
        {
            stream.Dispose();
        }
        catch
        {
            // Disposing flushes again, which may fail for the same reason.
        }
    }

    private void CloseZoneMap()
    {
        var stream = zoneMapStream;
        zoneMapStream = null;
        zoneMapBuilder = null;
        try
        {
            stream?.Dispose();
        }
        catch
        {
            // Optional file; recovery repairs it on the next open.
        }
    }

    /// <summary>
    /// Validates the zone map of the recovered active segment: keeps the valid entries of complete blocks within the recovered index,
    /// truncates everything else and rebuilds missing entries and the current block from the index records.
    /// With zone maps disabled, an existing file is only truncated to its valid entries (stale entries would be wrong after recovery).
    /// </summary>
    /// <param name="indexFile">Index file of the active segment.</param>
    /// <param name="unchangedEntries">Number of index records that existing zone map entries may describe; later ones were restored.</param>
    private void RecoverZoneMap(string indexFile, long unchangedEntries)
    {
        string file = Path.ChangeExtension(indexFile, LogSegmentFiles.ZoneMapExtension);
        bool enabled = options.ZoneMapBlockSize != 0;
        if (!enabled && !File.Exists(file)) return;

        var layout = new LogZoneMapLayout(activeHeader.Schema);
        int entrySize = layout.EntrySize;
        FileStream stream = null;
        try
        {
            stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, StreamBufferSize);
            var buffer = new byte[Math.Max(LogZoneMap.HeaderSize, entrySize)];
            long kept = 0;
            if (LogFileIO.TryReadExactly(stream, buffer, LogZoneMap.HeaderSize) && LogZoneMap.TryParseHeader(buffer, LogZoneMap.HeaderSize, activeHeader, out int blockSize))
            {
                long completeBlocks = Math.Min(entryCount, unchangedEntries) / blockSize;
                long available = (stream.Length - LogZoneMap.HeaderSize) / entrySize;
                long candidates = Math.Min(available, completeBlocks);
                while (kept < candidates)
                {
                    if (!LogFileIO.TryReadExactly(stream, buffer, entrySize)) break;
                    if (!LogZoneMap.IsValidEntry(buffer, 0, entrySize) || LittleEndian.ReadUInt32(buffer, 0) != blockSize) break;
                    kept++;
                }
            }
            else if (enabled)
            {
                // Missing, foreign or corrupt: start over with the configured block size.
                blockSize = options.ZoneMapBlockSize;
                var headerBytes = LogZoneMap.CreateHeader(activeHeader.LogId, activeHeader.SegmentSequence, blockSize, entrySize);
                stream.SetLength(0);
                stream.Position = 0;
                stream.Write(headerBytes, 0, headerBytes.Length);
            }
            else
            {
                // Readers ignore an invalid zone map; nothing to repair.
                stream.Dispose();
                return;
            }

            long end = LogZoneMap.HeaderSize + kept * entrySize;
            if (stream.Length != end) stream.SetLength(end);
            if (!enabled)
            {
                stream.Dispose();
                return;
            }

            stream.Position = end;
            ActivateZoneMap(stream, layout, blockSize, end);
            stream = null;
            RebuildZoneMap(kept * blockSize);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            stream?.Dispose();
            DisableZoneMap();
        }
        finally
        {
            indexStream.Position = indexEnd;
        }
    }

    /// <summary>Feeds the index records from <paramref name="firstRecord"/> on into the zone map, writing an entry per complete block.</summary>
    private void RebuildZoneMap(long firstRecord)
    {
        int recordSize = activeHeader.Schema.RecordSize;
        int chunkRecords = Math.Max(1, 64 * 1024 / recordSize);
        var chunk = new byte[chunkRecords * recordSize];
        long next = firstRecord;
        indexStream.Position = indexHeaderSize + next * recordSize;
        while (next < entryCount && zoneMapBuilder != null)
        {
            int records = (int)Math.Min(chunkRecords, entryCount - next);
            if (!LogFileIO.TryReadExactly(indexStream, chunk, records * recordSize)) throw new InvalidDataException("Index record is truncated.");
            for (int i = 0; i < records && zoneMapBuilder != null; i++)
            {
                zoneMapBuilder.AddRecord(chunk, i * recordSize);
                if (zoneMapBuilder.Count == zoneMapBlockSize) WriteZoneMapEntry();
            }
            next += records;
        }
        FlushZoneMap(false);
    }
}

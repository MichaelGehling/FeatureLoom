using System;
using System.Collections.Generic;
using System.IO;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Segment summary file (<c>segments.sum</c>) of a log: one summary per closed segment (time range, schema and one zone map entry
/// for all its index records), so queries can skip whole segments without opening their files.
/// Optional accelerator: a missing, foreign or corrupt file only disables skipping.
/// </summary>
/// <remarks>
/// Header (little-endian): magic "FLSS" | u16 version | u16 reserved | 16 B log id | 16 B file id (new for every created file,
/// lets readers detect a recreated file) | u32 CRC-32 over the preceding bytes.
/// Entries (appended by the writer at rollover): u32 entry length | u32 segment seq | i64 start time ticks (from the file name) |
/// i64 index file length | i64 first record time ticks | i64 last record time ticks | u16 schema length | schema
/// (see <see cref="LogIndexSchemaCodec"/>) | zone map entry of the whole segment (see <see cref="LogZoneMap"/>) | u32 CRC-32C over the preceding bytes.
/// A summary is only valid while sequence, start time and index file length match the segment's index file: any later append
/// (or recovery truncation) changes the length. The last entry per sequence wins.
/// </remarks>
public static class LogSegmentSummaryFile
{
    /// <summary>File name inside the log folder.</summary>
    public const string FileName = "segments.sum";

    /// <summary>File magic "FLSS".</summary>
    public const uint Magic = 0x53534C46;

    /// <summary>Current format version.</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>Size of the file header in bytes.</summary>
    public const int HeaderSize = 4 + 2 + 2 + 16 + 16 + 4;

    private const int FixedEntrySize = 4 + 4 + 8 + 8 + 8 + 8 + 2;
    private const int MinEntrySize = FixedEntrySize + 4;
    // Bounds corrupt length prefixes; real entries are far smaller (schema names are limited by the schema itself).
    private const int MaxEntrySize = 16 * 1024 * 1024;

    /// <summary>Serializes a file header with a new random file id.</summary>
    public static byte[] CreateHeader(Guid logId)
    {
        var buffer = new byte[HeaderSize];
        int pos = 0;
        LittleEndian.WriteUInt32(buffer, pos, Magic); pos += 4;
        LittleEndian.WriteUInt16(buffer, pos, CurrentVersion); pos += 2;
        pos += 2;
        Array.Copy(logId.ToByteArray(), 0, buffer, pos, 16); pos += 16;
        Array.Copy(Guid.NewGuid().ToByteArray(), 0, buffer, pos, 16); pos += 16;
        LittleEndian.WriteUInt32(buffer, pos, Crc32.Compute(buffer, 0, pos));
        return buffer;
    }

    /// <summary>Checks that <paramref name="buffer"/> starts with a valid header and returns its log id.</summary>
    public static bool TryParseHeader(byte[] buffer, int length, out Guid logId)
    {
        logId = default;
        if (buffer == null || length < HeaderSize) return false;
        if (LittleEndian.ReadUInt32(buffer, 0) != Magic || LittleEndian.ReadUInt16(buffer, 4) != CurrentVersion) return false;
        if (Crc32.Compute(buffer, 0, HeaderSize - 4) != LittleEndian.ReadUInt32(buffer, HeaderSize - 4)) return false;
        var idBytes = new byte[16];
        Array.Copy(buffer, 8, idBytes, 0, 16);
        logId = new Guid(idBytes);
        return true;
    }

    /// <summary>Encodes the summary entry of a closed segment.</summary>
    /// <param name="segmentSequence">Sequence of the segment.</param>
    /// <param name="startTime">Start time from the segment's file names (second precision).</param>
    /// <param name="indexLength">Length of the index file the summary describes.</param>
    /// <param name="firstTime">Timestamp of the first entry.</param>
    /// <param name="lastTime">Timestamp of the last entry.</param>
    /// <param name="schema">Schema of the segment.</param>
    /// <param name="zoneMapEntry">Zone map entry summarizing all index records of the segment (in the layout of <paramref name="schema"/>).</param>
    public static byte[] CreateEntry(uint segmentSequence, DateTime startTime, long indexLength, DateTime firstTime, DateTime lastTime, LogIndexSchema schema, byte[] zoneMapEntry)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        if (zoneMapEntry == null) throw new ArgumentNullException(nameof(zoneMapEntry));
        if (zoneMapEntry.Length != LogZoneMap.GetEntrySize(schema)) throw new ArgumentException("The zone map entry does not match the schema.", nameof(zoneMapEntry));
        int schemaSize = LogIndexSchemaCodec.GetSize(schema);
        if (schemaSize > ushort.MaxValue) throw new ArgumentException("The schema is too large.", nameof(schema));
        var buffer = new byte[FixedEntrySize + schemaSize + zoneMapEntry.Length + 4];
        int pos = 0;
        LittleEndian.WriteUInt32(buffer, pos, (uint)buffer.Length); pos += 4;
        LittleEndian.WriteUInt32(buffer, pos, segmentSequence); pos += 4;
        LittleEndian.WriteUInt64(buffer, pos, (ulong)startTime.ToUniversalTime().Ticks); pos += 8;
        LittleEndian.WriteUInt64(buffer, pos, (ulong)indexLength); pos += 8;
        LittleEndian.WriteUInt64(buffer, pos, (ulong)firstTime.ToUniversalTime().Ticks); pos += 8;
        LittleEndian.WriteUInt64(buffer, pos, (ulong)lastTime.ToUniversalTime().Ticks); pos += 8;
        LittleEndian.WriteUInt16(buffer, pos, (ushort)schemaSize); pos += 2;
        pos = LogIndexSchemaCodec.Write(schema, buffer, pos);
        Buffer.BlockCopy(zoneMapEntry, 0, buffer, pos, zoneMapEntry.Length); pos += zoneMapEntry.Length;
        LittleEndian.WriteUInt32(buffer, pos, Crc32C.Compute(buffer, 0, pos));
        return buffer;
    }

    /// <summary>
    /// Returns the length of the entry at <paramref name="offset"/> if it is complete within <paramref name="available"/> bytes
    /// and its checksum is valid; otherwise 0 (torn or corrupt).
    /// </summary>
    public static int GetValidEntryLength(byte[] buffer, int offset, int available)
    {
        if (available < MinEntrySize) return 0;
        uint length = LittleEndian.ReadUInt32(buffer, offset);
        if (length < MinEntrySize || length > MaxEntrySize || length > available) return 0;
        int crcOffset = offset + (int)length - 4;
        return Crc32C.Compute(buffer, offset, (int)length - 4) == LittleEndian.ReadUInt32(buffer, crcOffset) ? (int)length : 0;
    }

    // Fields of a valid entry (see GetValidEntryLength).
    internal static uint ReadEntrySequence(byte[] buffer, int offset) => LittleEndian.ReadUInt32(buffer, offset + 4);
    internal static long ReadEntryIndexLength(byte[] buffer, int offset) => (long)LittleEndian.ReadUInt64(buffer, offset + 16);

    /// <summary>Copies the valid entry at <paramref name="offset"/> with another index file length (for a rewritten index file of the same records).</summary>
    internal static byte[] WithIndexLength(byte[] buffer, int offset, int length, long indexLength)
    {
        var entry = new byte[length];
        Buffer.BlockCopy(buffer, offset, entry, 0, length);
        LittleEndian.WriteUInt64(entry, 16, (ulong)indexLength);
        LittleEndian.WriteUInt32(entry, length - 4, Crc32C.Compute(entry, 0, length - 4));
        return entry;
    }
}

/// <summary>Parsed summary of one closed segment (see <see cref="LogSegmentSummaryFile"/>).</summary>
internal sealed class LogSegmentSummary
{
    public LogSegmentSummary(uint sequence, long startTimeTicks, long indexLength, DateTime firstTime, DateTime lastTime, LogZoneMapLayout layout, byte[] zoneMapEntry)
    {
        Sequence = sequence;
        StartTimeTicks = startTimeTicks;
        IndexLength = indexLength;
        FirstTime = firstTime;
        LastTime = lastTime;
        Layout = layout;
        ZoneMapEntry = zoneMapEntry;
    }

    public uint Sequence { get; }
    public long StartTimeTicks { get; }
    public long IndexLength { get; }
    public DateTime FirstTime { get; }
    public DateTime LastTime { get; }
    /// <summary>Layout of <see cref="ZoneMapEntry"/>; its schema instance is shared by summaries with equal schemas.</summary>
    public LogZoneMapLayout Layout { get; }
    public byte[] ZoneMapEntry { get; }
}

/// <summary>
/// Incrementally loaded content of a segment summary file. Not thread-safe; the reader uses it under its segment list lock.
/// </summary>
internal sealed class LogSegmentSummaryCache
{
    private readonly string path;
    private readonly Dictionary<uint, LogSegmentSummary> summaries = new Dictionary<uint, LogSegmentSummary>();
    // Distinct schemas seen so far (encoded bytes and layout), so equal schemas share one instance.
    private readonly List<KeyValuePair<byte[], LogZoneMapLayout>> layouts = new List<KeyValuePair<byte[], LogZoneMapLayout>>();
    private byte[] header;
    private long offset;

    public LogSegmentSummaryCache(string path)
    {
        this.path = path;
    }

    public int Count => summaries.Count;

    public LogSegmentSummary Get(uint sequence) => summaries.TryGetValue(sequence, out var summary) ? summary : null;

    /// <summary>Loads entries appended since the last call. A recreated, missing or invalid file resets the cache. Never throws IO errors.</summary>
    public void Refresh()
    {
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
            {
                long length = stream.Length;
                var headerBytes = new byte[LogSegmentSummaryFile.HeaderSize];
                if (length < headerBytes.Length || !ReadExactly(stream, headerBytes, headerBytes.Length) ||
                    !LogSegmentSummaryFile.TryParseHeader(headerBytes, headerBytes.Length, out _))
                {
                    Reset();
                    return;
                }
                // A different header (new file id) means the file was recreated; a shorter file means it was rewritten.
                if (header == null || !AreEqual(header, headerBytes) || length < offset)
                {
                    Reset();
                    header = headerBytes;
                    offset = headerBytes.Length;
                }
                long available = length - offset;
                if (available <= 0 || available > int.MaxValue) return;
                var data = new byte[available];
                stream.Position = offset;
                int read = ReadAtMost(stream, data, data.Length);
                int pos = 0;
                // Stops at the first torn (concurrently written) or corrupt entry; a torn one is completed by a later refresh.
                int entryLength;
                while ((entryLength = LogSegmentSummaryFile.GetValidEntryLength(data, pos, read - pos)) > 0)
                {
                    if (TryParse(data, pos, entryLength, out var summary)) summaries[summary.Sequence] = summary;
                    pos += entryLength;
                }
                offset += pos;
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // Missing or inaccessible: no summaries.
            Reset();
        }
    }

    private void Reset()
    {
        summaries.Clear();
        layouts.Clear();
        header = null;
        offset = 0;
    }

    private bool TryParse(byte[] data, int start, int length, out LogSegmentSummary summary)
    {
        summary = null;
        int end = start + length - 4;
        int pos = start + 4;
        uint sequence = LittleEndian.ReadUInt32(data, pos); pos += 4;
        long startTicks = (long)LittleEndian.ReadUInt64(data, pos); pos += 8;
        long indexLength = (long)LittleEndian.ReadUInt64(data, pos); pos += 8;
        long firstTicks = (long)LittleEndian.ReadUInt64(data, pos); pos += 8;
        long lastTicks = (long)LittleEndian.ReadUInt64(data, pos); pos += 8;
        int schemaSize = LittleEndian.ReadUInt16(data, pos); pos += 2;
        if (pos + schemaSize > end) return false;
        if (!IsValidTicks(startTicks) || !IsValidTicks(firstTicks) || !IsValidTicks(lastTicks) || indexLength <= 0) return false;
        var layout = GetLayout(data, pos, schemaSize);
        if (layout == null) return false;
        pos += schemaSize;
        if (end - pos != layout.EntrySize || !LogZoneMap.IsValidEntry(data, pos, layout.EntrySize) || LittleEndian.ReadUInt32(data, pos) == 0) return false;
        var entry = new byte[layout.EntrySize];
        Buffer.BlockCopy(data, pos, entry, 0, entry.Length);
        summary = new LogSegmentSummary(sequence, startTicks, indexLength,
            new DateTime(firstTicks, DateTimeKind.Utc), new DateTime(lastTicks, DateTimeKind.Utc), layout, entry);
        return true;
    }

    private static bool IsValidTicks(long ticks) => ticks >= 0 && ticks <= DateTime.MaxValue.Ticks;

    private LogZoneMapLayout GetLayout(byte[] data, int pos, int size)
    {
        foreach (var known in layouts)
        {
            if (AreEqual(known.Key, data, pos, size)) return known.Value;
        }
        LogIndexSchema schema;
        try
        {
            int readPos = pos;
            schema = LogIndexSchemaCodec.Read(data, ref readPos, pos + size);
            if (readPos != pos + size) return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        var bytes = new byte[size];
        Buffer.BlockCopy(data, pos, bytes, 0, size);
        var layout = new LogZoneMapLayout(schema);
        layouts.Add(new KeyValuePair<byte[], LogZoneMapLayout>(bytes, layout));
        return layout;
    }

    private static bool AreEqual(byte[] a, byte[] b) => a.Length == b.Length && AreEqual(a, b, 0, b.Length);

    private static bool AreEqual(byte[] known, byte[] data, int pos, int size)
    {
        if (known.Length != size) return false;
        for (int i = 0; i < size; i++)
        {
            if (known[i] != data[pos + i]) return false;
        }
        return true;
    }

    private static bool ReadExactly(Stream stream, byte[] buffer, int count) => ReadAtMost(stream, buffer, count) == count;

    private static int ReadAtMost(Stream stream, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = stream.Read(buffer, offset, count - offset);
            if (read <= 0) break;
            offset += read;
        }
        return offset;
    }
}

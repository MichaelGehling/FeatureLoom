using System;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Zone map (.zmp) file of a segment: one summary per block of consecutive index records (flags OR/AND, type id min/max,
/// min/max of every custom field), so queries can skip blocks and segments that can't match without reading their index records.
/// Optional accelerator: a missing, foreign or corrupt zone map only disables skipping.
/// </summary>
/// <remarks>
/// Header (little-endian): magic "FLZM" | u16 version | u16 reserved | 16 B log id | u32 segment seq | u32 block size |
/// u16 entry size | u32 CRC-32 over the preceding bytes.
/// Entry i summarizes index records [i * block size, i * block size + count): u32 count | flags OR | flags AND |
/// type id min | type id max | per custom field: min, max (all in the sizes of the segment schema) | u32 CRC-32C over the preceding bytes.
/// Only the last entry of a closed segment may have count &lt; block size. Entries are immutable once written; the
/// deleted flag is set in place in the index later, so it is not reliable in summaries.
/// </remarks>
public static class LogZoneMap
{
    /// <summary>File magic "FLZM".</summary>
    public const uint Magic = 0x4D5A4C46;

    /// <summary>Current format version.</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>Size of the file header in bytes.</summary>
    public const int HeaderSize = 4 + 2 + 2 + 16 + 4 + 4 + 2 + 4;

    /// <summary>Default number of index records per block.</summary>
    public const int DefaultBlockSize = 1024;

    /// <summary>Smallest supported block size.</summary>
    public const int MinBlockSize = 16;

    /// <summary>Largest supported block size.</summary>
    public const int MaxBlockSize = 1 << 20;

    /// <summary>Size of one entry for segments of <paramref name="schema"/>.</summary>
    public static int GetEntrySize(LogIndexSchema schema)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        int size = 4 + 2 * schema.FlagSize + 2 * schema.TypeIdSize + 4;
        foreach (var field in schema.Fields) size += 2 * field.Size;
        return size;
    }

    /// <summary>Serializes a file header.</summary>
    public static byte[] CreateHeader(Guid logId, uint segmentSequence, int blockSize, int entrySize)
    {
        if (blockSize < MinBlockSize || blockSize > MaxBlockSize) throw new ArgumentOutOfRangeException(nameof(blockSize));
        if (entrySize <= 0 || entrySize > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(entrySize));
        var buffer = new byte[HeaderSize];
        int pos = 0;
        LittleEndian.WriteUInt32(buffer, pos, Magic); pos += 4;
        LittleEndian.WriteUInt16(buffer, pos, CurrentVersion); pos += 2;
        pos += 2;
        Array.Copy(logId.ToByteArray(), 0, buffer, pos, 16); pos += 16;
        LittleEndian.WriteUInt32(buffer, pos, segmentSequence); pos += 4;
        LittleEndian.WriteUInt32(buffer, pos, (uint)blockSize); pos += 4;
        LittleEndian.WriteUInt16(buffer, pos, (ushort)entrySize); pos += 2;
        LittleEndian.WriteUInt32(buffer, pos, Crc32.Compute(buffer, 0, pos));
        return buffer;
    }

    /// <summary>
    /// Checks that <paramref name="buffer"/> starts with a valid header that belongs to the segment described by
    /// <paramref name="indexHeader"/>, and returns its block size. False for foreign, corrupt or unsupported headers.
    /// </summary>
    public static bool TryParseHeader(byte[] buffer, int length, LogIndexFileHeader indexHeader, out int blockSize)
    {
        blockSize = 0;
        if (buffer == null || indexHeader == null || length < HeaderSize) return false;
        if (LittleEndian.ReadUInt32(buffer, 0) != Magic || LittleEndian.ReadUInt16(buffer, 4) != CurrentVersion) return false;
        if (Crc32.Compute(buffer, 0, HeaderSize - 4) != LittleEndian.ReadUInt32(buffer, HeaderSize - 4)) return false;
        var idBytes = new byte[16];
        Array.Copy(buffer, 8, idBytes, 0, 16);
        if (new Guid(idBytes) != indexHeader.LogId) return false;
        if (LittleEndian.ReadUInt32(buffer, 24) != indexHeader.SegmentSequence) return false;
        uint size = LittleEndian.ReadUInt32(buffer, 28);
        if (size < MinBlockSize || size > MaxBlockSize) return false;
        if (LittleEndian.ReadUInt16(buffer, 32) != GetEntrySize(indexHeader.Schema)) return false;
        blockSize = (int)size;
        return true;
    }

    /// <summary>True if the entry at <paramref name="offset"/> has a valid checksum.</summary>
    public static bool IsValidEntry(byte[] buffer, int offset, int entrySize) =>
        Crc32C.Compute(buffer, offset, entrySize - 4) == LittleEndian.ReadUInt32(buffer, offset + entrySize - 4);
}

/// <summary>Field offsets within a zone map entry for one segment schema.</summary>
internal sealed class LogZoneMapLayout
{
    public LogZoneMapLayout(LogIndexSchema schema)
    {
        Schema = schema;
        FlagSize = schema.FlagSize;
        TypeIdSize = schema.TypeIdSize;
        FlagsOrOffset = 4;
        FlagsAndOffset = FlagsOrOffset + FlagSize;
        TypeMinOffset = FlagsAndOffset + FlagSize;
        TypeMaxOffset = TypeMinOffset + TypeIdSize;
        FieldOffsets = new int[schema.Fields.Count];
        int pos = TypeMaxOffset + TypeIdSize;
        for (int i = 0; i < FieldOffsets.Length; i++)
        {
            FieldOffsets[i] = pos;
            pos += 2 * schema.Fields[i].Size;
        }
        EntrySize = pos + 4;
    }

    public LogIndexSchema Schema { get; }
    public int FlagSize { get; }
    public int TypeIdSize { get; }
    public int FlagsOrOffset { get; }
    public int FlagsAndOffset { get; }
    public int TypeMinOffset { get; }
    public int TypeMaxOffset { get; }
    /// <summary>Offset of each field's min value; the max value follows directly.</summary>
    public int[] FieldOffsets { get; }
    public int EntrySize { get; }
}

/// <summary>Accumulates the summary of the current block while records are appended.</summary>
internal sealed class LogZoneMapBuilder
{
    private readonly LogZoneMapLayout layout;
    private readonly ulong[] min;
    private readonly ulong[] max;
    private ulong flagsOr, flagsAnd;
    private ushort typeMin, typeMax;

    public LogZoneMapBuilder(LogZoneMapLayout layout)
    {
        this.layout = layout;
        min = new ulong[layout.FieldOffsets.Length];
        max = new ulong[layout.FieldOffsets.Length];
        Reset();
    }

    public LogZoneMapLayout Layout => layout;

    /// <summary>Number of records in the current block (a whole segment when merging entries).</summary>
    public long Count { get; private set; }

    public void Reset()
    {
        Count = 0;
        flagsOr = 0;
        flagsAnd = ulong.MaxValue;
        typeMin = ushort.MaxValue;
        typeMax = 0;
        for (int i = 0; i < min.Length; i++)
        {
            min[i] = ulong.MaxValue;
            max[i] = 0;
        }
    }

    public void Add(ulong flags, ushort typeId, ulong[] fieldValues)
    {
        flagsOr |= flags;
        flagsAnd &= flags;
        if (typeId < typeMin) typeMin = typeId;
        if (typeId > typeMax) typeMax = typeId;
        for (int i = 0; i < min.Length; i++)
        {
            ulong value = fieldValues[i];
            if (value < min[i]) min[i] = value;
            if (value > max[i]) max[i] = value;
        }
        Count++;
    }

    /// <summary>Adds an encoded index record (used to rebuild summaries from the index).</summary>
    public void AddRecord(byte[] records, int offset)
    {
        var schema = layout.Schema;
        flagsOr |= LogIndexRecordCodec.ReadFlags(schema, records, offset);
        flagsAnd &= LogIndexRecordCodec.ReadFlags(schema, records, offset);
        ushort typeId = LogIndexRecordCodec.ReadTypeId(schema, records, offset);
        if (typeId < typeMin) typeMin = typeId;
        if (typeId > typeMax) typeMax = typeId;
        for (int i = 0; i < min.Length; i++)
        {
            ulong value = LogIndexRecordCodec.ReadField(schema, records, offset, i);
            if (value < min[i]) min[i] = value;
            if (value > max[i]) max[i] = value;
        }
        Count++;
    }

    /// <summary>Merges an encoded entry (of the same layout) into the current summary, e.g. to summarize a whole segment.</summary>
    public void AddEntry(byte[] entries, int offset)
    {
        flagsOr |= LittleEndian.Read(entries, offset + layout.FlagsOrOffset, layout.FlagSize);
        flagsAnd &= LittleEndian.Read(entries, offset + layout.FlagsAndOffset, layout.FlagSize);
        ushort entryTypeMin = 0, entryTypeMax = 0;
        if (layout.TypeIdSize > 0)
        {
            entryTypeMin = (ushort)LittleEndian.Read(entries, offset + layout.TypeMinOffset, layout.TypeIdSize);
            entryTypeMax = (ushort)LittleEndian.Read(entries, offset + layout.TypeMaxOffset, layout.TypeIdSize);
        }
        if (entryTypeMin < typeMin) typeMin = entryTypeMin;
        if (entryTypeMax > typeMax) typeMax = entryTypeMax;
        var fields = layout.Schema.Fields;
        for (int i = 0; i < min.Length; i++)
        {
            int size = fields[i].Size;
            ulong entryMin = LittleEndian.Read(entries, offset + layout.FieldOffsets[i], size);
            ulong entryMax = LittleEndian.Read(entries, offset + layout.FieldOffsets[i] + size, size);
            if (entryMin < min[i]) min[i] = entryMin;
            if (entryMax > max[i]) max[i] = entryMax;
        }
        Count += LittleEndian.ReadUInt32(entries, offset);
    }

    /// <summary>Encodes the current block summary (including its checksum) at <paramref name="offset"/>.</summary>
    public void WriteEntry(byte[] buffer, int offset)
    {
        if (Count == 0) throw new InvalidOperationException("The block is empty.");
        if (Count > uint.MaxValue) throw new InvalidOperationException("The block has too many records.");
        LittleEndian.WriteUInt32(buffer, offset, (uint)Count);
        int flagBits = layout.FlagSize * 8;
        ulong flagMask = flagBits == 64 ? ulong.MaxValue : (1UL << flagBits) - 1;
        LittleEndian.Write(buffer, offset + layout.FlagsOrOffset, flagsOr & flagMask, layout.FlagSize);
        LittleEndian.Write(buffer, offset + layout.FlagsAndOffset, flagsAnd & flagMask, layout.FlagSize);
        if (layout.TypeIdSize > 0)
        {
            LittleEndian.Write(buffer, offset + layout.TypeMinOffset, typeMin, layout.TypeIdSize);
            LittleEndian.Write(buffer, offset + layout.TypeMaxOffset, typeMax, layout.TypeIdSize);
        }
        var fields = layout.Schema.Fields;
        for (int i = 0; i < min.Length; i++)
        {
            int size = fields[i].Size;
            LittleEndian.Write(buffer, offset + layout.FieldOffsets[i], min[i], size);
            LittleEndian.Write(buffer, offset + layout.FieldOffsets[i] + size, max[i], size);
        }
        int crcOffset = offset + layout.EntrySize - 4;
        LittleEndian.WriteUInt32(buffer, crcOffset, Crc32C.Compute(buffer, offset, layout.EntrySize - 4));
    }
}

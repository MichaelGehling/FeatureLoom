using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Header of an index (.idx) file. Self-describing: carries format version, schema, segment sequence, reference time
/// and segment settings. Protected by a CRC-32.
/// </summary>
/// <remarks>
/// Layout (little-endian): magic "FLIX" | u16 version | u32 header size | u16 settings | 16 B log id | u32 segment seq |
/// i64 base time ticks (UTC) | schema (see <see cref="LogIndexSchemaCodec"/>) | u32 CRC.
/// Settings: bit 0 secure delete, bit 1 compressed records; other bits are rejected.
/// </remarks>
public sealed class LogIndexFileHeader
{
    /// <summary>File magic "FLIX".</summary>
    public const uint Magic = 0x58494C46;

    /// <summary>
    /// Current format version of the index file and its segment. Version 2: segment record checksums use CRC-32C,
    /// compact <see cref="LogHeaderMode.Full"/> header.
    /// </summary>
    public const ushort CurrentVersion = 2;

    private const ushort SecureDeleteSetting = 1 << 0;
    private const ushort CompressedRecordsSetting = 1 << 1;
    private const ushort KnownSettings = SecureDeleteSetting | CompressedRecordsSetting;
    private const int FixedSize = 4 + 2 + 4 + 2 + 16 + 4 + 8;
    // Upper bound of the stored header size; bounds allocations for corrupt files.
    internal const uint MaxSize = 16 * 1024 * 1024;

    /// <summary>Creates a header.</summary>
    public LogIndexFileHeader(LogIndexSchema schema, uint segmentSequence, DateTime baseTime, bool secureDelete, Guid logId = default, ushort version = CurrentVersion)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        LogId = logId;
        SegmentSequence = segmentSequence;
        BaseTime = DateTime.SpecifyKind(baseTime.ToUniversalTime(), DateTimeKind.Utc);
        SecureDelete = secureDelete;
        Version = version;
    }

    /// <summary>Format version.</summary>
    public ushort Version { get; }

    /// <summary>Index schema of the segment.</summary>
    public LogIndexSchema Schema { get; }

    /// <summary>Id of the log the segment belongs to; distinguishes segments of different logs in combined archives.</summary>
    public Guid LogId { get; }

    /// <summary>Sequence number of the segment.</summary>
    public uint SegmentSequence { get; }

    /// <summary>Reference time; index time offsets are relative to it.</summary>
    public DateTime BaseTime { get; }

    /// <summary>Segment records of deleted entries are zeroed (see <see cref="LogReservedFlags.Deleted"/>).</summary>
    public bool SecureDelete { get; set; }

    /// <summary>
    /// The index records are stored compressed after the header (see <see cref="LogCompressedIndex"/>) instead of as fixed-size records.
    /// </summary>
    public bool CompressedRecords { get; internal set; }

    /// <summary>Converts a timestamp to an index time offset.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Timestamp is outside the representable range.</exception>
    public uint ToTimeOffset(DateTime timestamp)
    {
        long delta = timestamp.ToUniversalTime().Ticks - BaseTime.Ticks;
        if (delta < 0) throw new ArgumentOutOfRangeException(nameof(timestamp), timestamp, "Timestamp is before the base time.");
        long offset = delta / Schema.TimeResolution.Ticks;
        if (offset > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(timestamp), timestamp, "Timestamp exceeds the time range of the segment.");
        return (uint)offset;
    }

    /// <summary>Converts an index time offset to a UTC timestamp.</summary>
    public DateTime FromTimeOffset(uint offset) => new DateTime(BaseTime.Ticks + offset * Schema.TimeResolution.Ticks, DateTimeKind.Utc);

    /// <summary>Serializes the header. The returned array length equals the header size.</summary>
    public byte[] ToBytes()
    {
        int size = FixedSize + LogIndexSchemaCodec.GetSize(Schema) + 4;
        var buffer = new byte[size];
        int pos = 0;
        LittleEndian.WriteUInt32(buffer, pos, Magic); pos += 4;
        LittleEndian.WriteUInt16(buffer, pos, Version); pos += 2;
        LittleEndian.WriteUInt32(buffer, pos, (uint)size); pos += 4;
        LittleEndian.WriteUInt16(buffer, pos, (ushort)((SecureDelete ? SecureDeleteSetting : 0) | (CompressedRecords ? CompressedRecordsSetting : 0))); pos += 2;
        Array.Copy(LogId.ToByteArray(), 0, buffer, pos, 16); pos += 16;
        LittleEndian.WriteUInt32(buffer, pos, SegmentSequence); pos += 4;
        LittleEndian.WriteUInt64(buffer, pos, (ulong)BaseTime.Ticks); pos += 8;
        pos = LogIndexSchemaCodec.Write(Schema, buffer, pos);
        LittleEndian.WriteUInt32(buffer, pos, Crc32.Compute(buffer, 0, pos));
        return buffer;
    }

    /// <summary>Reads a header from the start of <paramref name="stream"/>.</summary>
    /// <exception cref="InvalidDataException">The header is truncated, corrupt or of an unsupported version.</exception>
    public static LogIndexFileHeader Read(Stream stream)
    {
        if (stream == null) throw new ArgumentNullException(nameof(stream));
        var prefix = new byte[10];
        if (!LogFileIO.TryReadExactly(stream, prefix, prefix.Length)) throw new InvalidDataException("Index header is truncated.");
        if (LittleEndian.ReadUInt32(prefix, 0) != Magic) throw new InvalidDataException("Not a log index file (magic mismatch).");
        ushort version = LittleEndian.ReadUInt16(prefix, 4);
        if (version != CurrentVersion) throw new InvalidDataException($"Unsupported index file version {version}.");
        uint size = LittleEndian.ReadUInt32(prefix, 6);
        if (size < FixedSize + 4 || size > MaxSize) throw new InvalidDataException($"Invalid index header size {size}.");

        var buffer = new byte[size];
        Array.Copy(prefix, buffer, prefix.Length);
        int rest = buffer.Length - prefix.Length;
        if (LogFileIO.ReadAtMost(stream, buffer, prefix.Length, rest) != rest) throw new InvalidDataException("Index header is truncated.");
        return Parse(buffer);
    }

    /// <summary>
    /// True if the file starts with a damaged header: truncated, overwritten or with a wrong checksum. False for valid headers and for headers of
    /// another format version, which must not be replaced.
    /// </summary>
    internal static bool IsDamaged(Stream stream)
    {
        var prefix = new byte[10];
        stream.Position = 0;
        if (!LogFileIO.TryReadExactly(stream, prefix, prefix.Length)) return true;
        if (LittleEndian.ReadUInt32(prefix, 0) != Magic) return true;
        if (LittleEndian.ReadUInt16(prefix, 4) != CurrentVersion) return false;
        uint size = LittleEndian.ReadUInt32(prefix, 6);
        if (size < FixedSize + 4 || size > MaxSize || size > stream.Length) return true;
        var buffer = new byte[size];
        stream.Position = 0;
        if (!LogFileIO.TryReadExactly(stream, buffer, buffer.Length)) return true;
        return Crc32.Compute(buffer, 0, buffer.Length - 4) != LittleEndian.ReadUInt32(buffer, buffer.Length - 4);
    }

    /// <summary>Parses a serialized header.</summary>
    /// <exception cref="InvalidDataException">The header is truncated, corrupt or of an unsupported version.</exception>
    public static LogIndexFileHeader Parse(byte[] buffer) => Parse(buffer, null);

    /// <summary>Like <see cref="Parse(byte[])"/>, but takes the schema instance from <paramref name="schemas"/> (if not null).</summary>
    internal static LogIndexFileHeader Parse(byte[] buffer, LogSchemaCache schemas)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (buffer.Length < FixedSize + 4) throw new InvalidDataException("Index header is truncated.");
        if (LittleEndian.ReadUInt32(buffer, 0) != Magic) throw new InvalidDataException("Not a log index file (magic mismatch).");
        ushort version = LittleEndian.ReadUInt16(buffer, 4);
        if (version != CurrentVersion) throw new InvalidDataException($"Unsupported index file version {version}.");
        uint size = LittleEndian.ReadUInt32(buffer, 6);
        if (size < FixedSize + 4 || size > buffer.Length) throw new InvalidDataException("Index header is truncated.");
        int crcPos = (int)size - 4;
        if (Crc32.Compute(buffer, 0, crcPos) != LittleEndian.ReadUInt32(buffer, crcPos)) throw new InvalidDataException("Index header checksum mismatch.");

        int pos = 10;
        ushort settings = LittleEndian.ReadUInt16(buffer, pos); pos += 2;
        if ((settings & ~KnownSettings) != 0) throw new InvalidDataException($"Unsupported index settings 0x{settings:X4}.");
        var idBytes = new byte[16];
        Array.Copy(buffer, pos, idBytes, 0, 16); pos += 16;
        uint seq = LittleEndian.ReadUInt32(buffer, pos); pos += 4;
        long baseTicks = (long)LittleEndian.ReadUInt64(buffer, pos); pos += 8;
        if (baseTicks < DateTime.MinValue.Ticks || baseTicks > DateTime.MaxValue.Ticks) throw new InvalidDataException("Index header contains an invalid base time.");
        var schema = (schemas ?? new LogSchemaCache()).Get(buffer, pos, crcPos - pos);
        return new LogIndexFileHeader(schema, seq, new DateTime(baseTicks, DateTimeKind.Utc), (settings & SecureDeleteSetting) != 0, new Guid(idBytes), version)
        {
            CompressedRecords = (settings & CompressedRecordsSetting) != 0,
        };
    }
}

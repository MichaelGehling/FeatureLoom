using System;
using System.IO;
using System.Text;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>Result of decoding a segment record.</summary>
public enum LogRecordReadStatus
{
    /// <summary>Record decoded successfully.</summary>
    Ok,
    /// <summary>Not enough data; typically a torn write at the segment tail.</summary>
    Truncated,
    /// <summary>Checksum or structure mismatch.</summary>
    Corrupt
}

/// <summary>Decoded segment record. Payload and metadata refer to the source buffer (no copy).</summary>
public struct LogRecord
{
    /// <summary>Timestamp from the header (<see cref="LogHeaderMode.Full"/>/<see cref="LogHeaderMode.FullReadable"/> only).</summary>
    public DateTime Timestamp;
    /// <summary>Flags from the header (<see cref="LogHeaderMode.Full"/>/<see cref="LogHeaderMode.FullReadable"/> only).</summary>
    public ulong Flags;
    /// <summary>Payload type id from the header (<see cref="LogHeaderMode.Full"/>/<see cref="LogHeaderMode.FullReadable"/> only).</summary>
    public ushort TypeId;
    /// <summary>
    /// Raw values of the non-source custom fields from the header (<see cref="LogHeaderMode.Full"/>/<see cref="LogHeaderMode.FullReadable"/> only;
    /// caller-supplied array). <see cref="LogHeaderMode.Full"/> stores <see cref="LogFieldDefinition.Size"/> bytes per value, like the index.
    /// </summary>
    public ulong[] FieldValues;
    /// <summary>Source values of Hash/Handle fields (<see cref="LogHeaderMode.Full"/>/<see cref="LogHeaderMode.FullReadable"/> only; caller-supplied array).</summary>
    public string[] FieldSources;
    /// <summary>Payload view into the source buffer.</summary>
    public ByteSegment Payload;
    /// <summary>Total number of bytes the record occupies.</summary>
    public int RecordLength;
}

/// <summary>
/// Binary record framing of segment files. Integers are little-endian, "varint" is <see cref="VarUInt"/> (unsigned LEB128),
/// checksums are CRC-32C (<see cref="Crc32C"/>).
/// <list type="bullet">
/// <item><see cref="LogHeaderMode.None"/>: payload only (length comes from the index).</item>
/// <item><see cref="LogHeaderMode.Minimal"/>: u32 payload length | u32 CRC(payload) | payload.</item>
/// <item><see cref="LogHeaderMode.Full"/>: u32 payload length | u32 CRC(meta + payload) | varint meta length |
/// meta (i64 ticks, flags with <see cref="LogIndexSchema.FlagSize"/> bytes, type id with <see cref="LogIndexSchema.TypeIdSize"/> bytes,
/// per field: value with <see cref="LogFieldDefinition.Size"/> bytes, or varint length + UTF-8 source for Hash/Handle fields) | payload.</item>
/// <item><see cref="LogHeaderMode.FullReadable"/>: u32 payload length | u32 CRC(meta + payload) | u16 meta length |
/// meta (i64 ticks, u64 flags, u16 type id, per field: u64 value, or u16 length + UTF-8 source for Hash/Handle fields) | payload.</item>
/// </list>
/// </summary>
public static class LogBinaryRecordFraming
{
    /// <summary>Number of leading record bytes that always suffices for <see cref="TryGetRecordLength"/>.</summary>
    public const int MaxLengthPrefixSize = 8 + VarUInt.MaxSize32;

    // Payload length + CRC; also the fixed part of the Full header in front of the varint meta length.
    private const int MinimalHeaderSize = 8;
    private const int ReadableFixedHeaderSize = 10;
    private const int ReadableFixedMetaSize = 18;

    /// <summary>Computes the size of the record header (everything before the payload).</summary>
    public static int GetHeaderSize(LogIndexSchema schema, LogEntryMetadata metadata)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        return GetHeaderSize(schema, metadata, null);
    }

    // Variant using a per-writer cache of UTF-8 encoded source strings.
    internal static int GetHeaderSize(LogIndexSchema schema, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        switch (schema.HeaderMode)
        {
            case LogHeaderMode.None: return 0;
            case LogHeaderMode.Minimal: return MinimalHeaderSize;
            case LogHeaderMode.FullReadable: return ReadableFixedHeaderSize + GetReadableMetaSize(schema, metadata, sourceCache);
            default:
                int metaSize = GetCompactMetaSize(schema, metadata, sourceCache);
                return MinimalHeaderSize + VarUInt.GetSize((uint)metaSize) + metaSize;
        }
    }

    /// <summary>
    /// Writes a record into <paramref name="buffer"/> at <paramref name="offset"/> and returns the number of bytes written.
    /// <paramref name="metadata"/> is only used in <see cref="LogHeaderMode.Full"/> and <see cref="LogHeaderMode.FullReadable"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The buffer is too small.</exception>
    public static int Write(LogIndexSchema schema, byte[] buffer, int offset, LogEntryMetadata metadata, ByteSegment payload)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        return Write(schema, buffer, offset, metadata, payload, GetHeaderSize(schema, metadata), null);
    }

    // Variant for callers that already computed the header size (avoids rescanning source strings).
    // sourceCache (optional) must be the same cache that was passed to GetHeaderSize.
    internal static int Write(LogIndexSchema schema, byte[] buffer, int offset, LogEntryMetadata metadata, ByteSegment payload, int headerSize, LogSourceEncodingCache sourceCache)
    {
        if (!payload.IsValid) throw new ArgumentException("Payload is invalid.", nameof(payload));
        var payloadSegment = payload.AsArraySegment;
        int payloadCount = payloadSegment.Count;
        int total = headerSize + payloadCount;
        if (offset < 0 || offset > buffer.Length - total) throw new ArgumentException("Buffer is too small.", nameof(buffer));

        // The CRC is computed over the source payload rather than the copy just written: reading freshly stored bytes is measurably slower.
        Buffer.BlockCopy(payloadSegment.Array, payloadSegment.Offset, buffer, offset + headerSize, payloadCount);
        // A payload inside the target buffer may have been overwritten by the copy (overlap), so the copy is used then.
        if (ReferenceEquals(payloadSegment.Array, buffer)) payloadSegment = new ArraySegment<byte>(buffer, offset + headerSize, payloadCount);
        var headerMode = schema.HeaderMode;
        if (headerMode == LogHeaderMode.None) return total;

        LittleEndian.WriteUInt32(buffer, offset, (uint)payloadCount);
        if (headerMode == LogHeaderMode.Minimal)
        {
            LittleEndian.WriteUInt32(buffer, offset + 4, Crc32C.Compute(payloadSegment.Array, payloadSegment.Offset, payloadCount));
        }
        else
        {
            // Kept out of this method so the common Minimal path stays small.
            WriteFullHeader(schema, buffer, offset, metadata, payloadSegment, headerSize, sourceCache);
        }
        return total;
    }

    // Writes meta length, meta and CRC of a Full / FullReadable record; payload and payload length are already written.
    private static void WriteFullHeader(LogIndexSchema schema, byte[] buffer, int offset, LogEntryMetadata metadata, ArraySegment<byte> payload, int headerSize, LogSourceEncodingCache sourceCache)
    {
        if (metadata == null) throw new ArgumentNullException(nameof(metadata), "Full header modes require metadata.");
        int metaStart;
        int metaSize;
        if (schema.HeaderMode == LogHeaderMode.FullReadable)
        {
            metaSize = headerSize - ReadableFixedHeaderSize;
            if (metaSize > ushort.MaxValue) throw new ArgumentException("Record metadata is too large.", nameof(metadata));
            LittleEndian.WriteUInt16(buffer, offset + 8, (ushort)metaSize);
            metaStart = offset + ReadableFixedHeaderSize;
            WriteReadableMeta(schema, buffer, metaStart, metadata, sourceCache);
        }
        else
        {
            metaSize = GetCompactMetaSizeFromHeaderSize(headerSize);
            metaStart = offset + MinimalHeaderSize + VarUInt.Write(buffer, offset + MinimalHeaderSize, (uint)metaSize);
            WriteCompactMeta(schema, buffer, metaStart, metadata, sourceCache);
        }
        uint crc = Crc32C.Compute(buffer, metaStart, metaSize);
        LittleEndian.WriteUInt32(buffer, offset + 4, Crc32C.Compute(payload.Array, payload.Offset, payload.Count, crc));
    }

    // headerSize = 8 + varint size of metaSize + metaSize; strictly increasing in metaSize, so the solution is unique.
    private static int GetCompactMetaSizeFromHeaderSize(int headerSize)
    {
        int rest = headerSize - MinimalHeaderSize;
        for (int lengthSize = 1; lengthSize <= VarUInt.MaxSize32; lengthSize++)
        {
            int metaSize = rest - lengthSize;
            if (metaSize >= 0 && VarUInt.GetSize((uint)metaSize) == lengthSize) return metaSize;
        }
        throw new ArgumentException("Invalid header size.", nameof(headerSize));
    }

    private static void WriteCompactMeta(LogIndexSchema schema, byte[] buffer, int pos, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        LittleEndian.WriteUInt64(buffer, pos, (ulong)metadata.Timestamp.ToUniversalTime().Ticks); pos += 8;
        LittleEndian.Write(buffer, pos, metadata.Flags, schema.FlagSize); pos += schema.FlagSize;
        if (schema.TypeIdSize > 0)
        {
            LittleEndian.Write(buffer, pos, metadata.TypeId, schema.TypeIdSize);
            pos += schema.TypeIdSize;
        }
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (IsSourceField(field.Kind))
            {
                string source = metadata.GetSource(i) ?? string.Empty;
                if (sourceCache != null)
                {
                    int length = sourceCache.GetLength(i, source);
                    pos += VarUInt.Write(buffer, pos, (uint)length);
                    Buffer.BlockCopy(sourceCache.GetBuffer(i), 0, buffer, pos, length);
                    pos += length;
                }
                else if (source.Length * 3 < 0x80)
                {
                    // At most 3 UTF-8 bytes per UTF-16 char: the length fits into a 1-byte varint, so no separate byte count is needed.
                    int length = Encoding.UTF8.GetBytes(source, 0, source.Length, buffer, pos + 1);
                    buffer[pos] = (byte)length;
                    pos += 1 + length;
                }
                else
                {
                    pos += VarUInt.Write(buffer, pos, (uint)Encoding.UTF8.GetByteCount(source));
                    pos += Encoding.UTF8.GetBytes(source, 0, source.Length, buffer, pos);
                }
            }
            else
            {
                LittleEndian.Write(buffer, pos, metadata.GetValue(i), field.Size);
                pos += field.Size;
            }
        }
    }

    private static void WriteReadableMeta(LogIndexSchema schema, byte[] buffer, int pos, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        LittleEndian.WriteUInt64(buffer, pos, (ulong)metadata.Timestamp.ToUniversalTime().Ticks); pos += 8;
        LittleEndian.WriteUInt64(buffer, pos, metadata.Flags); pos += 8;
        LittleEndian.WriteUInt16(buffer, pos, metadata.TypeId); pos += 2;
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            if (IsSourceField(schema.Fields[i].Kind))
            {
                string source = metadata.GetSource(i) ?? string.Empty;
                int length;
                if (sourceCache != null)
                {
                    length = sourceCache.GetLength(i, source);
                    Buffer.BlockCopy(sourceCache.GetBuffer(i), 0, buffer, pos + 2, length);
                }
                else length = Encoding.UTF8.GetBytes(source, 0, source.Length, buffer, pos + 2);
                LittleEndian.WriteUInt16(buffer, pos, (ushort)length);
                pos += 2 + length;
            }
            else
            {
                LittleEndian.WriteUInt64(buffer, pos, metadata.GetValue(i));
                pos += 8;
            }
        }
    }

    /// <summary>
    /// Decodes a record starting at <paramref name="offset"/>; <paramref name="count"/> is the available data.
    /// For <see cref="LogHeaderMode.None"/>, <paramref name="count"/> must be the payload length from the index.
    /// In <see cref="LogHeaderMode.Full"/>/<see cref="LogHeaderMode.FullReadable"/>, <c>FieldValues</c>/<c>FieldSources</c> of <paramref name="record"/> are filled if set and large enough.
    /// </summary>
    public static LogRecordReadStatus TryRead(LogIndexSchema schema, byte[] buffer, int offset, int count, ref LogRecord record)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        if (schema.HeaderMode == LogHeaderMode.None)
        {
            record.Payload = new ByteSegment(buffer, offset, count);
            record.RecordLength = count;
            return LogRecordReadStatus.Ok;
        }

        var status = ReadPrefix(schema.HeaderMode, buffer, offset, count, out uint payloadLength, out uint crc, out int prefixSize, out int metaSize);
        if (status != LogRecordReadStatus.Ok) return status;
        long total = prefixSize + (long)metaSize + payloadLength;
        if (total > count) return LogRecordReadStatus.Truncated;

        int checkedStart = offset + prefixSize;
        if (Crc32C.Compute(buffer, checkedStart, metaSize + (int)payloadLength) != crc) return LogRecordReadStatus.Corrupt;

        record.Payload = new ByteSegment(buffer, checkedStart + metaSize, (int)payloadLength);
        record.RecordLength = (int)total;
        switch (schema.HeaderMode)
        {
            case LogHeaderMode.Minimal: return LogRecordReadStatus.Ok;
            case LogHeaderMode.FullReadable: return ReadReadableMeta(schema, buffer, checkedStart, metaSize, ref record);
            default: return ReadCompactMeta(schema, buffer, checkedStart, metaSize, ref record);
        }
    }

    /// <summary>
    /// Determines the total length of the record at <paramref name="offset"/> from its leading bytes (at most
    /// <see cref="MaxLengthPrefixSize"/>) without verifying the checksum; <paramref name="count"/> is the available data.
    /// Returns <see cref="LogRecordReadStatus.Truncated"/> if the available bytes do not contain the complete length information.
    /// </summary>
    /// <exception cref="NotSupportedException"><paramref name="mode"/> does not store record lengths (<see cref="LogHeaderMode.None"/>).</exception>
    public static LogRecordReadStatus TryGetRecordLength(LogHeaderMode mode, byte[] buffer, int offset, int count, out long recordLength)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");
        var status = ReadPrefix(mode, buffer, offset, count, out uint payloadLength, out _, out int prefixSize, out int metaSize);
        recordLength = status == LogRecordReadStatus.Ok ? prefixSize + (long)metaSize + payloadLength : 0;
        return status;
    }

    // Number of bytes in front of the meta block (payload length, CRC and meta length); used by secure delete zeroing.
    internal static LogRecordReadStatus TryGetPrefixSize(LogHeaderMode mode, byte[] buffer, int offset, int count, out int prefixSize) =>
        ReadPrefix(mode, buffer, offset, count, out _, out _, out prefixSize, out _);

    /// <summary>Smallest meta block of a record of <paramref name="schema"/> (all sources empty).</summary>
    internal static int GetMinMetaSize(LogIndexSchema schema)
    {
        if (!schema.HasFullHeader) return 0;
        bool readable = schema.HeaderMode == LogHeaderMode.FullReadable;
        int size = readable ? ReadableFixedMetaSize : 8 + schema.FlagSize + schema.TypeIdSize;
        foreach (var field in schema.Fields)
        {
            if (IsSourceField(field.Kind)) size += readable ? 2 : 1;
            else size += readable ? 8 : field.Size;
        }
        return size;
    }

    /// <summary>
    /// Like <see cref="TryGetRecordLength"/>, but also rejects lengths no record of the schema can have. In full header modes this includes
    /// zero bytes, which a power loss can leave at the end of a file; in <see cref="LogHeaderMode.Minimal"/> they are a valid empty record.
    /// </summary>
    internal static bool TryGetPlausibleLength(LogIndexSchema schema, int minMetaSize, byte[] buffer, int offset, int count, out long recordLength, out int prefixSize)
    {
        recordLength = 0;
        if (ReadPrefix(schema.HeaderMode, buffer, offset, count, out uint payloadLength, out _, out prefixSize, out int metaSize) != LogRecordReadStatus.Ok) return false;
        if (metaSize < minMetaSize) return false;
        recordLength = prefixSize + (long)metaSize + payloadLength;
        return true;
    }

    // Reads payload length, CRC and meta length; prefixSize is the number of bytes in front of the meta block.
    private static LogRecordReadStatus ReadPrefix(LogHeaderMode mode, byte[] buffer, int offset, int count, out uint payloadLength, out uint crc, out int prefixSize, out int metaSize)
    {
        payloadLength = 0;
        crc = 0;
        prefixSize = 0;
        metaSize = 0;
        if (mode != LogHeaderMode.Minimal && mode != LogHeaderMode.Full && mode != LogHeaderMode.FullReadable)
            throw new NotSupportedException($"Header mode {mode} does not store record lengths.");
        if (count < MinimalHeaderSize) return LogRecordReadStatus.Truncated;
        payloadLength = LittleEndian.ReadUInt32(buffer, offset);
        crc = LittleEndian.ReadUInt32(buffer, offset + 4);
        switch (mode)
        {
            case LogHeaderMode.Minimal:
                prefixSize = MinimalHeaderSize;
                return LogRecordReadStatus.Ok;
            case LogHeaderMode.FullReadable:
                if (count < ReadableFixedHeaderSize) return LogRecordReadStatus.Truncated;
                metaSize = LittleEndian.ReadUInt16(buffer, offset + MinimalHeaderSize);
                prefixSize = ReadableFixedHeaderSize;
                return LogRecordReadStatus.Ok;
            default:
                int available = Math.Min(count - MinimalHeaderSize, VarUInt.MaxSize32);
                int read = VarUInt.TryRead(buffer, offset + MinimalHeaderSize, available, out ulong value);
                if (read == 0) return available < VarUInt.MaxSize32 ? LogRecordReadStatus.Truncated : LogRecordReadStatus.Corrupt;
                if (read < 0 || value > int.MaxValue) return LogRecordReadStatus.Corrupt;
                metaSize = (int)value;
                prefixSize = MinimalHeaderSize + read;
                return LogRecordReadStatus.Ok;
        }
    }

    private static LogRecordReadStatus ReadCompactMeta(LogIndexSchema schema, byte[] buffer, int pos, int metaSize, ref LogRecord record)
    {
        if (metaSize < 8 + schema.FlagSize + schema.TypeIdSize) return LogRecordReadStatus.Corrupt;
        int end = pos + metaSize;
        long ticks = (long)LittleEndian.ReadUInt64(buffer, pos); pos += 8;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return LogRecordReadStatus.Corrupt;
        record.Timestamp = new DateTime(ticks, DateTimeKind.Utc);
        record.Flags = LittleEndian.Read(buffer, pos, schema.FlagSize); pos += schema.FlagSize;
        record.TypeId = 0;
        if (schema.TypeIdSize > 0)
        {
            record.TypeId = (ushort)LittleEndian.Read(buffer, pos, schema.TypeIdSize);
            pos += schema.TypeIdSize;
        }
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (IsSourceField(field.Kind))
            {
                int read = VarUInt.TryRead(buffer, pos, end - pos, out ulong length);
                if (read <= 0 || length > (ulong)(end - pos - read)) return LogRecordReadStatus.Corrupt;
                pos += read;
                if (record.FieldSources != null && i < record.FieldSources.Length) record.FieldSources[i] = Encoding.UTF8.GetString(buffer, pos, (int)length);
                pos += (int)length;
            }
            else
            {
                if (pos + field.Size > end) return LogRecordReadStatus.Corrupt;
                if (record.FieldValues != null && i < record.FieldValues.Length) record.FieldValues[i] = LittleEndian.Read(buffer, pos, field.Size);
                pos += field.Size;
            }
        }
        return pos == end ? LogRecordReadStatus.Ok : LogRecordReadStatus.Corrupt;
    }

    private static LogRecordReadStatus ReadReadableMeta(LogIndexSchema schema, byte[] buffer, int pos, int metaSize, ref LogRecord record)
    {
        if (metaSize < ReadableFixedMetaSize) return LogRecordReadStatus.Corrupt;
        int end = pos + metaSize;
        long ticks = (long)LittleEndian.ReadUInt64(buffer, pos); pos += 8;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return LogRecordReadStatus.Corrupt;
        record.Timestamp = new DateTime(ticks, DateTimeKind.Utc);
        record.Flags = LittleEndian.ReadUInt64(buffer, pos); pos += 8;
        record.TypeId = LittleEndian.ReadUInt16(buffer, pos); pos += 2;
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            if (IsSourceField(schema.Fields[i].Kind))
            {
                if (pos + 2 > end) return LogRecordReadStatus.Corrupt;
                int length = LittleEndian.ReadUInt16(buffer, pos);
                pos += 2;
                if (pos + length > end) return LogRecordReadStatus.Corrupt;
                if (record.FieldSources != null && i < record.FieldSources.Length) record.FieldSources[i] = Encoding.UTF8.GetString(buffer, pos, length);
                pos += length;
            }
            else
            {
                if (pos + 8 > end) return LogRecordReadStatus.Corrupt;
                if (record.FieldValues != null && i < record.FieldValues.Length) record.FieldValues[i] = LittleEndian.ReadUInt64(buffer, pos);
                pos += 8;
            }
        }
        return pos == end ? LogRecordReadStatus.Ok : LogRecordReadStatus.Corrupt;
    }

    private static int GetCompactMetaSize(LogIndexSchema schema, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        long size = 8 + schema.FlagSize + schema.TypeIdSize;
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (IsSourceField(field.Kind))
            {
                int length = GetSourceLength(metadata, i, sourceCache);
                size += VarUInt.GetSize((uint)length) + length;
            }
            else size += field.Size;
        }
        // Keeps total record sizes within int range together with the payload checks of the caller.
        if (size > int.MaxValue / 2) throw new ArgumentException("Record metadata is too large.", nameof(metadata));
        return (int)size;
    }

    private static int GetReadableMetaSize(LogIndexSchema schema, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        int size = ReadableFixedMetaSize;
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            if (IsSourceField(schema.Fields[i].Kind))
            {
                int length = GetSourceLength(metadata, i, sourceCache);
                if (length > ushort.MaxValue) throw new ArgumentException($"Source value of field '{schema.Fields[i].Name}' is too long.", nameof(metadata));
                size += 2 + length;
            }
            else size += 8;
        }
        return size;
    }

    private static int GetSourceLength(LogEntryMetadata metadata, int field, LogSourceEncodingCache sourceCache)
    {
        string source = metadata?.GetSource(field);
        return source == null ? 0 : sourceCache != null ? sourceCache.GetLength(field, source) : Encoding.UTF8.GetByteCount(source);
    }

    private static bool IsSourceField(LogFieldKind kind) => kind == LogFieldKind.Hash || kind == LogFieldKind.Handle;
}

/// <summary>
/// Caches the UTF-8 encoding of the last source string per field. Sources (e.g. logger names) usually repeat
/// from entry to entry, so a reference check avoids re-encoding. On a miss the string is encoded into a reused
/// per-field buffer, so changing sources do not allocate. Not thread-safe; owned by a single writer.
/// </summary>
internal sealed class LogSourceEncodingCache
{
    private readonly bool quoted;
    private string[] sources = new string[0];
    private byte[][] buffers = new byte[0][];
    private int[] lengths = new int[0];

    /// <param name="quoted">Encode the sources as JSON strings (for <see cref="LogTextRecordFraming"/>) instead of plain UTF-8.</param>
    public LogSourceEncodingCache(bool quoted = false) => this.quoted = quoted;

    /// <summary>Returns the encoded length of <paramref name="source"/>; the bytes are available via <see cref="GetBuffer"/>.</summary>
    public int GetLength(int field, string source)
    {
        if (field >= sources.Length)
        {
            Array.Resize(ref sources, field + 1);
            Array.Resize(ref buffers, field + 1);
            Array.Resize(ref lengths, field + 1);
        }
        // Reference equality suffices: strings are immutable and repeated sources are typically the same instance.
        if (ReferenceEquals(sources[field], source)) return lengths[field];
        var buffer = buffers[field];
        // Room for the quotes; escaped characters may need more.
        int maxBytes = Encoding.UTF8.GetMaxByteCount(source.Length) + 2;
        if (buffer == null || buffer.Length < maxBytes) buffers[field] = buffer = new byte[Math.Max(maxBytes, 32)];
        int length = Encoding.UTF8.GetBytes(source, 0, source.Length, buffer, quoted ? 1 : 0);
        if (quoted) length = LogTextRecordFraming.QuoteInPlace(ref buffers[field], length);
        sources[field] = source;
        lengths[field] = length;
        return length;
    }

    /// <summary>Buffer holding the encoded bytes of the last source passed to <see cref="GetLength"/> for the field.</summary>
    public byte[] GetBuffer(int field) => buffers[field];
}

using System;
using System.Collections.Generic;
using System.Text;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Text record framing of segment files (<see cref="LogRecordFraming.Text"/>): one line per record, readable with editors and line-based tools.
/// <list type="bullet">
/// <item><see cref="LogHeaderMode.None"/>: payload, newline (with JSON payloads: NDJSON).</item>
/// <item><see cref="LogHeaderMode.Minimal"/>: content length, CRC, payload, newline.</item>
/// <item><see cref="LogHeaderMode.Full"/> and <see cref="LogHeaderMode.FullReadable"/> (no difference in this framing):
/// timestamp, content length, CRC, metadata, tab, payload, newline. Example:
/// <c>2024-01-01T00:00:00.0000000Z 60 1a2b3c4d [error] type=7 level=5 path="/a/b" user="Jörg"⇥{"msg":"hi"}</c></item>
/// </list>
/// The content length is the decimal number of bytes between the space after the CRC and the final newline. The CRC-32C (<see cref="Crc32C"/>,
/// 8 hex digits) covers the timestamp and the content. The metadata consists of the set flags, the type id (if the schema has one) and all
/// fields in schema order. Sources of Hash/Handle fields are written as JSON strings.
/// <para>
/// Payloads are written unchanged and may contain anything, because readers use the length. The file is only line-based and readable if the
/// payload codec writes text without newlines (like the default JSON codec).
/// </para>
/// </summary>
public static class LogTextRecordFraming
{
    /// <summary>Number of leading record bytes that always suffices for <see cref="TryGetRecordLength"/>.</summary>
    public const int MaxLengthPrefixSize = TimePrefixSize + MaxLengthDigits + CrcPartSize;

    private const byte NewLine = (byte)'\n';
    private const byte Space = (byte)' ';
    private const byte Tab = (byte)'\t';

    // Timestamp and space.
    private const int TimePrefixSize = Utf8Format.UtcTimestampSize + 1;
    // Digits of int.MaxValue.
    private const int MaxLengthDigits = 10;
    // Space, CRC, space.
    private const int CrcPartSize = 1 + Utf8Format.Hex32Size + 1;

    /// <summary>Total length of the record that <see cref="Write"/> creates.</summary>
    public static long GetRecordLength(LogIndexSchema schema, LogEntryMetadata metadata, int payloadLength)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        if (payloadLength < 0) throw new ArgumentOutOfRangeException(nameof(payloadLength));
        return GetRecordLength(schema, metadata, payloadLength, new LogSourceEncodingCache(true));
    }

    // sourceCache must be created for quoted sources.
    internal static long GetRecordLength(LogIndexSchema schema, LogEntryMetadata metadata, int payloadLength, LogSourceEncodingCache sourceCache)
    {
        if (schema.HeaderMode == LogHeaderMode.None) return payloadLength + 1L;
        long content = payloadLength;
        int prefix = CrcPartSize;
        if (schema.HeaderMode != LogHeaderMode.Minimal)
        {
            if (metadata == null) throw new ArgumentNullException(nameof(metadata), "Full header modes require metadata.");
            content += GetMetaSize(schema, metadata, sourceCache) + 1;
            prefix += TimePrefixSize;
        }
        return prefix + Utf8Format.GetDecimalSize((ulong)content) + content + 1;
    }

    /// <summary>
    /// Writes a record into <paramref name="buffer"/> at <paramref name="offset"/> and returns the number of bytes written.
    /// <paramref name="metadata"/> is only used in <see cref="LogHeaderMode.Full"/> and <see cref="LogHeaderMode.FullReadable"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The buffer is too small.</exception>
    public static int Write(LogIndexSchema schema, byte[] buffer, int offset, LogEntryMetadata metadata, ByteSegment payload)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        if (!payload.IsValid) throw new ArgumentException("Payload is invalid.", nameof(payload));
        var sourceCache = new LogSourceEncodingCache(true);
        return Write(schema, buffer, offset, metadata, payload, GetRecordLength(schema, metadata, payload.Count, sourceCache), sourceCache);
    }

    // recordLength and sourceCache: from the preceding call of GetRecordLength.
    internal static int Write(LogIndexSchema schema, byte[] buffer, int offset, LogEntryMetadata metadata, ByteSegment payload, long recordLength, LogSourceEncodingCache sourceCache)
    {
        if (!payload.IsValid) throw new ArgumentException("Payload is invalid.", nameof(payload));
        if (offset < 0 || offset > buffer.Length - recordLength) throw new ArgumentException("Buffer is too small.", nameof(buffer));
        var source = payload.AsArraySegment;
        int total = (int)recordLength;
        int last = offset + total - 1;
        int payloadStart = last - source.Count;
        Buffer.BlockCopy(source.Array, source.Offset, buffer, payloadStart, source.Count);
        // Everything else is written after the copy, because the payload may be located in the target buffer.
        buffer[last] = NewLine;
        var mode = schema.HeaderMode;
        if (mode == LogHeaderMode.None) return total;

        int pos = offset;
        uint crc = 0;
        int prefix = CrcPartSize;
        if (mode != LogHeaderMode.Minimal)
        {
            Utf8Format.WriteUtcTimestamp(buffer, pos, metadata.Timestamp.ToUniversalTime());
            crc = Crc32C.Compute(buffer, pos, Utf8Format.UtcTimestampSize);
            buffer[pos + Utf8Format.UtcTimestampSize] = Space;
            pos += TimePrefixSize;
            prefix += TimePrefixSize;
        }
        int content = GetContentLength(total - prefix - 1);
        pos += Utf8Format.WriteDecimal(buffer, pos, (ulong)content);
        buffer[pos] = Space;
        int crcPosition = pos + 1;
        pos += CrcPartSize;
        buffer[pos - 1] = Space;
        if (mode != LogHeaderMode.Minimal)
        {
            WriteMeta(schema, buffer, pos, metadata, sourceCache);
            buffer[payloadStart - 1] = Tab;
        }
        Utf8Format.WriteHex32(buffer, crcPosition, Crc32C.Compute(buffer, pos, content, crc));
        return total;
    }

    // Content length from the size of its digits and itself; strictly increasing, so the solution is unique.
    private static int GetContentLength(int digitsAndContent)
    {
        for (int digits = 1; digits <= MaxLengthDigits; digits++)
        {
            int content = digitsAndContent - digits;
            if (content >= 0 && Utf8Format.GetDecimalSize((ulong)content) == digits) return content;
        }
        throw new ArgumentException("Invalid record length.");
    }

    /// <summary>
    /// Decodes a record starting at <paramref name="offset"/>; <paramref name="count"/> is the available data.
    /// For <see cref="LogHeaderMode.None"/>, <paramref name="count"/> must be the record length from the index (including the newline).
    /// In full header modes, <c>FieldValues</c>/<c>FieldSources</c> of <paramref name="record"/> are filled if set and large enough.
    /// </summary>
    public static LogRecordReadStatus TryRead(LogIndexSchema schema, byte[] buffer, int offset, int count, ref LogRecord record)
    {
        if (schema == null) throw new ArgumentNullException(nameof(schema));
        var mode = schema.HeaderMode;
        if (mode == LogHeaderMode.None)
        {
            if (count <= 0) return LogRecordReadStatus.Truncated;
            if (buffer[offset + count - 1] != NewLine) return LogRecordReadStatus.Corrupt;
            record.Payload = new ByteSegment(buffer, offset, count - 1);
            record.RecordLength = count;
            return LogRecordReadStatus.Ok;
        }

        var status = ReadPrefix(mode, buffer, offset, count, out int content, out int prefixSize);
        if (status != LogRecordReadStatus.Ok) return status;
        long total = prefixSize + (long)content + 1;
        if (total > count) return LogRecordReadStatus.Truncated;

        int start = offset + prefixSize;
        int end = start + content;
        if (buffer[end] != NewLine) return LogRecordReadStatus.Corrupt;
        if (!Utf8Format.TryReadHex32(buffer, start - 1 - Utf8Format.Hex32Size, out uint crc)) return LogRecordReadStatus.Corrupt;
        uint seed = mode == LogHeaderMode.Minimal ? 0 : Crc32C.Compute(buffer, offset, Utf8Format.UtcTimestampSize);
        if (Crc32C.Compute(buffer, start, content, seed) != crc) return LogRecordReadStatus.Corrupt;

        int payloadStart = start;
        if (mode != LogHeaderMode.Minimal)
        {
            if (!Utf8Format.TryReadUtcTimestamp(buffer, offset, out var timestamp)) return LogRecordReadStatus.Corrupt;
            record.Timestamp = timestamp;
            payloadStart = ReadMeta(schema, buffer, start, end, ref record);
            if (payloadStart < 0) return LogRecordReadStatus.Corrupt;
        }
        record.Payload = new ByteSegment(buffer, payloadStart, end - payloadStart);
        record.RecordLength = (int)total;
        return LogRecordReadStatus.Ok;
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
        var status = ReadPrefix(mode, buffer, offset, count, out int content, out int prefixSize);
        recordLength = status == LogRecordReadStatus.Ok ? prefixSize + (long)content + 1 : 0;
        return status;
    }

    /// <summary>Smallest content in front of the payload (no flags, all sources empty), including the tab.</summary>
    internal static int GetMinMetaSize(LogIndexSchema schema) => schema.HasFullHeader ? schema.TextLayout.MinMetaSize + 1 : 0;

    internal static bool TryGetPlausibleLength(LogIndexSchema schema, int minMetaSize, byte[] buffer, int offset, int count, out long recordLength, out int prefixSize)
    {
        recordLength = 0;
        if (ReadPrefix(schema.HeaderMode, buffer, offset, count, out int content, out prefixSize) != LogRecordReadStatus.Ok || content < minMetaSize) return false;
        recordLength = prefixSize + (long)content + 1;
        return true;
    }

    /// <summary>
    /// Overwrites the leading bytes of a record with spaces, except the length and its separators. Returns the number of bytes that are done;
    /// 0 if there is no valid length (or none at all). The caller overwrites the rest with spaces and a final newline.
    /// </summary>
    internal static int ClearPrefix(LogHeaderMode mode, byte[] buffer, int offset, int count)
    {
        if (mode == LogHeaderMode.None || ReadPrefix(mode, buffer, offset, count, out _, out int prefixSize) != LogRecordReadStatus.Ok) return 0;
        if (mode != LogHeaderMode.Minimal) FillSpaces(buffer, offset, Utf8Format.UtcTimestampSize);
        FillSpaces(buffer, offset + prefixSize - 1 - Utf8Format.Hex32Size, Utf8Format.Hex32Size);
        return prefixSize;
    }

    /// <summary>True if the record was cleared (see <see cref="ClearPrefix"/>). <paramref name="prefixSize"/>: from <see cref="TryGetPlausibleLength"/>.</summary>
    internal static bool IsCleared(LogHeaderMode mode, byte[] buffer, int offset, int length, int prefixSize) =>
        (mode == LogHeaderMode.Minimal || IsBlank(buffer, offset, Utf8Format.UtcTimestampSize)) &&
        IsBlank(buffer, offset + prefixSize - 1 - Utf8Format.Hex32Size, length - prefixSize + Utf8Format.Hex32Size) &&
        buffer[offset + length - 1] == NewLine;

    internal static void FillSpaces(byte[] buffer, int start, int count)
    {
        for (int i = start; i < start + count; i++) buffer[i] = Space;
    }

    private static bool IsBlank(byte[] buffer, int start, int count)
    {
        for (int i = start; i < start + count; i++)
        {
            if (buffer[i] != Space) return false;
        }
        return true;
    }

    // Reads everything in front of the content. The timestamp and the CRC are only checked roughly: they are blank in cleared records, and an
    // interrupted clearing must not make the length unreadable. Zero bytes (left by a power loss) are never valid.
    private static LogRecordReadStatus ReadPrefix(LogHeaderMode mode, byte[] buffer, int offset, int count, out int content, out int prefixSize)
    {
        content = 0;
        prefixSize = 0;
        int pos = 0;
        switch (mode)
        {
            case LogHeaderMode.Minimal: break;
            case LogHeaderMode.Full:
            case LogHeaderMode.FullReadable:
                if (count < TimePrefixSize) return LogRecordReadStatus.Truncated;
                if ((buffer[offset] != Space && !IsDigit(buffer[offset])) || buffer[offset + TimePrefixSize - 1] != Space) return LogRecordReadStatus.Corrupt;
                pos = TimePrefixSize;
                break;
            default: throw new NotSupportedException($"Header mode {mode} does not store record lengths.");
        }
        if (count <= pos) return LogRecordReadStatus.Truncated;
        int digits = Utf8Format.TryReadDecimal(buffer, offset + pos, Math.Min(count - pos, MaxLengthDigits), out ulong length);
        if (digits <= 0 || length > int.MaxValue || (digits > 1 && buffer[offset + pos] == '0')) return LogRecordReadStatus.Corrupt;
        pos += digits;
        if (count > pos && buffer[offset + pos] != Space) return LogRecordReadStatus.Corrupt;
        if (count - pos < CrcPartSize) return LogRecordReadStatus.Truncated;
        if (buffer[offset + pos + CrcPartSize - 1] != Space) return LogRecordReadStatus.Corrupt;
        content = (int)length;
        prefixSize = pos + CrcPartSize;
        return LogRecordReadStatus.Ok;
    }

    private static bool IsDigit(byte b) => (uint)(b - '0') <= 9;

    private static long GetMetaSize(LogIndexSchema schema, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        var layout = schema.TextLayout;
        long size = 2;
        ulong flags = metadata.Flags;
        for (int bit = 0; flags != 0; bit++, flags >>= 1)
        {
            // Name and separator; the last one has none.
            if ((flags & 1) != 0) size += layout.FlagTokens[bit].Length + (flags == 1 ? 0 : 1);
        }
        if (schema.TypeIdSize > 0) size += LogTextLayout.TypeToken.Length + Utf8Format.GetDecimalSize(metadata.TypeId);
        for (int i = 0; i < layout.FieldTokens.Length; i++)
        {
            size += layout.FieldTokens[i].Length;
            size += layout.IsSource[i] ? sourceCache.GetLength(i, metadata.GetSource(i) ?? string.Empty) : Utf8Format.GetDecimalSize(metadata.GetValue(i));
        }
        return size;
    }

    private static void WriteMeta(LogIndexSchema schema, byte[] buffer, int pos, LogEntryMetadata metadata, LogSourceEncodingCache sourceCache)
    {
        var layout = schema.TextLayout;
        buffer[pos++] = (byte)'[';
        ulong flags = metadata.Flags;
        for (int bit = 0; flags != 0; bit++, flags >>= 1)
        {
            if ((flags & 1) == 0) continue;
            pos = WriteToken(buffer, pos, layout.FlagTokens[bit]);
            if (flags != 1) buffer[pos++] = (byte)'|';
        }
        buffer[pos++] = (byte)']';
        if (schema.TypeIdSize > 0)
        {
            pos = WriteToken(buffer, pos, LogTextLayout.TypeToken);
            pos += Utf8Format.WriteDecimal(buffer, pos, metadata.TypeId);
        }
        for (int i = 0; i < layout.FieldTokens.Length; i++)
        {
            pos = WriteToken(buffer, pos, layout.FieldTokens[i]);
            if (layout.IsSource[i])
            {
                int length = sourceCache.GetLength(i, metadata.GetSource(i) ?? string.Empty);
                Buffer.BlockCopy(sourceCache.GetBuffer(i), 0, buffer, pos, length);
                pos += length;
            }
            else pos += Utf8Format.WriteDecimal(buffer, pos, metadata.GetValue(i));
        }
    }

    private static int WriteToken(byte[] buffer, int pos, byte[] token)
    {
        Buffer.BlockCopy(token, 0, buffer, pos, token.Length);
        return pos + token.Length;
    }

    // Returns the start of the payload, or -1 if the metadata doesn't match the schema.
    private static int ReadMeta(LogIndexSchema schema, byte[] buffer, int pos, int end, ref LogRecord record)
    {
        var layout = schema.TextLayout;
        if (pos >= end || buffer[pos++] != '[') return -1;
        ulong flags = 0;
        if (pos < end && buffer[pos] == ']') pos++;
        else
        {
            int bit = 0;
            while (true)
            {
                // The flags are in bit order, so each name is compared at most once per record.
                while (bit < 64 && !IsFlag(buffer, pos, end, layout.FlagTokens[bit])) bit++;
                if (bit == 64) return -1;
                flags |= 1UL << bit;
                pos += layout.FlagTokens[bit++].Length;
                if (buffer[pos++] == ']') break;
            }
        }
        record.Flags = flags;
        record.TypeId = 0;
        if (schema.TypeIdSize > 0)
        {
            if (!TryReadValue(buffer, ref pos, end, LogTextLayout.TypeToken, out ulong typeId) || typeId > ushort.MaxValue) return -1;
            record.TypeId = (ushort)typeId;
        }
        if (record.FieldValues == null && record.FieldSources == null)
        {
            // Tabs are escaped in the metadata, so the first one ends it.
            int tab = Array.IndexOf(buffer, Tab, pos, end - pos);
            return tab < 0 ? -1 : tab + 1;
        }
        for (int i = 0; i < layout.FieldTokens.Length; i++)
        {
            if (!layout.IsSource[i])
            {
                if (!TryReadValue(buffer, ref pos, end, layout.FieldTokens[i], out ulong value)) return -1;
                if (record.FieldValues != null && i < record.FieldValues.Length) record.FieldValues[i] = value;
                continue;
            }
            if (!StartsWith(buffer, pos, end, layout.FieldTokens[i])) return -1;
            pos += layout.FieldTokens[i].Length;
            if (pos >= end || buffer[pos++] != '"') return -1;
            int start = pos;
            while (pos < end && buffer[pos] != '"') pos += buffer[pos] == '\\' ? 2 : 1;
            if (pos >= end) return -1;
            if (record.FieldSources != null && i < record.FieldSources.Length) record.FieldSources[i] = new ByteSegment(buffer, start, pos - start).DecodeUtf8ToString();
            pos++;
        }
        return pos < end && buffer[pos] == Tab ? pos + 1 : -1;
    }

    private static bool IsFlag(byte[] buffer, int pos, int end, byte[] token)
    {
        int next = pos + token.Length;
        return next < end && (buffer[next] == '|' || buffer[next] == ']') && StartsWith(buffer, pos, end, token);
    }

    private static bool TryReadValue(byte[] buffer, ref int pos, int end, byte[] token, out ulong value)
    {
        value = 0;
        if (!StartsWith(buffer, pos, end, token)) return false;
        pos += token.Length;
        int digits = Utf8Format.TryReadDecimal(buffer, pos, end - pos, out value);
        if (digits <= 0) return false;
        pos += digits;
        return true;
    }

    private static bool StartsWith(byte[] buffer, int pos, int end, byte[] token)
    {
        if (end - pos < token.Length) return false;
        for (int i = 0; i < token.Length; i++)
        {
            if (buffer[pos + i] != token[i]) return false;
        }
        return true;
    }

    /// <summary>
    /// Turns the <paramref name="length"/> UTF-8 bytes at index 1 of <paramref name="buffer"/> into a JSON string starting at index 0 and
    /// returns its size. The buffer is enlarged if necessary.
    /// </summary>
    internal static int QuoteInPlace(ref byte[] buffer, int length)
    {
        int extra = 0;
        for (int i = 1; i <= length; i++) extra += GetEscapedSize(buffer[i]) - 1;
        int total = length + extra + 2;
        if (buffer.Length < total) Array.Resize(ref buffer, total);
        // Expanded from the end, so no byte is overwritten before it was read.
        int target = length + extra;
        for (int i = length; extra > 0; i--)
        {
            byte b = buffer[i];
            int size = GetEscapedSize(b);
            extra -= size - 1;
            target -= size;
            WriteEscaped(buffer, target + 1, b, size);
        }
        buffer[0] = (byte)'"';
        buffer[total - 1] = (byte)'"';
        return total;
    }

    private static int GetEscapedSize(byte b) => b == '"' || b == '\\' || b == '\n' || b == '\r' || b == '\t' ? 2 : b < 0x20 ? 6 : 1;

    private static void WriteEscaped(byte[] buffer, int pos, byte b, int size)
    {
        if (size == 1)
        {
            buffer[pos] = b;
            return;
        }
        buffer[pos] = (byte)'\\';
        if (size == 2)
        {
            buffer[pos + 1] = b == '\n' ? (byte)'n' : b == '\r' ? (byte)'r' : b == '\t' ? (byte)'t' : b;
            return;
        }
        buffer[pos + 1] = (byte)'u';
        buffer[pos + 2] = (byte)'0';
        buffer[pos + 3] = (byte)'0';
        buffer[pos + 4] = ToHexDigit(b >> 4);
        buffer[pos + 5] = ToHexDigit(b & 0xF);
    }

    private static byte ToHexDigit(int value) => (byte)(value < 10 ? '0' + value : 'a' + value - 10);
}

/// <summary>Precomputed names of a schema for <see cref="LogTextRecordFraming"/>, see <see cref="LogIndexSchema.TextLayout"/>.</summary>
internal sealed class LogTextLayout
{
    public static readonly byte[] TypeToken = Encoding.UTF8.GetBytes(" type=");

    /// <summary>Name of each flag bit.</summary>
    public readonly byte[][] FlagTokens = new byte[64][];

    /// <summary>Per field: space, name, equals sign.</summary>
    public readonly byte[][] FieldTokens;

    /// <summary>Per field: true for Hash and Handle fields.</summary>
    public readonly bool[] IsSource;

    /// <summary>Size of the metadata without flags and with empty sources.</summary>
    public readonly int MinMetaSize;

    public LogTextLayout(LogIndexSchema schema)
    {
        IReadOnlyList<string> names = schema.FlagNames;
        for (int bit = 0; bit < FlagTokens.Length; bit++)
        {
            int user = bit - LogReservedFlags.Count;
            // User names can't start with an asterisk, it is escaped.
            string name = 1UL << bit == LogReservedFlags.Deleted ? "*deleted"
                : 1UL << bit == LogReservedFlags.KeyDropped ? "*dropped"
                : user < names.Count ? EscapeName(names[user])
                : "*bit" + bit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            FlagTokens[bit] = Encoding.UTF8.GetBytes(name);
        }

        FieldTokens = new byte[schema.Fields.Count][];
        IsSource = new bool[FieldTokens.Length];
        MinMetaSize = 2 + (schema.TypeIdSize > 0 ? TypeToken.Length + 1 : 0);
        for (int i = 0; i < FieldTokens.Length; i++)
        {
            var field = schema.Fields[i];
            FieldTokens[i] = Encoding.UTF8.GetBytes(" " + EscapeName(field.Name) + "=");
            IsSource[i] = field.Kind == LogFieldKind.Hash || field.Kind == LogFieldKind.Handle;
            MinMetaSize += FieldTokens[i].Length + (IsSource[i] ? 2 : 1);
        }
    }

    private static string EscapeName(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || "\"\\=|[]*".IndexOf(c) >= 0) result.Append("\\u").Append(((int)c).ToString("x4"));
            else result.Append(c);
        }
        return result.ToString();
    }
}

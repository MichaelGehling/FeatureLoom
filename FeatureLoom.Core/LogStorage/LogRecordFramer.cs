using System;
using FeatureLoom.Collections;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Access to segment records independent of the framing of the schema (<see cref="LogBinaryRecordFraming"/> or
/// <see cref="LogTextRecordFraming"/>). All storage code uses this class.
/// </summary>
internal static class LogRecordFramer
{
    private static bool IsText(LogIndexSchema schema) => schema.Framing == LogRecordFraming.Text;

    /// <summary>Source cache for writing records of the schema.</summary>
    public static LogSourceEncodingCache CreateSourceCache(LogIndexSchema schema) => new LogSourceEncodingCache(IsText(schema));

    /// <summary>Number of leading record bytes that always suffices for <see cref="TryGetPlausibleLength"/>.</summary>
    public static int GetMaxLengthPrefixSize(LogIndexSchema schema) =>
        IsText(schema) ? LogTextRecordFraming.MaxLengthPrefixSize : LogBinaryRecordFraming.MaxLengthPrefixSize;

    /// <summary>Smallest metadata of a record, see <see cref="TryGetPlausibleLength"/>.</summary>
    public static int GetMinMetaSize(LogIndexSchema schema) =>
        IsText(schema) ? LogTextRecordFraming.GetMinMetaSize(schema) : LogBinaryRecordFraming.GetMinMetaSize(schema);

    /// <summary>Total length of a record. <paramref name="sourceCache"/>: from <see cref="CreateSourceCache"/>.</summary>
    public static long GetRecordLength(LogIndexSchema schema, LogEntryMetadata metadata, int payloadLength, LogSourceEncodingCache sourceCache) =>
        IsText(schema) ? LogTextRecordFraming.GetRecordLength(schema, metadata, payloadLength, sourceCache)
            : LogBinaryRecordFraming.GetHeaderSize(schema, metadata, sourceCache) + (long)payloadLength;

    /// <summary>Writes a record and returns its length. <paramref name="recordLength"/>: from <see cref="GetRecordLength"/> with the same cache.</summary>
    public static int Write(LogIndexSchema schema, byte[] buffer, int offset, LogEntryMetadata metadata, ByteSegment payload, long recordLength, LogSourceEncodingCache sourceCache) =>
        IsText(schema) ? LogTextRecordFraming.Write(schema, buffer, offset, metadata, payload, recordLength, sourceCache)
            : LogBinaryRecordFraming.Write(schema, buffer, offset, metadata, payload, (int)(recordLength - payload.Count), sourceCache);

    /// <summary>Decodes a record. With <see cref="LogHeaderMode.None"/>, <paramref name="count"/> must be the record length from the index.</summary>
    public static LogRecordReadStatus TryRead(LogIndexSchema schema, byte[] buffer, int offset, int count, ref LogRecord record) =>
        IsText(schema) ? LogTextRecordFraming.TryRead(schema, buffer, offset, count, ref record)
            : LogBinaryRecordFraming.TryRead(schema, buffer, offset, count, ref record);

    /// <summary>
    /// Total length of the record from its leading bytes; false if it is incomplete or impossible for the schema (e.g. zeros left by a power loss,
    /// except in binary records with <see cref="LogHeaderMode.Minimal"/>, where they are a valid empty record).
    /// </summary>
    public static bool TryGetPlausibleLength(LogIndexSchema schema, int minMetaSize, byte[] buffer, int offset, int count, out long recordLength, out int prefixSize) =>
        IsText(schema) ? LogTextRecordFraming.TryGetPlausibleLength(schema, minMetaSize, buffer, offset, count, out recordLength, out prefixSize)
            : LogBinaryRecordFraming.TryGetPlausibleLength(schema, minMetaSize, buffer, offset, count, out recordLength, out prefixSize);

    /// <summary>
    /// Overwrites the leading bytes of a record (up to <see cref="GetMaxLengthPrefixSize"/>) except its length information, so record lengths stay
    /// parseable for recovery. The CRC is overwritten as well: for small payloads it could reveal the content. Returns the number of
    /// bytes that are done (0 if there is no readable length); the rest has to be overwritten like in <see cref="Clear"/>.
    /// </summary>
    public static int ClearPrefix(LogIndexSchema schema, byte[] buffer, int offset, int count)
    {
        var mode = schema.HeaderMode;
        if (IsText(schema)) return LogTextRecordFraming.ClearPrefix(mode, buffer, offset, count);
        if (mode == LogHeaderMode.None || LogBinaryRecordFraming.TryGetPrefixSize(mode, buffer, offset, count, out int prefixSize) != LogRecordReadStatus.Ok) return 0;
        // Bytes 4..7 hold the CRC in all modes with a header.
        Array.Clear(buffer, offset + 4, 4);
        return prefixSize;
    }

    /// <summary>
    /// Clears a complete record in place: everything except its length information is overwritten, with zeros in binary records, with spaces
    /// (and the final newline) in text records.
    /// </summary>
    public static void Clear(LogIndexSchema schema, byte[] buffer, int offset, int length)
    {
        int done = ClearPrefix(schema, buffer, offset, Math.Min(GetMaxLengthPrefixSize(schema), length));
        if (done < length) FillCleared(schema, buffer, offset + done, length - done, true);
    }

    /// <summary>Writes the content of a cleared record behind its prefix; <paramref name="isEnd"/>: the range ends with the record.</summary>
    public static void FillCleared(LogIndexSchema schema, byte[] buffer, int start, int count, bool isEnd)
    {
        if (!IsText(schema))
        {
            Array.Clear(buffer, start, count);
            return;
        }
        LogTextRecordFraming.FillSpaces(buffer, start, count);
        if (isEnd) buffer[start + count - 1] = (byte)'\n';
    }

    /// <summary>True if the (complete, but unreadable) record was cleared. <paramref name="prefixSize"/>: from <see cref="TryGetPlausibleLength"/>.</summary>
    public static bool IsCleared(LogIndexSchema schema, byte[] buffer, int offset, int length, int prefixSize)
    {
        if (IsText(schema)) return LogTextRecordFraming.IsCleared(schema.HeaderMode, buffer, offset, length, prefixSize);
        return IsZero(buffer, offset + 4, 4) && IsZero(buffer, offset + prefixSize, length - prefixSize);
    }

    internal static bool IsZero(byte[] data, int start, int count)
    {
        for (int i = start; i < start + count; i++)
        {
            if (data[i] != 0) return false;
        }
        return true;
    }
}

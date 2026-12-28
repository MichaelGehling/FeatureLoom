using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Recreates the index records of a segment from the segment records, which requires a full record header
/// (<see cref="LogIndexSchema.HasFullHeader"/>). Not thread-safe.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Entry ids stay stable: every record found keeps its place, also if it is unreadable. A record without usable content (zeroed by a
/// secure delete or compaction, or damaged but followed by readable records) becomes an entry flagged as deleted.</item>
/// <item>Existing index records (<see cref="ReadExisting"/>) are used where they point to the record: they keep the deleted flag, which is not
/// part of the segment record, and they are the only source for unreadable records.</item>
/// <item>The result equals what the writer had stored: times never decrease, monotonic fields are clamped.</item>
/// </list>
/// </remarks>
internal sealed class LogIndexRebuilder
{
    private const int WindowSize = 256 * 1024;

    private enum RecordState { None, Ok, Zeroed, Damaged }

    private readonly LogIndexSchema schema;
    private readonly Stream segment;
    private readonly long segmentLength;
    private readonly int minMetaSize;
    private readonly byte[] output;
    private readonly byte[] existing;
    private readonly byte[] next;
    private readonly ulong[] values;
    private readonly string[] sources;
    private readonly ulong[] lastValues;
    private readonly bool[] hasLastValue;
    private byte[] window = new byte[WindowSize];
    private long windowStart;
    private int windowCount;
    private LogRecord record;

    /// <param name="schema">Schema of the segment; must have a full record header.</param>
    /// <param name="segment">Uncompressed content of the segment file (readable, seekable).</param>
    public LogIndexRebuilder(LogIndexSchema schema, Stream segment)
    {
        if (!schema.HasFullHeader) throw new ArgumentException("Only segments with full record headers can be indexed again.", nameof(schema));
        this.schema = schema;
        this.segment = segment;
        segmentLength = segment.Length;
        minMetaSize = LogBinaryRecordFraming.GetMinMetaSize(schema);
        output = new byte[schema.RecordSize];
        existing = new byte[schema.RecordSize];
        next = new byte[schema.RecordSize];
        int fields = schema.Fields.Count;
        values = new ulong[fields];
        sources = new string[fields];
        lastValues = new ulong[fields];
        hasLastValue = new bool[fields];
        record = new LogRecord { FieldValues = values, FieldSources = sources };
    }

    /// <summary>Handle for a source value of a <see cref="LogFieldKind.Handle"/> field; null if unknown (stored as overflow handle).</summary>
    public Func<int, string, ulong?> ResolveHandle { get; set; }

    /// <summary>Reads the existing index record with the given index into the buffer; false if there is none or it can't be read. Null: no existing index.</summary>
    public Func<long, byte[], bool> ReadExisting { get; set; }

    /// <summary>The time offsets of existing records are relative to <see cref="BaseTime"/>.</summary>
    public bool TrustExistingTimes { get; set; }

    /// <summary>Base time of the segment, see <see cref="TryFindFirstTime"/>.</summary>
    public DateTime BaseTime { get; set; }

    /// <summary>Smallest time offset of the next record (that of the record before the start position).</summary>
    public uint LastOffset { get; set; }

    /// <summary>Number of index records, including those before the start position.</summary>
    public long Count { get; private set; }

    /// <summary>End of the last segment record that has an index record. Beyond the segment end if existing index records point there.</summary>
    public long End { get; private set; }

    /// <summary>Number of readable segment records.</summary>
    public long ReadableRecords { get; private set; }

    /// <summary>Number of zeroed records (by a secure delete or compaction).</summary>
    public long ZeroedRecords { get; private set; }

    /// <summary>Number of records that became entries flagged as deleted, because they are damaged and have no existing index record.</summary>
    public long LostRecords { get; private set; }

    /// <summary>The records differ from the existing ones, or their number does (as far as existing records follow the last one).</summary>
    public bool Changed { get; private set; }

    /// <summary>
    /// Existing index records behind the last one point to later segment records, which can't be reached because several records in
    /// between are lost in both files.
    /// </summary>
    public bool IsIncomplete { get; private set; }

    /// <summary>An entry is flagged as deleted, but its record isn't zeroed.</summary>
    public bool HasUnzeroedDeletes { get; private set; }

    /// <summary>Sets the last value of a monotonic field (that of the record before the start position), which the next values must not violate.</summary>
    public void SetLastValue(int field, ulong value)
    {
        lastValues[field] = value;
        hasLastValue[field] = true;
    }

    /// <summary>
    /// Finds the time of the first readable record from <paramref name="position"/> on, where the record of entry 0 starts. If that is entry 0,
    /// the base time of the segment is this time, unless the previous segment ends later. False if no record is readable.
    /// </summary>
    public bool TryFindFirstTime(long position, CancellationToken token, out DateTime time, out long index)
    {
        time = default;
        for (index = 0; ; index++)
        {
            token.ThrowIfCancellationRequested();
            var state = ReadRecord(position, out long length);
            if (state == RecordState.Ok)
            {
                time = record.Timestamp;
                return true;
            }
            position = GetNextPosition(index, position, length, state, TryReadExistingAt(index, position));
            if (position < 0) return false;
        }
    }

    /// <summary>Creates the index records from <paramref name="position"/> on, where the record of entry <paramref name="index"/> starts.</summary>
    /// <param name="position">Start of the first segment record.</param>
    /// <param name="index">Index of the entry of that record.</param>
    /// <param name="write">Receives each index record (the buffer is reused); null to only collect the results.</param>
    /// <param name="maxRecords">Stops after this many records.</param>
    /// <param name="token">Cancels the scan.</param>
    public void Run(long position, long index, Action<byte[]> write, long maxRecords, CancellationToken token)
    {
        End = position;
        long end = maxRecords < uint.MaxValue - index ? index + maxRecords : uint.MaxValue;
        // Positions of damaged records without existing index record: they only count if a readable record follows. Otherwise it is a torn tail.
        var pending = new List<long>();
        while (index + pending.Count < end)
        {
            token.ThrowIfCancellationRequested();
            long current = index + pending.Count;
            bool hasExisting = TryReadExistingAt(current, position);
            var state = ReadRecord(position, out long length);
            // A lost index record of the first entry has the right position (0), but its other values are lost.
            if (hasExisting && state != RecordState.Ok && IsZero(existing, 0, existing.Length)) hasExisting = false;
            long following = GetNextPosition(current, position, length, state, hasExisting);
            if (state == RecordState.Damaged && !hasExisting)
            {
                pending.Add(position);
                position = following;
                continue;
            }
            if (state == RecordState.None && !hasExisting) break;

            foreach (long damaged in pending)
            {
                WritePlaceholder(damaged);
                Emit(write, TryReadExisting(index));
                index++;
                HasUnzeroedDeletes = true;
                LostRecords++;
            }
            if (pending.Count > 0)
            {
                pending.Clear();
                // Replaced by the existing records of the pending ones.
                if (hasExisting) TryReadExisting(current);
            }

            if (state == RecordState.Ok) WriteRecord(position, hasExisting);
            else if (hasExisting) WriteExisting(position, state == RecordState.Zeroed);
            else WritePlaceholder(position);
            if (state == RecordState.Ok) ReadableRecords++;
            else if (state == RecordState.Zeroed) ZeroedRecords++;
            if (state != RecordState.Zeroed && (LogIndexRecordCodec.ReadFlags(schema, output, 0) & LogReservedFlags.Deleted) != 0) HasUnzeroedDeletes = true;
            Emit(write, hasExisting || TryReadExisting(current));
            index++;

            End = following >= 0 ? following : position;
            if (following < 0) break;
            position = following;
        }
        Count = index;
        if (index == end) return;
        for (; TryReadExisting(index); index++)
        {
            Changed = true;
            if (LogIndexRecordCodec.ReadPosition(schema, existing, 0) > (ulong)End) IsIncomplete = true;
        }
    }

    // existing is only valid if hasExisting.
    private void Emit(Action<byte[]> write, bool hasExisting)
    {
        if (!hasExisting || !LogFileIO.BytesEqual(output, existing)) Changed = true;
        LastOffset = LogIndexRecordCodec.ReadTimeOffset(output, 0);
        for (int i = 0; i < values.Length; i++)
        {
            if (IsMonotonic(i)) SetLastValue(i, LogIndexRecordCodec.ReadField(schema, output, 0, i));
        }
        write?.Invoke(output);
    }

    private bool TryReadExisting(long index) => ReadExisting != null && ReadExisting(index, existing);

    // The position identifies the matching record: a lost (zeroed) index record has position 0, which only the first record may have.
    private bool TryReadExistingAt(long index, long position) =>
        TryReadExisting(index) && LogIndexRecordCodec.ReadPosition(schema, existing, 0) == (ulong)position;

    // -1: unknown.
    private long GetNextPosition(long index, long position, long length, RecordState state, bool hasExisting)
    {
        // The length of a damaged record may be wrong; the existing index knows better where the next one starts.
        if (hasExisting && state != RecordState.Ok && state != RecordState.Zeroed && ReadExisting(index + 1, next))
        {
            long nextPosition = (long)LogIndexRecordCodec.ReadPosition(schema, next, 0);
            if (nextPosition > position) return nextPosition;
        }
        return length > 0 ? position + length : -1;
    }

    private void WriteRecord(long position, bool hasExisting)
    {
        ulong flags = record.Flags;
        if (hasExisting) flags |= LogIndexRecordCodec.ReadFlags(schema, existing, 0) & LogReservedFlags.Deleted;
        for (int i = 0; i < values.Length; i++)
        {
            var field = schema.Fields[i];
            ulong? old = hasExisting ? LogIndexRecordCodec.ReadField(schema, existing, 0, i) : (ulong?)null;
            switch (field.Kind)
            {
                case LogFieldKind.Hash:
                    // The record header doesn't distinguish null (0) from an empty value (hash of the empty string).
                    values[i] = sources[i].Length != 0 ? LogFieldHash.Compute(sources[i], field.MaxValue)
                        : old == LogFieldHash.Compute(string.Empty, field.MaxValue) ? old.Value : 0;
                    break;
                case LogFieldKind.Handle:
                    // An overflow handle stays: readers verify it with the record header, and the value may have got a handle later.
                    values[i] = sources[i].Length == 0 ? 0
                        : old == field.MaxValue ? field.MaxValue
                        : ResolveHandle?.Invoke(i, sources[i]) ?? (old > 0 ? old.Value : field.MaxValue);
                    break;
                case LogFieldKind.Ascending:
                    if (hasLastValue[i] && values[i] < lastValues[i]) values[i] = lastValues[i];
                    // Clamped to a value of an earlier segment that doesn't exist anymore.
                    if (!hasLastValue[i] && old > values[i]) values[i] = old.Value;
                    break;
                case LogFieldKind.Descending:
                    if (hasLastValue[i] && values[i] > lastValues[i]) values[i] = lastValues[i];
                    // A zeroed index record would be smaller, too, but clamped values don't differ from the first entry on.
                    if (!hasLastValue[i] && old < values[i] && old != 0) values[i] = old.Value;
                    break;
            }
        }
        long offset = (record.Timestamp.Ticks - BaseTime.Ticks) / schema.TimeResolution.Ticks;
        LogIndexRecordCodec.Write(schema, output, 0, ClampOffset(offset), (ulong)position, flags, record.TypeId, values);
    }

    private uint ClampOffset(long offset) => offset <= LastOffset ? LastOffset : offset > uint.MaxValue ? uint.MaxValue : (uint)offset;

    // The segment record is unreadable: only the order of the existing index record is ensured, and that zeroed records are deleted.
    private void WriteExisting(long position, bool zeroed)
    {
        ulong flags = LogIndexRecordCodec.ReadFlags(schema, existing, 0);
        if (zeroed) flags |= LogReservedFlags.Deleted;
        uint offset = TrustExistingTimes ? ClampOffset(LogIndexRecordCodec.ReadTimeOffset(existing, 0)) : LastOffset;
        for (int i = 0; i < values.Length; i++)
        {
            ulong value = LogIndexRecordCodec.ReadField(schema, existing, 0, i);
            if (hasLastValue[i] && (schema.Fields[i].Kind == LogFieldKind.Descending ? value > lastValues[i] : value < lastValues[i])) value = lastValues[i];
            values[i] = value;
        }
        LogIndexRecordCodec.Write(schema, output, 0, offset, (ulong)position, flags, LogIndexRecordCodec.ReadTypeId(schema, existing, 0), values);
    }

    private void WritePlaceholder(long position)
    {
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = hasLastValue[i] ? lastValues[i] : schema.Fields[i].Kind == LogFieldKind.Descending ? schema.Fields[i].MaxValue : 0;
        }
        LogIndexRecordCodec.Write(schema, output, 0, LastOffset, (ulong)position, LogReservedFlags.Deleted, 0, values);
    }

    private bool IsMonotonic(int field) => schema.Fields[field].Kind == LogFieldKind.Ascending || schema.Fields[field].Kind == LogFieldKind.Descending;

    /// <summary>Reads the segment record at <paramref name="position"/> into <see cref="record"/>. The length is 0 if it isn't known.</summary>
    private RecordState ReadRecord(long position, out long length)
    {
        length = 0;
        int prefix = (int)Math.Min(LogBinaryRecordFraming.MaxLengthPrefixSize, segmentLength - position);
        if (prefix <= 0 || !TryLoad(position, prefix)) return RecordState.None;
        int offset = (int)(position - windowStart);
        if (!LogBinaryRecordFraming.TryGetPlausibleLength(schema, minMetaSize, window, offset, prefix, out length, out int prefixSize) || length > segmentLength - position || length > int.MaxValue)
        {
            length = 0;
            return RecordState.None;
        }
        if (!TryLoad(position, (int)length)) return RecordState.Damaged;
        offset = (int)(position - windowStart);
        if (LogBinaryRecordFraming.TryRead(schema, window, offset, (int)length, ref record) == LogRecordReadStatus.Ok) return FitsSchema() ? RecordState.Ok : RecordState.Damaged;

        // Zeroing keeps only the length information (payload length and meta length).
        if (IsZero(window, offset + 4, 4) && IsZero(window, offset + prefixSize, (int)length - prefixSize)) return RecordState.Zeroed;
        return RecordState.Damaged;
    }

    private static bool IsZero(byte[] data, int start, int count)
    {
        for (int i = start; i < start + count; i++)
        {
            if (data[i] != 0) return false;
        }
        return true;
    }

    // FullReadable headers store all values with fixed sizes, so values of a foreign schema may exceed the field.
    private bool FitsSchema()
    {
        if (schema.FlagSize < 8 && record.Flags >> (schema.FlagSize * 8) != 0) return false;
        if (record.TypeId > schema.MaxTypeId) return false;
        for (int i = 0; i < values.Length; i++)
        {
            var kind = schema.Fields[i].Kind;
            if (kind != LogFieldKind.Hash && kind != LogFieldKind.Handle && values[i] > schema.Fields[i].MaxValue) return false;
        }
        return true;
    }

    /// <summary>Makes the bytes [position, position + count) available in <see cref="window"/>; false if they can't be read.</summary>
    private bool TryLoad(long position, int count)
    {
        if (position >= windowStart && position + count <= windowStart + windowCount) return true;
        if (window.Length < count) window = new byte[Math.Max(count, (int)Math.Min(int.MaxValue / 2, window.Length * 2L))];
        // Reading ahead may hit a damaged block of a compressed segment behind the requested bytes.
        return TryFill(position, (int)Math.Min(window.Length, segmentLength - position), count) || TryFill(position, count, count);
    }

    private bool TryFill(long position, int count, int required)
    {
        windowStart = position;
        windowCount = 0;
        try
        {
            segment.Position = position;
            windowCount = LogFileIO.ReadAtMost(segment, window, count);
            return windowCount >= required;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}

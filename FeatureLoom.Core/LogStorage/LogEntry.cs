using System;
using System.Collections.Generic;

namespace FeatureLoom.LogStorage;

/// <summary>Index metadata of a log entry, available without reading the payload.</summary>
public readonly struct LogEntryInfo
{
    /// <summary>Stable id of the entry.</summary>
    public LogEntryId Id { get; }

    /// <summary>Timestamp (UTC), truncated to the schema's time resolution.</summary>
    public DateTime Timestamp { get; }

    /// <summary>Flag bits, including <see cref="LogReservedFlags"/>.</summary>
    public ulong Flags { get; }

    /// <summary>Id of the payload type (see <see cref="LogPayloadTypeRegistry"/>).</summary>
    public ushort TypeId { get; }

    /// <summary>Creates entry metadata. Entries read from a log get it from the reader.</summary>
    /// <param name="id">Stable id of the entry.</param>
    /// <param name="timestamp">Timestamp (UTC).</param>
    /// <param name="flags">Flag bits, including <see cref="LogReservedFlags"/>.</param>
    /// <param name="typeId">Id of the payload type.</param>
    public LogEntryInfo(LogEntryId id, DateTime timestamp, ulong flags, ushort typeId = 0)
    {
        Id = id;
        Timestamp = timestamp;
        Flags = flags;
        TypeId = typeId;
    }

    /// <summary>True if the entry is flagged as deleted.</summary>
    public bool IsDeleted => (Flags & LogReservedFlags.Deleted) != 0;

    /// <summary>True if the entry drops its key from the key state (see <see cref="LogWriter.DropKey{T}(T)"/>).</summary>
    public bool IsKeyDropped => (Flags & LogReservedFlags.KeyDropped) != 0;
}

/// <summary>A log entry with its decoded payload.</summary>
public readonly struct LogEntry<T>
{
    /// <summary>Index metadata.</summary>
    public LogEntryInfo Info { get; }

    /// <summary>Decoded payload.</summary>
    public T Payload { get; }

    /// <summary>Creates an entry from its metadata and decoded payload.</summary>
    public LogEntry(LogEntryInfo info, T payload)
    {
        Info = info;
        Payload = payload;
    }
}

/// <summary>One batch of query results (see <see cref="ILogReader.ReadBatchAsync"/>).</summary>
public readonly struct LogBatch<T>
{
    /// <summary>Entries of the batch in query order; may be empty.</summary>
    public IReadOnlyList<LogEntry<T>> Entries { get; }

    /// <summary>
    /// Position to continue at: pass it to the next call. It can be stored and used after a restart. For forward queries it is the id
    /// of the next entry to read (inclusive), for reverse queries an exclusive upper bound.
    /// </summary>
    public LogEntryId Continuation { get; }

    /// <summary>
    /// False if the query range was read completely, as far as the log was filled when the batch was read. True if there may be more
    /// entries; the next batch can still be empty.
    /// </summary>
    public bool HasMore { get; }

    /// <summary>Creates a batch (see <see cref="Entries"/>, <see cref="Continuation"/>, <see cref="HasMore"/>).</summary>
    public LogBatch(IReadOnlyList<LogEntry<T>> entries, LogEntryId continuation, bool hasMore)
    {
        Entries = entries;
        Continuation = continuation;
        HasMore = hasMore;
    }
}

/// <summary>One batch of merged query results of several logs (see <see cref="MultiLogReader.ReadBatchAsync"/>).</summary>
public readonly struct MultiLogBatch<T>
{
    /// <summary>Entries of the batch, merged by timestamp; may be empty.</summary>
    public IReadOnlyList<LogEntry<T>> Entries { get; }

    /// <summary>One position per log, in the order of the readers (see <see cref="LogBatch{T}.Continuation"/>). Pass it to the next call.</summary>
    public IReadOnlyList<LogEntryId> Continuation { get; }

    /// <summary>False if the query range was read completely in all logs (see <see cref="LogBatch{T}.HasMore"/>).</summary>
    public bool HasMore { get; }

    /// <summary>Creates a merged batch (see <see cref="Entries"/>, <see cref="Continuation"/>, <see cref="HasMore"/>).</summary>
    public MultiLogBatch(IReadOnlyList<LogEntry<T>> entries, IReadOnlyList<LogEntryId> continuation, bool hasMore)
    {
        Entries = entries;
        Continuation = continuation;
        HasMore = hasMore;
    }
}

/// <summary>Number of entries with one field value (see <see cref="LogReader.CountByFieldAsync"/>).</summary>
public readonly struct LogFieldCount
{
    /// <summary>Raw value (Raw/Ascending/Descending fields); 0 for Hash/Handle fields.</summary>
    public ulong Value { get; }

    /// <summary>Source value (Hash/Handle fields; empty for null and empty sources); null for other fields.</summary>
    public string Source { get; }

    /// <summary>Number of entries.</summary>
    public long Count { get; }

    /// <summary>Creates a count (see <see cref="Value"/>, <see cref="Source"/>, <see cref="Count"/>).</summary>
    public LogFieldCount(ulong value, string source, long count)
    {
        Value = value;
        Source = source;
        Count = count;
    }

    /// <summary>Returns <c>value: count</c>, using <see cref="Source"/> as value if it is not null.</summary>
    public override string ToString() => $"{Source ?? Value.ToString()}: {Count}";
}

/// <summary>Number of entries in one time bucket (see <see cref="LogReader.CountByTimeAsync"/>).</summary>
public readonly struct LogTimeCount
{
    /// <summary>Inclusive start of the bucket (UTC).</summary>
    public DateTime Start { get; }

    /// <summary>Number of entries.</summary>
    public long Count { get; }

    /// <summary>Creates a count for the bucket starting at <paramref name="start"/>.</summary>
    public LogTimeCount(DateTime start, long count)
    {
        Start = start;
        Count = count;
    }

    /// <summary>Returns <c>start: count</c> with the start in round-trip format (<c>O</c>).</summary>
    public override string ToString() => $"{Start:O}: {Count}";
}

/// <summary>
/// Index metadata of one entry, derived from the payload by its <see cref="LogPayloadType{T}"/>.
/// Writer-owned scratch object: filled per append and copied into the write buffer, never exposed to callers for writing.
/// </summary>
public sealed class LogEntryMetadata
{
    private readonly ulong[] fieldValues;
    private readonly string[] fieldSources;

    /// <summary>Creates metadata storage matching <paramref name="schema"/>.</summary>
    public LogEntryMetadata(LogIndexSchema schema)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        fieldValues = schema.Fields.Count == 0 ? Array.Empty<ulong>() : new ulong[schema.Fields.Count];
        fieldSources = schema.Fields.Count == 0 ? Array.Empty<string>() : new string[schema.Fields.Count];
    }

    /// <summary>Schema this metadata belongs to.</summary>
    public LogIndexSchema Schema { get; }

    /// <summary>Timestamp (UTC).</summary>
    public DateTime Timestamp { get; set; }

    /// <summary>Flag bits (user flags only; reserved bits are managed by the storage).</summary>
    public ulong Flags { get; set; }

    /// <summary>Payload type id.</summary>
    public ushort TypeId { get; set; }

    /// <summary>Sets the raw value of a Raw/Ascending/Descending field.</summary>
    public void SetValue(int fieldIndex, ulong value) => fieldValues[fieldIndex] = value;

    /// <summary>Sets the source value of a Hash/Handle field.</summary>
    public void SetSource(int fieldIndex, string source) => fieldSources[fieldIndex] = source;

    /// <summary>Raw value of a field.</summary>
    public ulong GetValue(int fieldIndex) => fieldValues[fieldIndex];

    /// <summary>Source value of a field (null if not set).</summary>
    public string GetSource(int fieldIndex) => fieldSources[fieldIndex];

    /// <summary>Resets all values for reuse.</summary>
    public void Clear()
    {
        Timestamp = default;
        Flags = 0;
        TypeId = 0;
        Array.Clear(fieldValues, 0, fieldValues.Length);
        Array.Clear(fieldSources, 0, fieldSources.Length);
    }
}

/// <summary>Filter on a single custom field, addressed by field index.</summary>
public readonly struct LogFieldFilter
{
    /// <summary>Index of the field in the schema.</summary>
    public int FieldIndex { get; }

    /// <summary>Raw value to match (Raw/Ascending/Descending fields); the lower bound of range filters.</summary>
    public ulong Value { get; }

    /// <summary>Inclusive upper bound of the stored value; equals <see cref="Value"/> for equality filters.</summary>
    public ulong MaxValue { get; }

    /// <summary>Source value to match (Hash/Handle fields). Null for raw and predicate matches.</summary>
    public string Source { get; }

    /// <summary>Predicate on the source value (Hash/Handle fields, see <see cref="SourceMatches"/>). Null for other matches.</summary>
    public Func<string, bool> SourcePredicate { get; }

    private LogFieldFilter(int fieldIndex, ulong value, ulong maxValue, string source, Func<string, bool> sourcePredicate = null)
    {
        FieldIndex = fieldIndex;
        Value = value;
        MaxValue = maxValue;
        Source = source;
        SourcePredicate = sourcePredicate;
    }

    /// <summary>Matches the raw field value.</summary>
    public static LogFieldFilter ValueEquals(int fieldIndex, ulong value) => new LogFieldFilter(fieldIndex, value, value, null);

    /// <summary>
    /// Matches raw field values from <paramref name="min"/> to <paramref name="max"/> (both inclusive).
    /// Intended for Raw/Ascending/Descending fields; on Hash/Handle fields it compares the stored hashes/handles.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="min"/> is greater than <paramref name="max"/>.</exception>
    public static LogFieldFilter ValueRange(int fieldIndex, ulong min, ulong max)
    {
        if (min > max) throw new ArgumentException("The lower bound must not exceed the upper bound.", nameof(min));
        return new LogFieldFilter(fieldIndex, min, max, null);
    }

    /// <summary>Matches the source value of a Hash/Handle field. Null and empty sources are equal.</summary>
    public static LogFieldFilter SourceEquals(int fieldIndex, string source) => new LogFieldFilter(fieldIndex, 0, 0, source ?? throw new ArgumentNullException(nameof(source)));

    /// <summary>
    /// Matches source values of a Hash/Handle field for which <paramref name="predicate"/> returns true (e.g. prefix or pattern matches).
    /// Null sources are passed as empty strings.
    /// </summary>
    /// <remarks>
    /// On <see cref="LogFieldKind.Handle"/> fields, the predicate is evaluated once per query for each distinct value of the lookup table,
    /// and the index is scanned for the matching handles (plus overflow handles, which are verified against the record header).
    /// On <see cref="LogFieldKind.Hash"/> fields, hashes can't be pre-filtered: the predicate is evaluated on the record header of every
    /// entry that passes the other filters, which is much slower. The predicate may be called concurrently by parallel queries.
    /// </remarks>
    public static LogFieldFilter SourceMatches(int fieldIndex, Func<string, bool> predicate) =>
        new LogFieldFilter(fieldIndex, 0, 0, null, predicate ?? throw new ArgumentNullException(nameof(predicate)));
}

/// <summary>Filter criteria for querying a log. All set criteria must match.</summary>
public sealed class LogQuery
{
    /// <summary>Inclusive lower time bound.</summary>
    public DateTime? From { get; set; }

    /// <summary>Exclusive upper time bound.</summary>
    public DateTime? To { get; set; }

    /// <summary>
    /// Inclusive lower id bound. Ids need not exist: <c>new LogEntryId(last.SegmentSequence, last.EntryIndex + 1)</c> continues after <c>last</c>.
    /// Ids are per log; <see cref="MultiLogReader"/> applies the bound to each log.
    /// </summary>
    public LogEntryId? FromId { get; set; }

    /// <summary>Exclusive upper id bound (e.g. <see cref="LogReader.GetEndId"/>). Ids are per log, like <see cref="FromId"/>.</summary>
    public LogEntryId? ToId { get; set; }

    /// <summary>Flag bits that must all be set.</summary>
    public ulong RequiredFlags { get; set; }

    /// <summary>Flag bits that must all be unset. Deleted entries are excluded by default.</summary>
    public ulong ExcludedFlags { get; set; } = LogReservedFlags.Deleted;

    /// <summary>Field filters; all must match.</summary>
    public IReadOnlyList<LogFieldFilter> FieldFilters { get; set; }

    /// <summary>Payload type ids to include. Null means all (payload queries for <c>T</c> restrict this to the type of <c>T</c>).</summary>
    public IReadOnlyList<ushort> TypeIds { get; set; }

    /// <summary>Return newest entries first.</summary>
    public bool Reverse { get; set; }

    /// <summary>Maximum number of results. Null means unlimited.</summary>
    public int? Limit { get; set; }

    internal LogQuery Clone() => (LogQuery)MemberwiseClone();
}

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

    public LogEntry(LogEntryInfo info, T payload)
    {
        Info = info;
        Payload = payload;
    }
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
}

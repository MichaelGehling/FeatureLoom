using System;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Globally unique and stable identifier of an entry within one log.
/// Encodes the segment sequence number (upper 32 bits) and the entry index within the segment (lower 32 bits).
/// Ids never shift: compaction keeps index slots of deleted entries.
/// </summary>
public readonly struct LogEntryId : IEquatable<LogEntryId>, IComparable<LogEntryId>
{
    /// <summary>The raw 64-bit value.</summary>
    public ulong Value { get; }

    /// <summary>Creates an id from its raw 64-bit value.</summary>
    public LogEntryId(ulong value) => Value = value;

    /// <summary>Creates an id from segment sequence number and entry index.</summary>
    public LogEntryId(uint segmentSequence, uint entryIndex) => Value = ((ulong)segmentSequence << 32) | entryIndex;

    /// <summary>Sequence number of the segment containing the entry.</summary>
    public uint SegmentSequence => (uint)(Value >> 32);

    /// <summary>Index of the entry within its segment.</summary>
    public uint EntryIndex => (uint)Value;

    /// <inheritdoc/>
    public bool Equals(LogEntryId other) => Value == other.Value;
    /// <inheritdoc/>
    public override bool Equals(object obj) => obj is LogEntryId other && Equals(other);
    /// <inheritdoc/>
    public override int GetHashCode() => Value.GetHashCode();
    /// <summary>Compares by <see cref="Value"/>: first by segment sequence, then by entry index (the order of the entries in the log).</summary>
    public int CompareTo(LogEntryId other) => Value.CompareTo(other.Value);
    /// <summary>Returns the id as <c>SegmentSequence:EntryIndex</c>, e.g. <c>3:17</c>.</summary>
    public override string ToString() => $"{SegmentSequence}:{EntryIndex}";

    /// <summary>True if both ids are equal.</summary>
    public static bool operator ==(LogEntryId left, LogEntryId right) => left.Value == right.Value;
    /// <summary>True if the ids differ.</summary>
    public static bool operator !=(LogEntryId left, LogEntryId right) => left.Value != right.Value;
    /// <summary>True if <paramref name="left"/> comes before <paramref name="right"/> in the log (see <see cref="CompareTo"/>).</summary>
    public static bool operator <(LogEntryId left, LogEntryId right) => left.Value < right.Value;
    /// <summary>True if <paramref name="left"/> comes after <paramref name="right"/> in the log (see <see cref="CompareTo"/>).</summary>
    public static bool operator >(LogEntryId left, LogEntryId right) => left.Value > right.Value;
    /// <summary>True if <paramref name="left"/> comes before or equals <paramref name="right"/> (see <see cref="CompareTo"/>).</summary>
    public static bool operator <=(LogEntryId left, LogEntryId right) => left.Value <= right.Value;
    /// <summary>True if <paramref name="left"/> comes after or equals <paramref name="right"/> (see <see cref="CompareTo"/>).</summary>
    public static bool operator >=(LogEntryId left, LogEntryId right) => left.Value >= right.Value;
}

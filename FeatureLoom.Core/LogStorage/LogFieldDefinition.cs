using System;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Defines how a custom field value is stored in the fixed-size index record.
/// </summary>
public enum LogFieldKind : byte
{
    /// <summary>Caller-supplied numeric value. Exact; supports equality, set and range filters.</summary>
    Raw = 0,
    /// <summary>Hash of a caller-supplied source value. Matches are verified against the source value in the record header.</summary>
    Hash = 1,
    /// <summary>
    /// Handle of a source value interned in the log's lookup table (<see cref="LogHandleTableFile"/>). Exact, supports equality and
    /// predicate filters on the source. 0 stands for null/empty; the field's max value is the overflow handle for values whose handle
    /// doesn't fit (e.g. 254 distinct values for 1 byte), which are verified against the record header. Requires a full record header.
    /// </summary>
    Handle = 2,
    /// <summary>Like <see cref="Raw"/>, but values never decrease within a log (enforced by the writer, see <see cref="LogStorageOptions.MonotonicFieldViolation"/>), enabling binary search.</summary>
    Ascending = 3,
    /// <summary>Like <see cref="Raw"/>, but values never increase within a log (enforced by the writer, see <see cref="LogStorageOptions.MonotonicFieldViolation"/>), enabling binary search.</summary>
    Descending = 4
}

/// <summary>
/// Definition of a custom index field. Immutable.
/// </summary>
public sealed class LogFieldDefinition
{
    /// <summary>Minimum field size in bytes.</summary>
    public const int MinSize = 1;
    /// <summary>Maximum field size in bytes.</summary>
    public const int MaxSize = 8;

    /// <summary>Unique field name within the schema.</summary>
    public string Name { get; }

    /// <summary>Storage kind of the field.</summary>
    public LogFieldKind Kind { get; }

    /// <summary>Number of bytes (1-8) the field takes in the index record of every entry; not the length of a source text.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="LogFieldKind.Raw"/>, <see cref="LogFieldKind.Ascending"/>, <see cref="LogFieldKind.Descending"/>: limits the largest value
    /// (see <see cref="MaxValue"/>); appending a larger one fails.</item>
    /// <item><see cref="LogFieldKind.Handle"/>: limits the number of distinct source values with an own handle (254 with 1 byte, 65,534 with
    /// 2 bytes). Further values are still found, but slower; in key fields (<see cref="LogKeyStatePolicy.KeyFields"/>) they are rejected.</item>
    /// <item><see cref="LogFieldKind.Hash"/>: size of the stored hash. A smaller one causes more collisions, which only cost query time.</item>
    /// </list>
    /// </remarks>
    public int Size { get; }

    /// <summary>Creates a field definition.</summary>
    /// <param name="name">Unique field name within the schema.</param>
    /// <param name="kind">What is stored in the index and how it can be searched.</param>
    /// <param name="size">Bytes per index record (1-8); what it limits depends on the kind, see <see cref="Size"/>.</param>
    /// <exception cref="ArgumentException">Name is empty or size is out of range.</exception>
    public LogFieldDefinition(string name, LogFieldKind kind, int size)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Field name must not be empty.", nameof(name));
        if (size < MinSize || size > MaxSize) throw new ArgumentOutOfRangeException(nameof(size), size, $"Field size must be between {MinSize} and {MaxSize} bytes.");
        Name = name;
        Kind = kind;
        Size = size;
    }

    /// <summary>Largest value that fits into the field.</summary>
    public ulong MaxValue => Size == 8 ? ulong.MaxValue : (1UL << (Size * 8)) - 1;

    /// <summary>Returns a description like <c>Level (Raw, 1 B)</c>.</summary>
    public override string ToString() => $"{Name} ({Kind}, {Size} B)";
}

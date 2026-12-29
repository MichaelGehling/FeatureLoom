using System;
using System.Collections.Generic;
using System.IO;

namespace FeatureLoom.LogStorage;

/// <summary>Key of the key state: payload type id (0 if not part of the key) and up to four handles (unused ones are 0).</summary>
internal readonly struct LogKey : IEquatable<LogKey>, IComparable<LogKey>
{
    public readonly ushort Type;
    public readonly ulong H0, H1, H2, H3;

    public LogKey(ushort type, ulong h0, ulong h1, ulong h2, ulong h3)
    {
        Type = type;
        H0 = h0;
        H1 = h1;
        H2 = h2;
        H3 = h3;
    }

    public ulong GetHandle(int index) => index == 0 ? H0 : index == 1 ? H1 : index == 2 ? H2 : H3;

    public bool Equals(LogKey other) => Type == other.Type && H0 == other.H0 && H1 == other.H1 && H2 == other.H2 && H3 == other.H3;

    public override bool Equals(object obj) => obj is LogKey other && Equals(other);

    public override int GetHashCode()
    {
        const ulong Mix = 0x9E3779B97F4A7C15UL;
        ulong h = (Type ^ H0) * Mix;
        h = (h ^ H1) * Mix;
        h = (h ^ H2) * Mix;
        h = (h ^ H3) * Mix;
        return (int)(h ^ (h >> 32));
    }

    public int CompareTo(LogKey other)
    {
        int c = Type.CompareTo(other.Type);
        if (c == 0) c = H0.CompareTo(other.H0);
        if (c == 0) c = H1.CompareTo(other.H1);
        if (c == 0) c = H2.CompareTo(other.H2);
        if (c == 0) c = H3.CompareTo(other.H3);
        return c;
    }

    public override string ToString() => $"{Type}:{H0}/{H1}/{H2}/{H3}";
}

/// <summary>Key definition stored in all key state files: key field names and whether the payload type id is part of the key.</summary>
internal sealed class LogKeyConfig : IEquatable<LogKeyConfig>
{
    public LogKeyConfig(string[] fields, bool includeType)
    {
        Fields = fields;
        IncludeType = includeType;
    }

    public string[] Fields { get; }
    public bool IncludeType { get; }

    public static LogKeyConfig FromPolicy(LogKeyStatePolicy policy)
    {
        if (policy == null || !policy.Enabled) return null;
        var fields = new string[policy.KeyFields?.Count ?? 0];
        for (int i = 0; i < fields.Length; i++) fields[i] = policy.KeyFields[i];
        return new LogKeyConfig(fields, policy.IncludeTypeInKey);
    }

    /// <exception cref="ArgumentException">The policy doesn't fit the schema.</exception>
    public void Validate(LogIndexSchema schema)
    {
        if (Fields.Length > LogKeyStatePolicy.MaxKeyFields) throw new ArgumentException($"At most {LogKeyStatePolicy.MaxKeyFields} key fields are supported.", "options");
        if (Fields.Length == 0 && !IncludeType) throw new ArgumentException("A key needs key fields or the payload type id.", "options");
        for (int i = 0; i < Fields.Length; i++)
        {
            string name = Fields[i];
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("Key field names must be set.", "options");
            for (int j = 0; j < i; j++)
            {
                if (Fields[j] == name) throw new ArgumentException($"Key field '{name}' is listed twice.", "options");
            }
            if (!schema.TryGetFieldIndex(name, out int index)) throw new ArgumentException($"Key field '{name}' is not a field of the schema.", "options");
            if (schema.Fields[index].Kind != LogFieldKind.Handle) throw new ArgumentException($"Key field '{name}' must be a {nameof(LogFieldKind.Handle)} field.", "options");
        }
    }

    public bool Equals(LogKeyConfig other)
    {
        if (other == null || IncludeType != other.IncludeType || Fields.Length != other.Fields.Length) return false;
        for (int i = 0; i < Fields.Length; i++)
        {
            if (!string.Equals(Fields[i], other.Fields[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public override bool Equals(object obj) => Equals(obj as LogKeyConfig);

    public override int GetHashCode() => Fields.Length * 2 + (IncludeType ? 1 : 0);
}

/// <summary>Extracts keys from index records of one segment schema (key fields mapped by name).</summary>
internal sealed class LogKeyMapping
{
    private readonly LogIndexSchema schema;
    private readonly int[] fieldIndices;
    private readonly ulong[] overflowHandles;
    private readonly bool includeType;

    private LogKeyMapping(LogIndexSchema schema, int[] fieldIndices, bool includeType)
    {
        this.schema = schema;
        this.fieldIndices = fieldIndices;
        this.includeType = includeType;
        overflowHandles = new ulong[fieldIndices.Length];
        for (int i = 0; i < fieldIndices.Length; i++) overflowHandles[i] = schema.Fields[fieldIndices[i]].MaxValue;
    }

    /// <summary>Null if the schema lacks a key field or stores it in another kind: then its records have no keys.</summary>
    public static LogKeyMapping TryCreate(LogIndexSchema schema, LogKeyConfig config)
    {
        var indices = new int[config.Fields.Length];
        for (int i = 0; i < indices.Length; i++)
        {
            if (!schema.TryGetFieldIndex(config.Fields[i], out indices[i]) || schema.Fields[indices[i]].Kind != LogFieldKind.Handle) return null;
        }
        return new LogKeyMapping(schema, indices, config.IncludeType);
    }

    public LogIndexSchema Schema => schema;

    /// <summary>Index of key field <paramref name="keyField"/> in the schema.</summary>
    public int GetFieldIndex(int keyField) => fieldIndices[keyField];

    /// <summary>False if a key field is unset (handle 0) or holds the overflow handle (no unique value).</summary>
    public bool TryGetKey(byte[] record, int offset, out LogKey key)
    {
        ushort type = includeType ? LogIndexRecordCodec.ReadTypeId(schema, record, offset) : (ushort)0;
        ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
        for (int i = 0; i < fieldIndices.Length; i++)
        {
            ulong handle = LogIndexRecordCodec.ReadField(schema, record, offset, fieldIndices[i]);
            if (handle == 0 || handle == overflowHandles[i])
            {
                key = default;
                return false;
            }
            Set(i, handle, ref h0, ref h1, ref h2, ref h3);
        }
        key = new LogKey(type, h0, h1, h2, h3);
        return true;
    }

    /// <summary>Key of an entry being appended (field values in schema order); false if it has none.</summary>
    /// <exception cref="InvalidOperationException">A key field got the overflow handle.</exception>
    public bool TryGetKey(ushort typeId, ulong[] fieldValues, out LogKey key)
    {
        ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
        bool complete = true;
        for (int i = 0; i < fieldIndices.Length; i++)
        {
            ulong handle = fieldValues[fieldIndices[i]];
            if (handle == overflowHandles[i])
                throw new InvalidOperationException($"Key field '{schema.Fields[fieldIndices[i]].Name}' has no handles left (overflow); the entry can't be keyed. Use a larger field.");
            if (handle == 0) complete = false;
            Set(i, handle, ref h0, ref h1, ref h2, ref h3);
        }
        key = complete ? new LogKey(includeType ? typeId : (ushort)0, h0, h1, h2, h3) : default;
        return complete;
    }

    internal static void Set(int index, ulong value, ref ulong h0, ref ulong h1, ref ulong h2, ref ulong h3)
    {
        if (index == 0) h0 = value;
        else if (index == 1) h1 = value;
        else if (index == 2) h2 = value;
        else h3 = value;
    }
}

/// <summary>Occurrences of one key in one segment: its first and last entry (index and index timestamp) and the previous segment containing it.</summary>
internal struct LogKeyRange
{
    public uint FirstIndex;
    public long FirstTicks;
    public uint LastIndex;
    public long LastTicks;
    /// <summary>Sequence of the previous segment containing the key; 0 if none (or not linked yet).</summary>
    public uint Previous;

    public static void Track(Dictionary<LogKey, LogKeyRange> map, in LogKey key, uint index, long ticks)
    {
        if (map.TryGetValue(key, out var range))
        {
            range.LastIndex = index;
            range.LastTicks = ticks;
            map[key] = range;
        }
        else map[key] = new LogKeyRange { FirstIndex = index, FirstTicks = ticks, LastIndex = index, LastTicks = ticks };
    }

    /// <summary>Adds the keyed records of a block of index records (<paramref name="count"/> records starting with entry <paramref name="firstIndex"/>).</summary>
    public static void TrackRecords(LogIndexFileHeader header, LogKeyMapping mapping, byte[] records, int count, uint firstIndex, Dictionary<LogKey, LogKeyRange> map)
    {
        var schema = header.Schema;
        int size = schema.RecordSize;
        for (int i = 0; i < count; i++)
        {
            int offset = i * size;
            // Deleted entries don't form the state.
            if ((LogIndexRecordCodec.ReadFlags(schema, records, offset) & LogReservedFlags.Deleted) != 0) continue;
            if (!mapping.TryGetKey(records, offset, out var key)) continue;
            Track(map, key, firstIndex + (uint)i, header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(records, offset)).Ticks);
        }
    }

    /// <summary>Key ranges of the undeleted entries of an index file (also compressed ones).</summary>
    public static Dictionary<LogKey, LogKeyRange> ScanIndexFile(string indexFile, LogKeyConfig config)
    {
        var map = new Dictionary<LogKey, LogKeyRange>();
        using var index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        var mapping = LogKeyMapping.TryCreate(index.Schema, config);
        if (mapping == null || index.Count == 0) return map;
        int size = index.Schema.RecordSize;
        int perRead = Math.Max(1, 64 * 1024 / size);
        var buffer = new byte[perRead * size];
        for (long first = 0; first < index.Count; first += perRead)
        {
            int n = (int)Math.Min(perRead, index.Count - first);
            index.ReadRecords(first, n, buffer);
            TrackRecords(index.Header, mapping, buffer, n, (uint)first, map);
        }
        return map;
    }
}

/// <summary>State of one key: oldest and newest entry (ids are hints: they may be deleted meanwhile).</summary>
internal struct LogKeyStateEntry
{
    public LogEntryId Oldest;
    public long OldestTicks;
    public LogEntryId Newest;
    public long NewestTicks;
}

/// <summary>Copy of the latest value of a key whose segment was removed by retention.</summary>
internal sealed class LogRetiredValue
{
    public LogEntryId Id;
    public long Ticks;
    public LogIndexSchema Schema;
    public bool Deleted;
    /// <summary>Index record of the entry (in <see cref="Schema"/>); its position field is meaningless.</summary>
    public byte[] IndexRecord;
    /// <summary>Framed record (header and payload); empty once deleted.</summary>
    public byte[] Record;
}

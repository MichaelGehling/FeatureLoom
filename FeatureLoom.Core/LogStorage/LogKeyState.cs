using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FeatureLoom.Helpers;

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
        if (policy == null) return null;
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

/// <summary>Key file of a closed segment (<c>segment.&lt;seq&gt;.&lt;time&gt;.key</c>): the keys changed in the segment.</summary>
internal sealed class LogKeyFile
{
    public const byte FormatVersion = 1;
    private static readonly byte[] Magic = { (byte)'F', (byte)'L', (byte)'K', (byte)'F' };

    public Guid LogId;
    public uint Sequence;
    /// <summary>True once the maintenance set <see cref="LogKeyRange.Previous"/> (the writer writes unlinked files).</summary>
    public bool Linked;
    public LogKeyConfig Config;
    public Dictionary<LogKey, LogKeyRange> Entries = new Dictionary<LogKey, LogKeyRange>();

    public byte[] ToBytes()
    {
        var keys = LogKeyCodec.SortedKeys(Entries.Keys);
        var writer = new LogKeyBinaryWriter(64 + keys.Count * 64);
        writer.WriteBytes(Magic);
        writer.WriteByte(FormatVersion);
        writer.WriteByte(Linked ? (byte)1 : (byte)0);
        writer.WriteGuid(LogId);
        writer.WriteUInt32(Sequence);
        var widths = LogKeyCodec.WriteLayout(writer, Config, keys);
        writer.WriteUInt32((uint)keys.Count);
        foreach (var key in keys)
        {
            LogKeyCodec.WriteKey(writer, Config, widths, key);
            var range = Entries[key];
            writer.WriteUInt32(range.FirstIndex);
            writer.WriteUInt64((ulong)range.FirstTicks);
            writer.WriteUInt32(range.LastIndex);
            writer.WriteUInt64((ulong)range.LastTicks);
            writer.WriteUInt32(range.Previous);
        }
        return writer.ToArrayWithCrc();
    }

    /// <summary>Null if the data is no valid key file.</summary>
    public static LogKeyFile TryParse(byte[] data)
    {
        if (!LogKeyBinaryReader.TryCreate(data, Magic, FormatVersion, out var reader)) return null;
        try
        {
            var file = new LogKeyFile();
            file.Linked = (reader.ReadByte() & 1) != 0;
            file.LogId = reader.ReadGuid();
            file.Sequence = reader.ReadUInt32();
            var widths = LogKeyCodec.ReadLayout(ref reader, out file.Config);
            uint count = reader.ReadUInt32();
            for (uint i = 0; i < count; i++)
            {
                var key = LogKeyCodec.ReadKey(ref reader, file.Config, widths);
                file.Entries[key] = new LogKeyRange
                {
                    FirstIndex = reader.ReadUInt32(),
                    FirstTicks = (long)reader.ReadUInt64(),
                    LastIndex = reader.ReadUInt32(),
                    LastTicks = (long)reader.ReadUInt64(),
                    Previous = reader.ReadUInt32()
                };
            }
            return file;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Null if missing or invalid.</summary>
    public static LogKeyFile TryLoad(string path) => TryParse(LogKeyStateFiles.TryReadShared(path));
}

/// <summary>Merged key state (<c>keys.state</c>): per key the oldest and newest entry up to the covered segment.</summary>
internal sealed class LogKeyStateFile
{
    public const byte FormatVersion = 1;
    private static readonly byte[] Magic = { (byte)'F', (byte)'L', (byte)'K', (byte)'S' };

    public Guid LogId;
    /// <summary>Key files of all segments up to this sequence are merged (and linked).</summary>
    public uint Covered;
    /// <summary>Key expiry (<see cref="LogKeyStatePolicy.MaxAge"/>) in ticks; 0 = none.</summary>
    public long MaxAgeTicks;
    public LogKeyConfig Config;
    public Dictionary<LogKey, LogKeyStateEntry> Entries = new Dictionary<LogKey, LogKeyStateEntry>();

    public byte[] ToBytes()
    {
        var keys = LogKeyCodec.SortedKeys(Entries.Keys);
        var writer = new LogKeyBinaryWriter(64 + keys.Count * 64);
        writer.WriteBytes(Magic);
        writer.WriteByte(FormatVersion);
        writer.WriteByte(0);
        writer.WriteGuid(LogId);
        writer.WriteUInt32(Covered);
        writer.WriteUInt64((ulong)MaxAgeTicks);
        var widths = LogKeyCodec.WriteLayout(writer, Config, keys);
        writer.WriteUInt32((uint)keys.Count);
        foreach (var key in keys)
        {
            LogKeyCodec.WriteKey(writer, Config, widths, key);
            var entry = Entries[key];
            LogKeyCodec.WriteId(writer, entry.Oldest);
            writer.WriteUInt64((ulong)entry.OldestTicks);
            LogKeyCodec.WriteId(writer, entry.Newest);
            writer.WriteUInt64((ulong)entry.NewestTicks);
        }
        return writer.ToArrayWithCrc();
    }

    public static LogKeyStateFile TryParse(byte[] data)
    {
        if (!LogKeyBinaryReader.TryCreate(data, Magic, FormatVersion, out var reader)) return null;
        try
        {
            var file = new LogKeyStateFile();
            reader.ReadByte();
            file.LogId = reader.ReadGuid();
            file.Covered = reader.ReadUInt32();
            file.MaxAgeTicks = (long)reader.ReadUInt64();
            if (file.MaxAgeTicks < 0) throw new InvalidDataException("Invalid key expiry.");
            var widths = LogKeyCodec.ReadLayout(ref reader, out file.Config);
            uint count = reader.ReadUInt32();
            for (uint i = 0; i < count; i++)
            {
                var key = LogKeyCodec.ReadKey(ref reader, file.Config, widths);
                file.Entries[key] = new LogKeyStateEntry
                {
                    Oldest = LogKeyCodec.ReadId(ref reader),
                    OldestTicks = (long)reader.ReadUInt64(),
                    Newest = LogKeyCodec.ReadId(ref reader),
                    NewestTicks = (long)reader.ReadUInt64()
                };
            }
            return file;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}

/// <summary>Retired values (<c>keys.retired</c>): per key the latest value of the segments removed by retention.</summary>
internal sealed class LogRetiredValuesFile
{
    public const byte FormatVersion = 1;
    private static readonly byte[] Magic = { (byte)'F', (byte)'L', (byte)'K', (byte)'R' };

    public Guid LogId;
    public LogKeyConfig Config;
    public Dictionary<LogKey, LogRetiredValue> Entries = new Dictionary<LogKey, LogRetiredValue>();

    public byte[] ToBytes()
    {
        var keys = LogKeyCodec.SortedKeys(Entries.Keys);
        var schemas = new List<LogIndexSchema>();
        var schemaIndices = new ushort[keys.Count];
        int size = 64;
        for (int i = 0; i < keys.Count; i++)
        {
            var value = Entries[keys[i]];
            int s = schemas.FindIndex(x => LogIndexSchemaCodec.AreEqual(x, value.Schema));
            if (s < 0)
            {
                if (schemas.Count == ushort.MaxValue) throw new InvalidOperationException("Too many schemas.");
                s = schemas.Count;
                schemas.Add(value.Schema);
            }
            schemaIndices[i] = (ushort)s;
            size += 64 + value.IndexRecord.Length + value.Record.Length;
        }
        var writer = new LogKeyBinaryWriter(size);
        writer.WriteBytes(Magic);
        writer.WriteByte(FormatVersion);
        writer.WriteByte(0);
        writer.WriteGuid(LogId);
        writer.WriteUInt16((ushort)schemas.Count);
        foreach (var schema in schemas) writer.WriteSchema(schema);
        var widths = LogKeyCodec.WriteLayout(writer, Config, keys);
        writer.WriteUInt32((uint)keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            var value = Entries[keys[i]];
            LogKeyCodec.WriteKey(writer, Config, widths, keys[i]);
            LogKeyCodec.WriteId(writer, value.Id);
            writer.WriteUInt64((ulong)value.Ticks);
            writer.WriteUInt16(schemaIndices[i]);
            writer.WriteByte(value.Deleted ? (byte)1 : (byte)0);
            writer.WriteBytes(value.IndexRecord);
            writer.WriteUInt32((uint)value.Record.Length);
            writer.WriteBytes(value.Record);
        }
        return writer.ToArrayWithCrc();
    }

    public static LogRetiredValuesFile TryParse(byte[] data)
    {
        if (!LogKeyBinaryReader.TryCreate(data, Magic, FormatVersion, out var reader)) return null;
        try
        {
            var file = new LogRetiredValuesFile();
            reader.ReadByte();
            file.LogId = reader.ReadGuid();
            var schemas = new LogIndexSchema[reader.ReadUInt16()];
            for (int i = 0; i < schemas.Length; i++) schemas[i] = reader.ReadSchema();
            var widths = LogKeyCodec.ReadLayout(ref reader, out file.Config);
            uint count = reader.ReadUInt32();
            for (uint i = 0; i < count; i++)
            {
                var key = LogKeyCodec.ReadKey(ref reader, file.Config, widths);
                var value = new LogRetiredValue { Id = LogKeyCodec.ReadId(ref reader), Ticks = (long)reader.ReadUInt64() };
                int schemaIndex = reader.ReadUInt16();
                if (schemaIndex >= schemas.Length) throw new InvalidDataException("Invalid schema index.");
                value.Schema = schemas[schemaIndex];
                value.Deleted = reader.ReadByte() != 0;
                value.IndexRecord = reader.ReadBytes(value.Schema.RecordSize);
                value.Record = reader.ReadBytes((int)Math.Min(reader.ReadUInt32(), int.MaxValue));
                file.Entries[key] = value;
            }
            return file;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}

/// <summary>File names and shared file helpers of the key state.</summary>
internal static class LogKeyStateFiles
{
    public const string StateFileName = "keys.state";
    public const string RetiredFileName = "keys.retired";

    /// <summary>Reads a whole file while others may replace it; null if it doesn't exist.</summary>
    public static byte[] TryReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            if (stream.Length > int.MaxValue) throw new InvalidDataException($"'{path}' is too large.");
            var data = new byte[stream.Length];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read <= 0) return null;
                offset += read;
            }
            return data;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Replaces a file atomically: temp file (flushed to disk), then replace or rename.</summary>
    public static void WriteAtomic(string path, byte[] data)
    {
        string tempFile = path + LogCompressedSegment.TempExtension;
        try
        {
            using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                output.Write(data, 0, data.Length);
                output.Flush(true);
            }
            // Works while readers hold the file open (they share delete access).
            if (File.Exists(path)) File.Replace(tempFile, path, null);
            else File.Move(tempFile, path);
        }
        catch
        {
            TryDelete(tempFile);
            throw;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    public static string GetKeyFilePath(string indexFile) => Path.ChangeExtension(indexFile, LogSegmentFiles.KeyFileExtension);
}

/// <summary>Encoding of keys and key layouts shared by the key state files.</summary>
internal static class LogKeyCodec
{
    public static List<LogKey> SortedKeys(IEnumerable<LogKey> keys)
    {
        var list = new List<LogKey>(keys);
        list.Sort();
        return list;
    }

    /// <summary>
    /// Writes the key layout (u8 flags: bit 0 type id in key | u8 field count | per field: u8 stored width + u16 length + UTF-8 name);
    /// the widths are the bytes needed for the largest handle among <paramref name="keys"/>.
    /// </summary>
    public static int[] WriteLayout(LogKeyBinaryWriter writer, LogKeyConfig config, List<LogKey> keys)
    {
        var widths = new int[config.Fields.Length];
        for (int i = 0; i < widths.Length; i++)
        {
            ulong max = 0;
            foreach (var key in keys) max = Math.Max(max, key.GetHandle(i));
            int width = 1;
            while (width < 8 && (max >> (width * 8)) != 0) width++;
            widths[i] = width;
        }
        writer.WriteByte(config.IncludeType ? (byte)1 : (byte)0);
        writer.WriteByte((byte)widths.Length);
        for (int i = 0; i < widths.Length; i++)
        {
            writer.WriteByte((byte)widths[i]);
            writer.WriteString(config.Fields[i]);
        }
        return widths;
    }

    public static int[] ReadLayout(ref LogKeyBinaryReader reader, out LogKeyConfig config)
    {
        bool includeType = (reader.ReadByte() & 1) != 0;
        int count = reader.ReadByte();
        if (count > LogKeyStatePolicy.MaxKeyFields) throw new InvalidDataException("Too many key fields.");
        var widths = new int[count];
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            widths[i] = reader.ReadByte();
            if (widths[i] < 1 || widths[i] > 8) throw new InvalidDataException("Invalid key field width.");
            names[i] = reader.ReadString();
        }
        config = new LogKeyConfig(names, includeType);
        return widths;
    }

    public static void WriteKey(LogKeyBinaryWriter writer, LogKeyConfig config, int[] widths, in LogKey key)
    {
        if (config.IncludeType) writer.WriteUInt16(key.Type);
        for (int i = 0; i < widths.Length; i++) writer.Write(key.GetHandle(i), widths[i]);
    }

    public static LogKey ReadKey(ref LogKeyBinaryReader reader, LogKeyConfig config, int[] widths)
    {
        ushort type = config.IncludeType ? reader.ReadUInt16() : (ushort)0;
        ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
        for (int i = 0; i < widths.Length; i++) LogKeyMapping.Set(i, reader.Read(widths[i]), ref h0, ref h1, ref h2, ref h3);
        return new LogKey(type, h0, h1, h2, h3);
    }

    public static void WriteId(LogKeyBinaryWriter writer, LogEntryId id)
    {
        writer.WriteUInt32(id.SegmentSequence);
        writer.WriteUInt32(id.EntryIndex);
    }

    public static LogEntryId ReadId(ref LogKeyBinaryReader reader)
    {
        uint sequence = reader.ReadUInt32();
        return new LogEntryId(sequence, reader.ReadUInt32());
    }
}

/// <summary>Growable little-endian buffer; <see cref="ToArrayWithCrc"/> appends the CRC-32C of all bytes.</summary>
internal sealed class LogKeyBinaryWriter
{
    private byte[] buffer;
    private int length;

    public LogKeyBinaryWriter(int capacity) => buffer = new byte[Math.Max(64, capacity)];

    private void Ensure(int count)
    {
        if (length + count <= buffer.Length) return;
        Array.Resize(ref buffer, Math.Max(length + count, buffer.Length * 2));
    }

    public void WriteByte(byte value)
    {
        Ensure(1);
        buffer[length++] = value;
    }

    public void Write(ulong value, int size)
    {
        Ensure(size);
        LittleEndian.Write(buffer, length, value, size);
        length += size;
    }

    public void WriteUInt16(ushort value) => Write(value, 2);
    public void WriteUInt32(uint value) => Write(value, 4);
    public void WriteUInt64(ulong value) => Write(value, 8);

    public void WriteBytes(byte[] data)
    {
        Ensure(data.Length);
        Buffer.BlockCopy(data, 0, buffer, length, data.Length);
        length += data.Length;
    }

    public void WriteGuid(Guid value) => WriteBytes(value.ToByteArray());

    public void WriteString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > ushort.MaxValue) throw new InvalidOperationException("Name is too long.");
        WriteUInt16((ushort)bytes.Length);
        WriteBytes(bytes);
    }

    public void WriteSchema(LogIndexSchema schema)
    {
        int size = LogIndexSchemaCodec.GetSize(schema);
        Ensure(size);
        length = LogIndexSchemaCodec.Write(schema, buffer, length);
    }

    public byte[] ToArrayWithCrc()
    {
        var result = new byte[length + 4];
        Buffer.BlockCopy(buffer, 0, result, 0, length);
        LittleEndian.WriteUInt32(result, length, Crc32C.Compute(result, 0, length));
        return result;
    }
}

/// <summary>Reader over a CRC-checked key state file; reads beyond the data throw <see cref="InvalidDataException"/>.</summary>
internal struct LogKeyBinaryReader
{
    private readonly byte[] data;
    private readonly int end;
    private int pos;

    private LogKeyBinaryReader(byte[] data, int pos, int end)
    {
        this.data = data;
        this.pos = pos;
        this.end = end;
    }

    /// <summary>Checks CRC, magic and version; positions the reader after the version byte.</summary>
    public static bool TryCreate(byte[] data, byte[] magic, byte version, out LogKeyBinaryReader reader)
    {
        reader = default;
        if (data == null || data.Length < magic.Length + 1 + 4) return false;
        int end = data.Length - 4;
        if (LittleEndian.ReadUInt32(data, end) != Crc32C.Compute(data, 0, end)) return false;
        for (int i = 0; i < magic.Length; i++)
        {
            if (data[i] != magic[i]) return false;
        }
        if (data[magic.Length] != version) return false;
        reader = new LogKeyBinaryReader(data, magic.Length + 1, end);
        return true;
    }

    private int Take(int count)
    {
        if (count < 0 || pos + count > end) throw new InvalidDataException("Key state file is truncated.");
        int start = pos;
        pos += count;
        return start;
    }

    public byte ReadByte() => data[Take(1)];
    public ulong Read(int size) => LittleEndian.Read(data, Take(size), size);
    public ushort ReadUInt16() => LittleEndian.ReadUInt16(data, Take(2));
    public uint ReadUInt32() => LittleEndian.ReadUInt32(data, Take(4));
    public ulong ReadUInt64() => LittleEndian.ReadUInt64(data, Take(8));

    public byte[] ReadBytes(int count)
    {
        int start = Take(count);
        var result = new byte[count];
        Buffer.BlockCopy(data, start, result, 0, count);
        return result;
    }

    public Guid ReadGuid() => new Guid(ReadBytes(16));

    public string ReadString()
    {
        int count = ReadUInt16();
        int start = Take(count);
        return Encoding.UTF8.GetString(data, start, count);
    }

    public LogIndexSchema ReadSchema() => LogIndexSchemaCodec.Read(data, ref pos, end);
}

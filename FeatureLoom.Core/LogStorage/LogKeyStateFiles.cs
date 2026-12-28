using System;
using System.Collections.Generic;
using System.IO;

namespace FeatureLoom.LogStorage;

/// <summary>File names of the key state.</summary>
internal static class LogKeyStateFiles
{
    public const string StateFileName = "keys.state";
    public const string RetiredFileName = "keys.retired";

    public static string GetKeyFilePath(string indexFile) => Path.ChangeExtension(indexFile, LogSegmentFiles.KeyFileExtension);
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
        var writer = LogKeyCodec.BeginFile(Magic, FormatVersion, Linked ? (byte)1 : (byte)0, LogId, keys.Count * 64);
        writer.WriteUInt32(Sequence);
        var widths = LogKeyCodec.WriteLayout(writer, Config, keys);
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
    public static LogKeyFile TryParse(byte[] data) => LogKeyCodec.TryParseFile(data, Magic, FormatVersion, Read);

    private static LogKeyFile Read(ref LogKeyBinaryReader reader, byte flags, Guid logId)
    {
        var file = new LogKeyFile { LogId = logId, Linked = (flags & 1) != 0, Sequence = reader.ReadUInt32() };
        var widths = LogKeyCodec.ReadLayout(ref reader, out file.Config, out uint count);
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

    /// <summary>Null if missing or invalid.</summary>
    public static LogKeyFile TryLoad(string path) => TryParse(LogFileIO.TryReadShared(path));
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
        var writer = LogKeyCodec.BeginFile(Magic, FormatVersion, 0, LogId, keys.Count * 64);
        writer.WriteUInt32(Covered);
        writer.WriteUInt64((ulong)MaxAgeTicks);
        var widths = LogKeyCodec.WriteLayout(writer, Config, keys);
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

    public static LogKeyStateFile TryParse(byte[] data) => LogKeyCodec.TryParseFile(data, Magic, FormatVersion, Read);

    private static LogKeyStateFile Read(ref LogKeyBinaryReader reader, byte flags, Guid logId)
    {
        var file = new LogKeyStateFile { LogId = logId, Covered = reader.ReadUInt32(), MaxAgeTicks = (long)reader.ReadUInt64() };
        if (file.MaxAgeTicks < 0) throw new InvalidDataException("Invalid key expiry.");
        var widths = LogKeyCodec.ReadLayout(ref reader, out file.Config, out uint count);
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
        int size = 0;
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
        var writer = LogKeyCodec.BeginFile(Magic, FormatVersion, 0, LogId, size);
        writer.WriteUInt16((ushort)schemas.Count);
        foreach (var schema in schemas) writer.WriteSchema(schema);
        var widths = LogKeyCodec.WriteLayout(writer, Config, keys);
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

    public static LogRetiredValuesFile TryParse(byte[] data) => LogKeyCodec.TryParseFile(data, Magic, FormatVersion, Read);

    private static LogRetiredValuesFile Read(ref LogKeyBinaryReader reader, byte flags, Guid logId)
    {
        var file = new LogRetiredValuesFile { LogId = logId };
        var schemas = new LogIndexSchema[reader.ReadUInt16()];
        for (int i = 0; i < schemas.Length; i++) schemas[i] = reader.ReadSchema();
        var widths = LogKeyCodec.ReadLayout(ref reader, out file.Config, out uint count);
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
}

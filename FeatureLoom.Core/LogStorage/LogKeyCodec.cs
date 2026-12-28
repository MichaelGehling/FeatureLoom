using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>Encoding of keys and key layouts shared by the key state files.</summary>
internal static class LogKeyCodec
{
    /// <summary>Reads the part of a file behind the common start; reads beyond the data throw <see cref="InvalidDataException"/>.</summary>
    public delegate T FileReader<T>(ref LogKeyBinaryReader reader, byte flags, Guid logId);

    /// <summary>
    /// Starts a file: magic | u8 version | u8 flags | log id. The specific part and the layout (see <see cref="WriteLayout"/>) follow;
    /// <see cref="LogKeyBinaryWriter.ToArrayWithCrc"/> completes it. <paramref name="expectedSize"/> is the estimated size of the remaining
    /// data, to avoid growing the buffer.
    /// </summary>
    public static LogKeyBinaryWriter BeginFile(byte[] magic, byte version, byte flags, Guid logId, int expectedSize)
    {
        var writer = new LogKeyBinaryWriter(64 + expectedSize);
        writer.WriteBytes(magic);
        writer.WriteByte(version);
        writer.WriteByte(flags);
        writer.WriteGuid(logId);
        return writer;
    }

    /// <summary>Counterpart of <see cref="BeginFile"/>; null if the data is missing or no valid file of this type and version.</summary>
    public static T TryParseFile<T>(byte[] data, byte[] magic, byte version, FileReader<T> read) where T : class
    {
        if (!LogKeyBinaryReader.TryCreate(data, magic, version, out var reader)) return null;
        try
        {
            byte flags = reader.ReadByte();
            return read(ref reader, flags, reader.ReadGuid());
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static List<LogKey> SortedKeys(IEnumerable<LogKey> keys)
    {
        var list = new List<LogKey>(keys);
        list.Sort();
        return list;
    }

    /// <summary>
    /// Writes the key layout (u8 flags: bit 0 type id in key | u8 field count | per field: u8 stored width + u16 length + UTF-8 name)
    /// and the u32 key count; the keys with their values follow. The widths are the bytes needed for the largest handle among <paramref name="keys"/>.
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
        writer.WriteUInt32((uint)keys.Count);
        return widths;
    }

    public static int[] ReadLayout(ref LogKeyBinaryReader reader, out LogKeyConfig config, out uint keyCount)
    {
        bool includeType = (reader.ReadByte() & 1) != 0;
        int fieldCount = reader.ReadByte();
        if (fieldCount > LogKeyStatePolicy.MaxKeyFields) throw new InvalidDataException("Too many key fields.");
        var widths = new int[fieldCount];
        var names = new string[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            widths[i] = reader.ReadByte();
            if (widths[i] < 1 || widths[i] > 8) throw new InvalidDataException("Invalid key field width.");
            names[i] = reader.ReadString();
        }
        config = new LogKeyConfig(names, includeType);
        keyCount = reader.ReadUInt32();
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

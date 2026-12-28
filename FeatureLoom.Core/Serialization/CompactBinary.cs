using System;
using System.IO;
using System.Text;

namespace FeatureLoom.Serialization;

/// <summary>Growing buffer with the basic encodings of <see cref="SelectiveSerializer{T}"/>. Multi-byte values are little-endian.</summary>
internal sealed class CompactBinaryWriter
{
    private const int MaxRetainedSize = 1024 * 1024;

    [ThreadStatic] private static CompactBinaryWriter pooled;

    private MemoryStream stream;

    public byte[] Buffer { get; private set; } = new byte[256];
    public int Count { get; private set; }

    /// <summary>Takes the writer of this thread. A nested call (e.g. serialization inside a getter) gets its own one.</summary>
    public static CompactBinaryWriter Rent()
    {
        var writer = pooled ?? new CompactBinaryWriter();
        pooled = null;
        writer.Count = 0;
        return writer;
    }

    public void Return()
    {
        // A single huge object must not keep its memory for the lifetime of the thread.
        if (Buffer.Length > MaxRetainedSize || stream?.Capacity > MaxRetainedSize) return;
        pooled = this;
    }

    /// <summary>Temporary stream for data whose length must be known before it is written.</summary>
    public MemoryStream GetEmptyStream()
    {
        stream ??= new MemoryStream();
        stream.SetLength(0);
        return stream;
    }

    private void EnsureCapacity(int additional)
    {
        long required = (long)Count + additional;
        if (required <= Buffer.Length) return;
        if (required > int.MaxValue) throw new InvalidOperationException("The serialized data exceeds the maximum size.");
        var extended = new byte[(int)Math.Min(int.MaxValue, Math.Max(required, Buffer.Length * 2L))];
        System.Buffer.BlockCopy(Buffer, 0, extended, 0, Count);
        Buffer = extended;
    }

    public void Skip(int count)
    {
        EnsureCapacity(count);
        Count += count;
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        Buffer[Count++] = value;
    }

    /// <summary>Writes the lowest <paramref name="byteCount"/> bytes of <paramref name="value"/>.</summary>
    public void WriteFixed(ulong value, int byteCount)
    {
        EnsureCapacity(byteCount);
        var buffer = Buffer;
        int position = Count;
        for (int i = 0; i < byteCount; i++, value >>= 8) buffer[position + i] = (byte)value;
        Count = position + byteCount;
    }

    /// <summary>Writes 7 bits per byte, lowest first; the highest bit means that another byte follows. A ninth byte holds 8 bits.</summary>
    public void WriteVarUInt(ulong value)
    {
        EnsureCapacity(9);
        Count = WriteVarUIntAt(Count, value);
    }

    /// <summary>Overwrites already reserved bytes. Returns the position after the value.</summary>
    public int WriteVarUIntAt(int position, ulong value)
    {
        var buffer = Buffer;
        for (int i = 0; i < 8 && value >= 0x80; i++, value >>= 7) buffer[position++] = (byte)(value | 0x80);
        buffer[position++] = (byte)value;
        return position;
    }

    /// <summary>Writes the length and the bytes.</summary>
    public void WriteBytes(byte[] bytes, int count)
    {
        WriteVarUInt((ulong)count);
        EnsureCapacity(count);
        System.Buffer.BlockCopy(bytes, 0, Buffer, Count, count);
        Count += count;
    }

    /// <summary>Writes the UTF-8 length and the UTF-8 bytes.</summary>
    public void WriteString(string value)
    {
        const int MaxBytesPerChar = 3;
        if (value.Length <= 0x7F / MaxBytesPerChar)
        {
            // The length certainly fits into one byte, so counting the bytes first isn't necessary.
            EnsureCapacity(1 + value.Length * MaxBytesPerChar);
            int length = Encoding.UTF8.GetBytes(value, 0, value.Length, Buffer, Count + 1);
            Buffer[Count] = (byte)length;
            Count += 1 + length;
        }
        else
        {
            int length = Encoding.UTF8.GetByteCount(value);
            WriteVarUInt((ulong)length);
            EnsureCapacity(length);
            Count += Encoding.UTF8.GetBytes(value, 0, value.Length, Buffer, Count);
        }
    }
}

/// <summary>Reads what <see cref="CompactBinaryWriter"/> wrote. Returns false instead of reading beyond the end.</summary>
internal struct CompactBinaryReader
{
    private readonly byte[] data;
    private readonly int end;
    private int position;

    public CompactBinaryReader(ArraySegment<byte> segment)
    {
        data = segment.Array;
        position = segment.Offset;
        end = segment.Offset + segment.Count;
    }

    public readonly bool IsAtEnd => position == end;

    public bool TryReadByte(out byte value)
    {
        if (position >= end)
        {
            value = 0;
            return false;
        }
        value = data[position++];
        return true;
    }

    public bool TryReadFixed(int byteCount, out ulong value)
    {
        value = 0;
        if (end - position < byteCount) return false;
        for (int i = byteCount - 1; i >= 0; i--) value = value << 8 | data[position + i];
        position += byteCount;
        return true;
    }

    public bool TryReadVarUInt(out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 56; shift += 7)
        {
            if (position >= end) return false;
            byte b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return true;
        }
        if (position >= end) return false;
        value |= (ulong)data[position++] << 56;
        return true;
    }

    /// <summary>Reads a length and returns that many bytes as a view on the data.</summary>
    public bool TryReadBytes(out ArraySegment<byte> bytes)
    {
        bytes = default;
        if (!TryReadVarUInt(out ulong length) || length > (ulong)(end - position)) return false;
        bytes = new ArraySegment<byte>(data, position, (int)length);
        position += (int)length;
        return true;
    }
}

using System;

namespace FeatureLoom.Helpers;

/// <summary>
/// Variable-length encoding of unsigned integers (unsigned LEB128): 7 bits per byte, least significant group first,
/// high bit set on all bytes except the last. Values below 128 take one byte, a <see cref="uint"/> at most 5 bytes,
/// a <see cref="ulong"/> at most 10 bytes. Works on byte arrays on all targets.
/// </summary>
public static class VarUInt
{
    /// <summary>Maximum encoded size of a 64-bit value.</summary>
    public const int MaxSize = 10;

    /// <summary>Maximum encoded size of a 32-bit value.</summary>
    public const int MaxSize32 = 5;

    /// <summary>Returns the number of bytes needed to encode <paramref name="value"/>.</summary>
    public static int GetSize(ulong value)
    {
        int size = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            size++;
        }
        return size;
    }

    /// <summary>Writes <paramref name="value"/> at <paramref name="offset"/> and returns the number of bytes written.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The encoded value does not fit into the buffer.</exception>
    public static int Write(byte[] buffer, int offset, ulong value)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || offset > buffer.Length - GetSize(value)) throw new ArgumentOutOfRangeException(nameof(offset), offset, "Range exceeds the buffer.");
        int pos = offset;
        while (value >= 0x80)
        {
            buffer[pos++] = (byte)(value | 0x80);
            value >>= 7;
        }
        buffer[pos++] = (byte)value;
        return pos - offset;
    }

    /// <summary>
    /// Reads a value starting at <paramref name="offset"/>, using at most <paramref name="count"/> bytes.
    /// Returns the number of bytes read, 0 if the data ends before the value is complete, or -1 if the encoding is
    /// invalid (longer than <see cref="MaxSize"/> bytes or exceeding 64 bits).
    /// </summary>
    public static int TryRead(byte[] buffer, int offset, int count, out ulong value)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");
        value = 0;
        int limit = Math.Min(count, MaxSize);
        for (int i = 0; i < limit; i++)
        {
            byte b = buffer[offset + i];
            // The 10th byte may only contribute the single remaining bit.
            if (i == MaxSize - 1 && b > 1) return -1;
            value |= (ulong)(b & 0x7F) << (7 * i);
            if (b < 0x80) return i + 1;
        }
        value = 0;
        return count < MaxSize ? 0 : -1;
    }
}

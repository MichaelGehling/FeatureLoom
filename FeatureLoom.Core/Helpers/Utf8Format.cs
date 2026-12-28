using System;

namespace FeatureLoom.Helpers;

/// <summary>
/// Writes and parses numbers and timestamps as ASCII text (valid UTF-8) directly in byte arrays, without strings and allocations.
/// Culture-independent. Works on all targets (no System.Memory dependency on netstandard2.0).
/// </summary>
public static class Utf8Format
{
    /// <summary>Largest number of digits of a 64-bit value.</summary>
    public const int MaxDecimalSize = 20;

    /// <summary>Size of a 32-bit value in hexadecimal notation.</summary>
    public const int Hex32Size = 8;

    /// <summary>Size of a timestamp (<c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>).</summary>
    public const int UtcTimestampSize = 28;

    /// <summary>Number of decimal digits of <paramref name="value"/>.</summary>
    public static int GetDecimalSize(ulong value)
    {
        int size = 1;
        while (value >= 10)
        {
            value /= 10;
            size++;
        }
        return size;
    }

    /// <summary>Writes <paramref name="value"/> in decimal notation without leading zeros and returns the number of bytes written.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The text doesn't fit into the buffer.</exception>
    public static int WriteDecimal(byte[] buffer, int offset, ulong value)
    {
        int size = GetDecimalSize(value);
        CheckRange(buffer, offset, size);
        for (int i = offset + size - 1; i >= offset; i--)
        {
            ulong rest = value / 10;
            buffer[i] = (byte)('0' + (int)(value - rest * 10));
            value = rest;
        }
        return size;
    }

    /// <summary>
    /// Reads a decimal number starting at <paramref name="offset"/>; it ends at the first byte that is no digit, or after
    /// <paramref name="count"/> bytes. Returns the number of digits, 0 if there is none, or -1 if the value exceeds 64 bits.
    /// </summary>
    public static int TryReadDecimal(byte[] buffer, int offset, int count, out ulong value)
    {
        CheckRange(buffer, offset, count);
        value = 0;
        int i = 0;
        for (; i < count; i++)
        {
            uint digit = (uint)(buffer[offset + i] - '0');
            if (digit > 9) break;
            if (value > (ulong.MaxValue - digit) / 10)
            {
                value = 0;
                return -1;
            }
            value = value * 10 + digit;
        }
        return i;
    }

    /// <summary>Writes <paramref name="value"/> as <see cref="Hex32Size"/> lower-case hexadecimal digits.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The text doesn't fit into the buffer.</exception>
    public static void WriteHex32(byte[] buffer, int offset, uint value)
    {
        CheckRange(buffer, offset, Hex32Size);
        for (int i = offset + Hex32Size - 1; i >= offset; i--)
        {
            uint digit = value & 0xF;
            buffer[i] = (byte)(digit < 10 ? '0' + digit : 'a' + digit - 10);
            value >>= 4;
        }
    }

    /// <summary>Reads <see cref="Hex32Size"/> hexadecimal digits (upper or lower case); false if the bytes are something else.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
    public static bool TryReadHex32(byte[] buffer, int offset, out uint value)
    {
        CheckRange(buffer, offset, Hex32Size);
        value = 0;
        for (int i = offset; i < offset + Hex32Size; i++)
        {
            int b = buffer[i];
            int digit;
            if (b >= '0' && b <= '9') digit = b - '0';
            else if (b >= 'a' && b <= 'f') digit = b - 'a' + 10;
            else if (b >= 'A' && b <= 'F') digit = b - 'A' + 10;
            else return false;
            value = value << 4 | (uint)digit;
        }
        return true;
    }

    /// <summary>
    /// Writes <paramref name="utcTime"/> in ISO 8601 notation with all 7 decimals (<c>2024-01-31T12:34:56.1234567Z</c>,
    /// <see cref="UtcTimestampSize"/> bytes). The time is not converted: it has to be UTC.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The text doesn't fit into the buffer.</exception>
    public static void WriteUtcTimestamp(byte[] buffer, int offset, DateTime utcTime)
    {
        CheckRange(buffer, offset, UtcTimestampSize);
        var date = utcTime.Date;
        WriteDigits(buffer, offset, 4, date.Year);
        buffer[offset + 4] = (byte)'-';
        WriteDigits(buffer, offset + 5, 2, date.Month);
        buffer[offset + 7] = (byte)'-';
        WriteDigits(buffer, offset + 8, 2, date.Day);
        buffer[offset + 10] = (byte)'T';
        long ticks = utcTime.Ticks - date.Ticks;
        int seconds = (int)(ticks / TimeSpan.TicksPerSecond);
        WriteDigits(buffer, offset + 11, 2, seconds / 3600);
        buffer[offset + 13] = (byte)':';
        WriteDigits(buffer, offset + 14, 2, seconds / 60 % 60);
        buffer[offset + 16] = (byte)':';
        WriteDigits(buffer, offset + 17, 2, seconds % 60);
        buffer[offset + 19] = (byte)'.';
        WriteDigits(buffer, offset + 20, 7, (int)(ticks - seconds * TimeSpan.TicksPerSecond));
        buffer[offset + 27] = (byte)'Z';
    }

    /// <summary>
    /// Reads a timestamp in exactly the format of <see cref="WriteUtcTimestamp"/>; false if the bytes are something else.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
    public static bool TryReadUtcTimestamp(byte[] buffer, int offset, out DateTime utcTime)
    {
        CheckRange(buffer, offset, UtcTimestampSize);
        utcTime = default;
        if (buffer[offset + 4] != '-' || buffer[offset + 7] != '-' || buffer[offset + 10] != 'T' || buffer[offset + 13] != ':' ||
            buffer[offset + 16] != ':' || buffer[offset + 19] != '.' || buffer[offset + 27] != 'Z') return false;
        if (!TryReadDigits(buffer, offset, 4, out int year) || !TryReadDigits(buffer, offset + 5, 2, out int month) || !TryReadDigits(buffer, offset + 8, 2, out int day) ||
            !TryReadDigits(buffer, offset + 11, 2, out int hour) || !TryReadDigits(buffer, offset + 14, 2, out int minute) || !TryReadDigits(buffer, offset + 17, 2, out int second) ||
            !TryReadDigits(buffer, offset + 20, 7, out int fraction)) return false;
        if (year < 1 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59) return false;
        utcTime = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).AddTicks(fraction);
        return true;
    }

    private static void WriteDigits(byte[] buffer, int offset, int count, int value)
    {
        for (int i = offset + count - 1; i >= offset; i--)
        {
            int rest = value / 10;
            buffer[i] = (byte)('0' + value - rest * 10);
            value = rest;
        }
    }

    private static bool TryReadDigits(byte[] buffer, int offset, int count, out int value)
    {
        value = 0;
        for (int i = offset; i < offset + count; i++)
        {
            uint digit = (uint)(buffer[i] - '0');
            if (digit > 9) return false;
            value = value * 10 + (int)digit;
        }
        return true;
    }

    private static void CheckRange(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(offset), offset, "Range exceeds the buffer.");
    }
}

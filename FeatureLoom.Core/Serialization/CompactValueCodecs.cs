using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace FeatureLoom.Serialization;

/// <summary>Compact binary form of one value type. The formats are persisted: never change them, only add new ones.</summary>
internal abstract class CompactValueCodec<V>
{
    /// <summary>True only if the value can't be distinguished from <c>default(V)</c>; it is then not written at all.</summary>
    public abstract bool IsDefault(V value);
    public abstract void Write(CompactBinaryWriter writer, V value);
    public abstract bool TryRead(ref CompactBinaryReader reader, out V value);
}

/// <summary>Codecs for all member types with a compact form.</summary>
internal static class CompactValueCodecs
{
    private static readonly Dictionary<Type, object> codecs = CreateCodecs();

    private static Dictionary<Type, object> CreateCodecs()
    {
        var result = new Dictionary<Type, object>
        {
            [typeof(bool)] = new BoolCodec(),
            [typeof(bool?)] = new NullableBoolCodec(),
            [typeof(string)] = new StringCodec(),
            [typeof(byte[])] = new ByteArrayCodec(),
        };
        AddWithNullable(new ByteCodec());
        AddWithNullable(new IntegerCodec<sbyte>());
        AddWithNullable(new IntegerCodec<short>());
        AddWithNullable(new IntegerCodec<ushort>());
        AddWithNullable(new IntegerCodec<int>());
        AddWithNullable(new IntegerCodec<uint>());
        AddWithNullable(new IntegerCodec<long>());
        AddWithNullable(new IntegerCodec<ulong>());
        AddWithNullable(new IntegerCodec<char>());
        AddWithNullable(new FloatCodec());
        AddWithNullable(new DoubleCodec());
        AddWithNullable(new DecimalCodec());
        AddWithNullable(new DateTimeCodec());
        AddWithNullable(new DateTimeOffsetCodec());
        AddWithNullable(new TimeSpanCodec());
        AddWithNullable(new GuidCodec());
#if NET
        AddWithNullable(new DateOnlyCodec());
        AddWithNullable(new TimeOnlyCodec());
#endif
        return result;

        void AddWithNullable<V>(CompactValueCodec<V> codec) where V : struct
        {
            result[typeof(V)] = codec;
            result[typeof(V?)] = new NullableCodec<V>(codec);
        }
    }

    public static bool TryGet<V>(out CompactValueCodec<V> codec)
    {
        if (codecs.TryGetValue(typeof(V), out object found))
        {
            codec = (CompactValueCodec<V>)found;
            return true;
        }

        var underlyingType = Nullable.GetUnderlyingType(typeof(V));
        var valueType = underlyingType ?? typeof(V);
        if (valueType.IsEnum)
        {
            object enumCodec = Activator.CreateInstance(typeof(IntegerCodec<>).MakeGenericType(valueType));
            if (underlyingType != null) enumCodec = Activator.CreateInstance(typeof(NullableCodec<>).MakeGenericType(valueType), enumCodec);
            codec = (CompactValueCodec<V>)enumCodec;
            return true;
        }
#if !NET
        // Falling back to JSON would produce data that the .NET build of this library can't read, and vice versa.
        if (valueType.FullName == "System.DateOnly" || valueType.FullName == "System.TimeOnly")
        {
            throw new NotSupportedException($"{valueType.Name} requires a .NET build of FeatureLoom.Core instead of the .NET Standard build.");
        }
#endif
        codec = null;
        return false;
    }

    public static ulong ZigZag(long value) => (ulong)(value << 1) ^ (ulong)(value >> 63);
    public static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);
}

/// <summary>Stores null as default and all other values (also zero) with their value.</summary>
internal sealed class NullableCodec<V> : CompactValueCodec<V?> where V : struct
{
    private readonly CompactValueCodec<V> codec;

    public NullableCodec(CompactValueCodec<V> codec) => this.codec = codec;

    public override bool IsDefault(V? value) => !value.HasValue;
    public override void Write(CompactBinaryWriter writer, V? value) => codec.Write(writer, value.GetValueOrDefault());

    public override bool TryRead(ref CompactBinaryReader reader, out V? value)
    {
        bool success = codec.TryRead(ref reader, out V result);
        value = result;
        return success;
    }
}

/// <summary>Needs no data: true is the only value that isn't the default.</summary>
internal sealed class BoolCodec : CompactValueCodec<bool>
{
    public override bool IsDefault(bool value) => !value;
    public override void Write(CompactBinaryWriter writer, bool value) { }

    public override bool TryRead(ref CompactBinaryReader reader, out bool value)
    {
        value = true;
        return true;
    }
}

internal sealed class NullableBoolCodec : CompactValueCodec<bool?>
{
    public override bool IsDefault(bool? value) => !value.HasValue;
    public override void Write(CompactBinaryWriter writer, bool? value) => writer.WriteByte(value.GetValueOrDefault() ? (byte)1 : (byte)0);

    public override bool TryRead(ref CompactBinaryReader reader, out bool? value)
    {
        bool success = reader.TryReadByte(out byte data) && data <= 1;
        value = data == 1;
        return success;
    }
}

internal sealed class ByteCodec : CompactValueCodec<byte>
{
    public override bool IsDefault(byte value) => value == 0;
    public override void Write(CompactBinaryWriter writer, byte value) => writer.WriteByte(value);
    public override bool TryRead(ref CompactBinaryReader reader, out byte value) => reader.TryReadByte(out value);
}

/// <summary>
/// Char, enums and all integer types except byte: variable length, signed types as zigzag. The width isn't part of the format,
/// so types with the same signedness are compatible.
/// </summary>
internal sealed class IntegerCodec<V> : CompactValueCodec<V> where V : struct
{
    // For enums this is the type code of the underlying type.
    private static readonly TypeCode typeCode = Type.GetTypeCode(typeof(V));

    public override bool IsDefault(V value) => ToCode(value) == 0;
    public override void Write(CompactBinaryWriter writer, V value) => writer.WriteVarUInt(ToCode(value));

    // Safety: every Unsafe.As reinterprets V as the integer type of the same size reported by its type code.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ToCode(V value)
    {
        switch (typeCode)
        {
            case TypeCode.Int32: return CompactValueCodecs.ZigZag(Unsafe.As<V, int>(ref value));
            case TypeCode.Int64: return CompactValueCodecs.ZigZag(Unsafe.As<V, long>(ref value));
            case TypeCode.Int16: return CompactValueCodecs.ZigZag(Unsafe.As<V, short>(ref value));
            case TypeCode.SByte: return CompactValueCodecs.ZigZag(Unsafe.As<V, sbyte>(ref value));
            case TypeCode.UInt32: return Unsafe.As<V, uint>(ref value);
            case TypeCode.UInt64: return Unsafe.As<V, ulong>(ref value);
            case TypeCode.UInt16: return Unsafe.As<V, ushort>(ref value);
            case TypeCode.Char: return Unsafe.As<V, char>(ref value);
            case TypeCode.Byte: return Unsafe.As<V, byte>(ref value);
            default: throw new NotSupportedException($"{typeof(V).Name} is not an integer type.");
        }
    }

    public override bool TryRead(ref CompactBinaryReader reader, out V value)
    {
        value = default;
        if (!reader.TryReadVarUInt(out ulong code)) return false;
        long signed = CompactValueCodecs.UnZigZag(code);
        switch (typeCode)
        {
            case TypeCode.Int32: Unsafe.As<V, int>(ref value) = (int)signed; break;
            case TypeCode.Int64: Unsafe.As<V, long>(ref value) = signed; break;
            case TypeCode.Int16: Unsafe.As<V, short>(ref value) = (short)signed; break;
            case TypeCode.SByte: Unsafe.As<V, sbyte>(ref value) = (sbyte)signed; break;
            case TypeCode.UInt32: Unsafe.As<V, uint>(ref value) = (uint)code; break;
            case TypeCode.UInt64: Unsafe.As<V, ulong>(ref value) = code; break;
            case TypeCode.UInt16: Unsafe.As<V, ushort>(ref value) = (ushort)code; break;
            case TypeCode.Char: Unsafe.As<V, char>(ref value) = (char)code; break;
            case TypeCode.Byte: Unsafe.As<V, byte>(ref value) = (byte)code; break;
        }
        // Differs if the stored value was too large for V.
        return ToCode(value) == code;
    }
}

/// <summary>
/// Floating-point numbers. Many real values have few decimal places (21.53), which take 8 bytes as double but only 3 as decimal number.
/// </summary>
/// <remarks>
/// Format: variable-length code. Lowest 3 bits 0..6: index of the scale, the rest is the zigzag mantissa, value = mantissa / scale.
/// Code 7: the 8 bytes of a double follow. Code 15: the 4 bytes of a float follow.
/// The decimal form is only used if the division restores exactly the same bits.
/// </remarks>
internal static class CompactFloat
{
    public const ulong RawDouble = 7;
    public const ulong RawFloat = 15;

    // Powers of ten up to 10^22 are exact in double, and IEEE division is correctly rounded, so the result is the same on all platforms.
    // 3 bits allow 7 scales: 5 decimal places use the next one.
    private static readonly double[] scales = { 1, 10, 100, 1000, 10_000, 1_000_000, 10_000_000 };

    /// <summary>Finds the decimal form with the fewest digits.</summary>
    /// <param name="value">Value to encode; for a float the widened value.</param>
    /// <param name="isFloat">The result only has to be exact after rounding to float.</param>
    /// <param name="maxMantissa">Exclusive limit; must keep the code shorter than the raw form.</param>
    /// <param name="code">Code to store.</param>
    public static bool TryGetDecimalCode(double value, bool isFloat, double maxMantissa, out ulong code)
    {
        // Rounding error of value * scale relative to the exact decimal number; skips the expensive division for most misses.
        double tolerance = isFloat ? 1.0 / (1 << 22) : 1.0 / (1L << 51);
        for (int i = 0; i < scales.Length; i++)
        {
            double scaled = value * scales[i];
            double magnitude = Math.Abs(scaled);
            // Also false for NaN.
            if (!(magnitude < maxMantissa)) break;
            long mantissa = (long)(scaled < 0 ? scaled - 0.5 : scaled + 0.5);
            if (Math.Abs(scaled - mantissa) > magnitude * tolerance) continue;
            double restored = mantissa / scales[i];
            if (isFloat ? (float)restored != (float)value : restored != value) continue;
            code = CompactValueCodecs.ZigZag(mantissa) << 3 | (uint)i;
            return true;
        }
        code = 0;
        return false;
    }

    /// <summary>Returns false if <paramref name="code"/> isn't a decimal form.</summary>
    public static bool TryDecodeDecimal(ulong code, out double value)
    {
        int scale = (int)(code & 7);
        bool isDecimal = scale < scales.Length;
        value = isDecimal ? CompactValueCodecs.UnZigZag(code >> 3) / scales[scale] : 0;
        return isDecimal;
    }

    public static uint GetBits(float value) => Unsafe.As<float, uint>(ref value);
    public static float ToFloat(uint bits) => Unsafe.As<uint, float>(ref bits);
}

internal sealed class DoubleCodec : CompactValueCodec<double>
{
    // Codes below this limit take at most 5 bytes, the size of the raw float form.
    private const ulong ShortCodeLimit = 1UL << 35;

    // Compares bits: -0.0 must be kept.
    public override bool IsDefault(double value) => BitConverter.DoubleToInt64Bits(value) == 0;

    public override void Write(CompactBinaryWriter writer, double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        ulong code = 0;
        bool isDecimal = bits != long.MinValue && CompactFloat.TryGetDecimalCode(value, false, 1L << 52, out code);
        if (isDecimal && code < ShortCodeLimit)
        {
            writer.WriteVarUInt(code);
            return;
        }
        float single = (float)value;
        if (BitConverter.DoubleToInt64Bits(single) == bits)
        {
            writer.WriteVarUInt(CompactFloat.RawFloat);
            writer.WriteFixed(CompactFloat.GetBits(single), 4);
        }
        else if (isDecimal)
        {
            writer.WriteVarUInt(code);
        }
        else
        {
            writer.WriteVarUInt(CompactFloat.RawDouble);
            writer.WriteFixed((ulong)bits, 8);
        }
    }

    public override bool TryRead(ref CompactBinaryReader reader, out double value)
    {
        value = 0;
        if (!reader.TryReadVarUInt(out ulong code)) return false;
        if (CompactFloat.TryDecodeDecimal(code, out value)) return true;
        if (code == CompactFloat.RawDouble && reader.TryReadFixed(8, out ulong bits))
        {
            value = BitConverter.Int64BitsToDouble((long)bits);
            return true;
        }
        if (code == CompactFloat.RawFloat && reader.TryReadFixed(4, out bits))
        {
            value = CompactFloat.ToFloat((uint)bits);
            return true;
        }
        return false;
    }
}

internal sealed class FloatCodec : CompactValueCodec<float>
{
    public override bool IsDefault(float value) => CompactFloat.GetBits(value) == 0;

    public override void Write(CompactBinaryWriter writer, float value)
    {
        uint bits = CompactFloat.GetBits(value);
        if (bits != 0x8000_0000 && CompactFloat.TryGetDecimalCode(value, true, 1 << 24, out ulong code))
        {
            writer.WriteVarUInt(code);
            return;
        }
        writer.WriteVarUInt(CompactFloat.RawFloat);
        writer.WriteFixed(bits, 4);
    }

    public override bool TryRead(ref CompactBinaryReader reader, out float value)
    {
        value = 0;
        if (!reader.TryReadVarUInt(out ulong code)) return false;
        if (CompactFloat.TryDecodeDecimal(code, out double wide))
        {
            value = (float)wide;
            return true;
        }
        // A raw double is rejected, narrowing would lose precision. The raw float isn't widened, which would change signaling NaNs.
        if (code != CompactFloat.RawFloat || !reader.TryReadFixed(4, out ulong bits)) return false;
        value = CompactFloat.ToFloat((uint)bits);
        return true;
    }
}

/// <summary>Format: u8 (bit 0..4 scale, bit 5: high part follows, bit 6: negative), then the lower 64 bits and the high part as variable-length numbers.</summary>
internal sealed class DecimalCodec : CompactValueCodec<decimal>
{
    private const int HasHigh = 0x20;
    private const int Negative = 0x40;

    // 0.00 and -0 are equal to 0 but aren't the default value.
    public override bool IsDefault(decimal value)
    {
        if (value != 0) return false;
        GetParts(value, out _, out _, out int flags);
        return flags == 0;
    }

    private static void GetParts(decimal value, out ulong low, out uint high, out int flags)
    {
#if NET
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
#else
        int[] bits = decimal.GetBits(value);
#endif
        low = (uint)bits[0] | (ulong)(uint)bits[1] << 32;
        high = (uint)bits[2];
        flags = bits[3];
    }

    public override void Write(CompactBinaryWriter writer, decimal value)
    {
        GetParts(value, out ulong low, out uint high, out int flags);
        writer.WriteByte((byte)(flags >> 16 & 0x1F | (high != 0 ? HasHigh : 0) | (flags < 0 ? Negative : 0)));
        writer.WriteVarUInt(low);
        if (high != 0) writer.WriteVarUInt(high);
    }

    public override bool TryRead(ref CompactBinaryReader reader, out decimal value)
    {
        value = 0;
        ulong high = 0;
        if (!reader.TryReadByte(out byte header) || !reader.TryReadVarUInt(out ulong low)) return false;
        if ((header & HasHigh) != 0 && !reader.TryReadVarUInt(out high)) return false;
        int scale = header & 0x1F;
        if (scale > 28 || header > 0x7F || high > uint.MaxValue) return false;
        value = new decimal((int)low, (int)(low >> 32), (int)high, (header & Negative) != 0, (byte)scale);
        return true;
    }
}

/// <summary>Time differences in the largest unit that keeps them exact.</summary>
/// <remarks>Format: u8 (bit 0..1 kind, bit 2..3 unit, bit 4 negative, bit 5..7 number of bytes - 1), then the number of units with that many bytes.</remarks>
internal static class CompactTicks
{
    // Dates are stored relative to this day, so current ones take fewer bytes: 8 with full precision, 6 with ms, 5 with seconds, 3 without time.
    public static readonly long Epoch = new DateTime(2020, 1, 1).Ticks;

    private static readonly ulong[] units = { 1, TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerSecond, TimeSpan.TicksPerDay };

    public static void Write(CompactBinaryWriter writer, long ticks, int kind)
    {
        ulong magnitude = ticks < 0 ? 0UL - (ulong)ticks : (ulong)ticks;
        int unit = magnitude % TimeSpan.TicksPerMillisecond != 0 ? 0
            : magnitude % TimeSpan.TicksPerSecond != 0 ? 1
            : magnitude % TimeSpan.TicksPerDay != 0 ? 2
            : 3;
        magnitude /= units[unit];
        int byteCount = 1;
        for (ulong rest = magnitude >> 8; rest != 0; rest >>= 8) byteCount++;
        writer.WriteByte((byte)(kind | unit << 2 | (ticks < 0 ? 0x10 : 0) | byteCount - 1 << 5));
        writer.WriteFixed(magnitude, byteCount);
    }

    public static bool TryRead(ref CompactBinaryReader reader, out long ticks, out int kind)
    {
        ticks = 0;
        kind = 0;
        if (!reader.TryReadByte(out byte header) || !reader.TryReadFixed((header >> 5) + 1, out ulong magnitude)) return false;
        kind = header & 3;
        bool negative = (header & 0x10) != 0;
        ulong unit = units[header >> 2 & 3];
        ulong limit = negative ? 1UL << 63 : long.MaxValue;
        if (magnitude > limit / unit) return false;
        magnitude *= unit;
        ticks = negative ? (long)(0UL - magnitude) : (long)magnitude;
        return true;
    }

    public static bool TryReadDate(ref CompactBinaryReader reader, out long ticks, out int kind)
    {
        bool success = TryRead(ref reader, out ticks, out kind) && ticks >= -Epoch && ticks <= DateTime.MaxValue.Ticks - Epoch;
        ticks = success ? ticks + Epoch : 0;
        return success;
    }
}

internal sealed class DateTimeCodec : CompactValueCodec<DateTime>
{
    public override bool IsDefault(DateTime value) => value.Ticks == 0 && value.Kind == DateTimeKind.Unspecified;
    public override void Write(CompactBinaryWriter writer, DateTime value) => CompactTicks.Write(writer, value.Ticks - CompactTicks.Epoch, (int)value.Kind);

    public override bool TryRead(ref CompactBinaryReader reader, out DateTime value)
    {
        bool success = CompactTicks.TryReadDate(ref reader, out long ticks, out int kind) && kind <= (int)DateTimeKind.Local;
        value = success ? new DateTime(ticks, (DateTimeKind)kind) : default;
        return success;
    }
}

/// <summary>UTC time and offset in minutes.</summary>
internal sealed class DateTimeOffsetCodec : CompactValueCodec<DateTimeOffset>
{
    private const long MaxOffsetMinutes = 14 * 60;

    public override bool IsDefault(DateTimeOffset value) => value.UtcTicks == 0 && value.Offset == TimeSpan.Zero;

    public override void Write(CompactBinaryWriter writer, DateTimeOffset value)
    {
        CompactTicks.Write(writer, value.UtcTicks - CompactTicks.Epoch, 0);
        writer.WriteVarUInt(CompactValueCodecs.ZigZag(value.Offset.Ticks / TimeSpan.TicksPerMinute));
    }

    public override bool TryRead(ref CompactBinaryReader reader, out DateTimeOffset value)
    {
        value = default;
        if (!CompactTicks.TryReadDate(ref reader, out long utcTicks, out int kind) || kind != 0) return false;
        if (!reader.TryReadVarUInt(out ulong code) || code > CompactValueCodecs.ZigZag(MaxOffsetMinutes)) return false;
        long minutes = CompactValueCodecs.UnZigZag(code);
        long localTicks = utcTicks + minutes * TimeSpan.TicksPerMinute;
        if (localTicks < 0 || localTicks > DateTime.MaxValue.Ticks) return false;
        value = new DateTimeOffset(localTicks, TimeSpan.FromTicks(minutes * TimeSpan.TicksPerMinute));
        return true;
    }
}

internal sealed class TimeSpanCodec : CompactValueCodec<TimeSpan>
{
    public override bool IsDefault(TimeSpan value) => value.Ticks == 0;
    public override void Write(CompactBinaryWriter writer, TimeSpan value) => CompactTicks.Write(writer, value.Ticks, 0);

    public override bool TryRead(ref CompactBinaryReader reader, out TimeSpan value)
    {
        bool success = CompactTicks.TryRead(ref reader, out long ticks, out int kind) && kind == 0;
        value = new TimeSpan(ticks);
        return success;
    }
}

#if NET
/// <summary>Days relative to the epoch as zigzag.</summary>
internal sealed class DateOnlyCodec : CompactValueCodec<DateOnly>
{
    private static readonly int epochDay = (int)(CompactTicks.Epoch / TimeSpan.TicksPerDay);

    public override bool IsDefault(DateOnly value) => value.DayNumber == 0;
    public override void Write(CompactBinaryWriter writer, DateOnly value) => writer.WriteVarUInt(CompactValueCodecs.ZigZag(value.DayNumber - epochDay));

    public override bool TryRead(ref CompactBinaryReader reader, out DateOnly value)
    {
        value = default;
        if (!reader.TryReadVarUInt(out ulong code) || code > uint.MaxValue) return false;
        long day = CompactValueCodecs.UnZigZag(code) + epochDay;
        if (day < 0 || day > DateOnly.MaxValue.DayNumber) return false;
        value = DateOnly.FromDayNumber((int)day);
        return true;
    }
}

internal sealed class TimeOnlyCodec : CompactValueCodec<TimeOnly>
{
    public override bool IsDefault(TimeOnly value) => value.Ticks == 0;
    public override void Write(CompactBinaryWriter writer, TimeOnly value) => CompactTicks.Write(writer, value.Ticks, 0);

    public override bool TryRead(ref CompactBinaryReader reader, out TimeOnly value)
    {
        bool success = CompactTicks.TryRead(ref reader, out long ticks, out int kind) && kind == 0 && ticks >= 0 && ticks <= TimeOnly.MaxValue.Ticks;
        value = success ? new TimeOnly(ticks) : default;
        return success;
    }
}
#endif

/// <summary>16 bytes in the order of <see cref="Guid.ToByteArray()"/>.</summary>
internal sealed class GuidCodec : CompactValueCodec<Guid>
{
    public override bool IsDefault(Guid value) => value == Guid.Empty;

    public override void Write(CompactBinaryWriter writer, Guid value)
    {
        int position = writer.Count;
        writer.Skip(16);
#if NETSTANDARD2_0
        Buffer.BlockCopy(value.ToByteArray(), 0, writer.Buffer, position, 16);
#else
        value.TryWriteBytes(new Span<byte>(writer.Buffer, position, 16));
#endif
    }

    public override bool TryRead(ref CompactBinaryReader reader, out Guid value)
    {
        value = default;
        if (!reader.TryReadFixed(8, out ulong first) || !reader.TryReadFixed(8, out ulong second)) return false;
        value = new Guid((uint)first, (ushort)(first >> 32), (ushort)(first >> 48),
            (byte)second, (byte)(second >> 8), (byte)(second >> 16), (byte)(second >> 24),
            (byte)(second >> 32), (byte)(second >> 40), (byte)(second >> 48), (byte)(second >> 56));
        return true;
    }
}

internal sealed class StringCodec : CompactValueCodec<string>
{
    public override bool IsDefault(string value) => value == null;
    public override void Write(CompactBinaryWriter writer, string value) => writer.WriteString(value);

    public override bool TryRead(ref CompactBinaryReader reader, out string value)
    {
        bool success = reader.TryReadBytes(out var bytes);
        value = success ? Encoding.UTF8.GetString(bytes.Array, bytes.Offset, bytes.Count) : null;
        return success;
    }
}

internal sealed class ByteArrayCodec : CompactValueCodec<byte[]>
{
    public override bool IsDefault(byte[] value) => value == null;
    public override void Write(CompactBinaryWriter writer, byte[] value) => writer.WriteBytes(value, value.Length);

    public override bool TryRead(ref CompactBinaryReader reader, out byte[] value)
    {
        value = null;
        if (!reader.TryReadBytes(out var bytes)) return false;
        value = new byte[bytes.Count];
        Buffer.BlockCopy(bytes.Array, bytes.Offset, value, 0, value.Length);
        return true;
    }
}

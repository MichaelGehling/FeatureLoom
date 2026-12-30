using System;
using System.Linq;
using FeatureLoom.Collections;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Pins the exact byte encodings of the compact value codecs used by <see cref="SelectiveSerializer{T}"/>.
/// The format is persisted by LogStorage, so these expectations must never change.
/// Every encoding is preceded by the header of a single-member declaration: 03 (value follows) or 02 (default, no value).
/// </summary>
public class CompactValueCodecsTests
{
    private sealed class Box<V>
    {
        public V Value;
    }

    private enum ByteEnum : byte { None, High = 200 }
    private enum SByteEnum : sbyte { Min = sbyte.MinValue, Max = sbyte.MaxValue }
    private enum ShortEnum : short { Min = short.MinValue }
    private enum UIntEnum : uint { Max = uint.MaxValue }
    private enum LongEnum : long { Min = long.MinValue }

    private static SelectiveSerializer<Box<V>> Create<V>() =>
        new SelectiveSerializer<Box<V>>(() => new Box<V>()).Member(1, b => b.Value, (b, v) => b.Value = v);

    private static string Encode<V>(V value) => BitConverter.ToString(Create<V>().Serialize(new Box<V> { Value = value }));

    private static byte[] Parse(string hex) => hex.Length == 0 ? new byte[0] : hex.Split('-').Select(h => Convert.ToByte(h, 16)).ToArray();

    private static bool TryDecode<V>(string hex, out V value)
    {
        bool success = Create<V>().TryDeserialize(Parse(hex), out var box);
        value = success ? box.Value : default;
        return success;
    }

    /// <summary>Checks the exact bytes, that they decode to the same value and that every truncation is rejected.</summary>
    private static void AssertEncoding<V>(V value, string expectedHex, Func<V, object> identity = null)
    {
        identity ??= v => v;
        Assert.Equal(expectedHex, Encode(value));
        Assert.True(TryDecode(expectedHex, out V decoded));
        Assert.Equal(identity(value), identity(decoded));

        byte[] data = Parse(expectedHex);
        for (int length = 1; length < data.Length; length++)
        {
            Assert.False(Create<V>().TryDeserialize(new ByteSegment(data, 0, length), out _));
        }
    }

    private static object DoubleBits(double value) => BitConverter.DoubleToInt64Bits(value);
    private static object FloatBits(float value) => BitConverter.ToInt32(BitConverter.GetBytes(value), 0);

    [Fact]
    public void SignedIntegers_AreZigZagVarInts()
    {
        AssertEncoding(0, "02");
        AssertEncoding(1, "03-02");
        AssertEncoding(-1, "03-01");
        AssertEncoding(-64, "03-7F");
        AssertEncoding(64, "03-80-01");
        AssertEncoding(int.MaxValue, "03-FE-FF-FF-FF-0F");
        AssertEncoding(int.MinValue, "03-FF-FF-FF-FF-0F");
        AssertEncoding(long.MaxValue, "03-FE-FF-FF-FF-FF-FF-FF-FF-FF");
        AssertEncoding(long.MinValue, "03-FF-FF-FF-FF-FF-FF-FF-FF-FF");
        AssertEncoding(sbyte.MinValue, "03-FF-01");
        AssertEncoding(sbyte.MaxValue, "03-FE-01");
        AssertEncoding(short.MinValue, "03-FF-FF-03");
        AssertEncoding(short.MaxValue, "03-FE-FF-03");
    }

    [Fact]
    public void UnsignedIntegersAndChar_AreVarInts()
    {
        AssertEncoding<ushort>(127, "03-7F");
        AssertEncoding<ushort>(128, "03-80-01");
        AssertEncoding(ushort.MaxValue, "03-FF-FF-03");
        AssertEncoding(uint.MaxValue, "03-FF-FF-FF-FF-0F");
        AssertEncoding(ulong.MaxValue, "03-FF-FF-FF-FF-FF-FF-FF-FF-FF");
        AssertEncoding((1UL << 56) - 1, "03-FF-FF-FF-FF-FF-FF-FF-7F");
        AssertEncoding(1UL << 56, "03-80-80-80-80-80-80-80-80-01");
        AssertEncoding('\0', "02");
        AssertEncoding('A', "03-41");
        AssertEncoding(char.MaxValue, "03-FF-FF-03");
    }

    [Fact]
    public void Byte_IsStoredRaw()
    {
        AssertEncoding<byte>(0, "02");
        AssertEncoding<byte>(1, "03-01");
        AssertEncoding<byte>(200, "03-C8");
        AssertEncoding<byte>(255, "03-FF");
        AssertEncoding<byte?>(0, "03-00");
    }

    [Fact]
    public void Enums_UseTheIntegerCodecOfTheirUnderlyingType()
    {
        // Unlike byte members, byte-based enums are variable-length.
        AssertEncoding(ByteEnum.High, "03-C8-01");
        AssertEncoding(SByteEnum.Min, "03-FF-01");
        AssertEncoding(SByteEnum.Max, "03-FE-01");
        AssertEncoding(ShortEnum.Min, "03-FF-FF-03");
        AssertEncoding(UIntEnum.Max, "03-FF-FF-FF-FF-0F");
        AssertEncoding(LongEnum.Min, "03-FF-FF-FF-FF-FF-FF-FF-FF-FF");
        AssertEncoding<ByteEnum?>(null, "02");
        AssertEncoding<ByteEnum?>(ByteEnum.None, "03-00");
        AssertEncoding<UIntEnum?>(UIntEnum.Max, "03-FF-FF-FF-FF-0F");
    }

    [Fact]
    public void Integers_TooLargeForTheType_AreRejected()
    {
        Assert.False(TryDecode("03-80-02", out sbyte _));          // 128 as zigzag is 256
        Assert.False(TryDecode("03-80-80-04", out short _));       // 32768
        Assert.False(TryDecode("03-80-80-04", out ushort _));      // 65536
        Assert.False(TryDecode("03-80-80-04", out char _));
        Assert.False(TryDecode("03-80-80-80-80-10", out uint _));  // 2^32
        Assert.False(TryDecode("03-80-80-80-80-20", out int _));   // zigzag of 2^32
        Assert.False(TryDecode("03-80-02", out ByteEnum _));       // 256
        Assert.False(TryDecode("03-80-80-80-80-10", out UIntEnum? _));

        Assert.True(TryDecode("03-FF-FF-03", out char c));
        Assert.Equal(char.MaxValue, c);
    }

    [Fact]
    public void NullableValues_StoreZeroButNotNull()
    {
        AssertEncoding<int?>(null, "02");
        AssertEncoding<int?>(0, "03-00");
        AssertEncoding<long?>(-1, "03-01");
        AssertEncoding<bool?>(null, "02");
        AssertEncoding<bool?>(false, "03-00");
        AssertEncoding<bool?>(true, "03-01");
        AssertEncoding<double?>(0.0, "03-00");
        AssertEncoding<Guid?>(Guid.Empty, "03-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00");
        AssertEncoding<TimeSpan?>(TimeSpan.Zero, "03-0C-00");
    }

    [Fact]
    public void Bool_NeedsNoValueBytes_NullableBoolRejectsOtherBytes()
    {
        AssertEncoding(false, "02");
        AssertEncoding(true, "03");
        Assert.False(TryDecode("03-02", out bool? _));
        Assert.False(TryDecode("03-FF", out bool? _));
    }

    [Fact]
    public void Double_DecimalForms()
    {
        AssertEncoding(0.0, "02", DoubleBits);
        AssertEncoding(1.0, "03-10", DoubleBits);
        AssertEncoding(-3.0, "03-28", DoubleBits);
        AssertEncoding(0.1, "03-11", DoubleBits);
        AssertEncoding(21.5, "03-F1-1A", DoubleBits);
        AssertEncoding(21.53, "03-92-8D-02", DoubleBits);
        AssertEncoding(-0.001, "03-0B", DoubleBits);
        // Scale index 5 is 10^6: five decimal places use it as well.
        AssertEncoding(0.00001, "03-A5-01", DoubleBits);
        AssertEncoding(0.0000001, "03-16", DoubleBits);
        AssertEncoding(1.2345678, "03-E6-A9-98-5E", DoubleBits);
        // Long decimal code that is still shorter than the raw double, because the value isn't exact as float.
        AssertEncoding(1e15, "03-80-80-A0-E3-A4-FD-B5-1C", DoubleBits);
    }

    [Fact]
    public void Double_RawForms()
    {
        AssertEncoding(-0.0, "03-0F-00-00-00-80", DoubleBits);
        AssertEncoding(double.NaN, "03-0F-00-00-C0-FF", DoubleBits);
        AssertEncoding(double.PositiveInfinity, "03-0F-00-00-80-7F", DoubleBits);
        AssertEncoding(double.NegativeInfinity, "03-0F-00-00-80-FF", DoubleBits);
        // Exact as float and shorter than the decimal code.
        AssertEncoding(1099511627776.0, "03-0F-00-00-80-53", DoubleBits);
        AssertEncoding(1e-8, "03-07-3A-8C-30-E2-8E-79-45-3E", DoubleBits);
        AssertEncoding(Math.PI, "03-07-18-2D-44-54-FB-21-09-40", DoubleBits);
        AssertEncoding(double.MaxValue, "03-07-FF-FF-FF-FF-FF-FF-EF-7F", DoubleBits);
    }

    [Fact]
    public void Float_Encodings()
    {
        AssertEncoding(0f, "02", FloatBits);
        AssertEncoding(1f, "03-10", FloatBits);
        // The decimal form only has to be exact after rounding to float.
        AssertEncoding(0.1f, "03-11", FloatBits);
        AssertEncoding(16777215f, "03-F0-FF-FF-7F", FloatBits);
        AssertEncoding(16777216f, "03-0F-00-00-80-4B", FloatBits);
        AssertEncoding(1f / 3, "03-0F-AB-AA-AA-3E", FloatBits);
        AssertEncoding(-0f, "03-0F-00-00-00-80", FloatBits);
        AssertEncoding(float.NaN, "03-0F-00-00-C0-FF", FloatBits);
        AssertEncoding(float.PositiveInfinity, "03-0F-00-00-80-7F", FloatBits);
    }

    [Fact]
    public void FloatingPoint_InvalidCodes_AreRejected()
    {
        // Scale index 7 with more bits set is neither a decimal form nor a raw marker.
        Assert.False(TryDecode("03-17", out double _));
        Assert.False(TryDecode("03-17", out float _));
        // Raw double can't be narrowed to float.
        Assert.False(TryDecode("03-07-18-2D-44-54-FB-21-09-40", out float _));
        // Raw float widens to double.
        Assert.True(TryDecode("03-0F-AB-AA-AA-3E", out double widened));
        Assert.Equal((double)(1f / 3), widened);
    }

    [Fact]
    public void Decimal_Encodings()
    {
        static object Bits(decimal value) => string.Join(",", decimal.GetBits(value));
        AssertEncoding(0m, "02", Bits);
        AssertEncoding(1m, "03-00-01", Bits);
        AssertEncoding(-1.5m, "03-41-0F", Bits);
        AssertEncoding(0.00m, "03-02-00", Bits);
        AssertEncoding(new decimal(0, 0, 0, true, 0), "03-40-00", Bits);
        AssertEncoding(new decimal(0, 0, 1, false, 0), "03-20-00-01", Bits);
        AssertEncoding(decimal.MaxValue, "03-20-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-0F", Bits);
        AssertEncoding(decimal.MinValue, "03-60-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-FF-0F", Bits);
        AssertEncoding(0.0000000000000000000000000001m, "03-1C-01", Bits);
    }

    [Fact]
    public void Decimal_InvalidData_IsRejected()
    {
        Assert.False(TryDecode("03-1D-01", out decimal _));                   // scale 29
        Assert.False(TryDecode("03-80-01", out decimal _));                   // undefined header bit
        Assert.False(TryDecode("03-20-00-80-80-80-80-10", out decimal _));    // high part > uint.MaxValue
        Assert.False(TryDecode("03-20-00", out decimal _));                   // high part missing
    }

    [Fact]
    public void DateTime_Encodings()
    {
        static object Identity(DateTime value) => (value.Ticks, value.Kind);
        AssertEncoding(default(DateTime), "02", Identity);
        AssertEncoding(new DateTime(2020, 1, 1), "03-0C-00", Identity);
        AssertEncoding(new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc), "03-0D-01", Identity);
        AssertEncoding(new DateTime(2020, 1, 2, 0, 0, 1, DateTimeKind.Utc), "03-49-81-51-01", Identity);
        AssertEncoding(new DateTime(2020, 1, 1, 0, 0, 0, 150, DateTimeKind.Local), "03-06-96", Identity);
        AssertEncoding(new DateTime(2020, 1, 1).AddTicks(1), "03-00-01", Identity);
        AssertEncoding(new DateTime(2019, 12, 31, 0, 0, 0, DateTimeKind.Local), "03-1E-01", Identity);
        AssertEncoding(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), "03-5D-90-40-0B", Identity);
        AssertEncoding(DateTime.MaxValue, "03-E0-FF-3F-BB-68-28-9A-F2-22", Identity);
        AssertEncoding<DateTime?>(default(DateTime), "03-5C-90-40-0B", v => Identity(v.Value));
    }

    [Fact]
    public void DateTime_InvalidData_IsRejected()
    {
        Assert.False(TryDecode("03-0F-00", out DateTime _));                     // kind 3
        Assert.False(TryDecode("03-4C-FF-FF-FF", out DateTime _));               // after DateTime.MaxValue
        Assert.False(TryDecode("03-5C-91-40-0B", out DateTime _));               // before DateTime.MinValue
        Assert.False(TryDecode("03-EC-FF-FF-FF-FF-FF-FF-FF-FF", out DateTime _)); // ticks overflow
        Assert.True(TryDecode("03-5C-90-40-0B", out DateTime min));
        Assert.Equal(DateTime.MinValue, min);
    }

    [Fact]
    public void TimeSpan_Encodings()
    {
        AssertEncoding(TimeSpan.Zero, "02");
        AssertEncoding(TimeSpan.FromTicks(1), "03-00-01");
        AssertEncoding(TimeSpan.FromMilliseconds(150), "03-04-96");
        AssertEncoding(TimeSpan.FromMinutes(-5), "03-38-2C-01");
        AssertEncoding(TimeSpan.FromDays(3), "03-0C-03");
        AssertEncoding(TimeSpan.MaxValue, "03-E0-FF-FF-FF-FF-FF-FF-FF-7F");
        AssertEncoding(TimeSpan.MinValue, "03-F0-00-00-00-00-00-00-00-80");
    }

    [Fact]
    public void TimeSpan_InvalidData_IsRejected()
    {
        Assert.False(TryDecode("03-0D-01", out TimeSpan _));                      // kind must be 0
        Assert.False(TryDecode("03-E0-00-00-00-00-00-00-00-80", out TimeSpan _)); // 2^63 positive
        Assert.False(TryDecode("03-F0-01-00-00-00-00-00-00-80", out TimeSpan _)); // below long.MinValue
        Assert.False(TryDecode("03-E4-FF-FF-FF-FF-FF-FF-FF-0F", out TimeSpan _)); // milliseconds overflow
    }

    [Fact]
    public void DateTimeOffset_Encodings()
    {
        static object Identity(DateTimeOffset value) => (value.Ticks, value.Offset);
        AssertEncoding(default(DateTimeOffset), "02", Identity);
        AssertEncoding(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), "03-0C-00-00", Identity);
        AssertEncoding(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromHours(1)), "03-38-10-0E-78", Identity);
        AssertEncoding(new DateTimeOffset(2020, 1, 1, 14, 0, 0, TimeSpan.FromHours(14)), "03-0C-00-90-0D", Identity);
        AssertEncoding(new DateTimeOffset(2019, 12, 31, 10, 0, 0, TimeSpan.FromHours(-14)), "03-0C-00-8F-0D", Identity);
    }

    [Fact]
    public void DateTimeOffset_InvalidData_IsRejected()
    {
        Assert.False(TryDecode("03-0D-00-00", out DateTimeOffset _));      // kind must be 0
        Assert.False(TryDecode("03-0C-00-92-0D", out DateTimeOffset _));   // offset 14:01
        Assert.False(TryDecode("03-0C-00-91-0D", out DateTimeOffset _));   // offset -14:01
        Assert.False(TryDecode("03-5C-90-40-0B-01", out DateTimeOffset _)); // local time before DateTime.MinValue
        Assert.False(TryDecode("03-0C-00", out DateTimeOffset _));         // offset missing
        Assert.True(TryDecode("03-5C-90-40-0B-02", out DateTimeOffset min));
        Assert.Equal(new DateTimeOffset(DateTime.MinValue.AddMinutes(1), TimeSpan.FromMinutes(1)), min);
    }

    [Fact]
    public void Guid_IsStoredInToByteArrayOrder()
    {
        AssertEncoding(Guid.Empty, "02");
        AssertEncoding(new Guid("00112233-4455-6677-8899-aabbccddeeff"), "03-33-22-11-00-55-44-77-66-88-99-AA-BB-CC-DD-EE-FF");
    }

    [Fact]
    public void StringsAndByteArrays_AreLengthPrefixed()
    {
        AssertEncoding<string>(null, "02");
        AssertEncoding("", "03-00");
        AssertEncoding("abc", "03-03-61-62-63");
        AssertEncoding("€", "03-03-E2-82-AC");
        AssertEncoding("😀", "03-04-F0-9F-98-80");
        AssertEncoding<byte[]>(null, "02");
        AssertEncoding(new byte[0], "03-00");
        AssertEncoding(new byte[] { 0, 255 }, "03-02-00-FF", v => BitConverter.ToString(v));
    }

    [Fact]
    public void StringAndByteArray_LengthBeyondData_IsRejected()
    {
        Assert.False(TryDecode("03-04-61-62-63", out string _));
        Assert.False(TryDecode("03-04-61-62-63", out byte[] _));
        Assert.False(TryDecode("03-FF-FF-FF-FF-FF-FF-FF-FF-FF-61", out string _));
        Assert.False(TryDecode("03-80", out byte[] _));
    }

#if NET && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
    [Fact]
    public void DateOnly_IsZigZagDaysRelativeTo2020()
    {
        AssertEncoding(default(DateOnly), "02");
        AssertEncoding(new DateOnly(2020, 1, 1), "03-00");
        AssertEncoding(new DateOnly(2020, 1, 2), "03-02");
        AssertEncoding(new DateOnly(2019, 12, 31), "03-01");
        AssertEncoding(DateOnly.MaxValue, "03-94-E5-E3-02");
        AssertEncoding<DateOnly?>(DateOnly.MinValue, "03-9F-82-5A");

        Assert.False(TryDecode("03-80-9B-EE-02", out DateOnly _));       // after DateOnly.MaxValue
        Assert.False(TryDecode("03-A1-82-5A", out DateOnly _));          // before DateOnly.MinValue
        Assert.False(TryDecode("03-80-80-80-80-10", out DateOnly _));    // code beyond uint
    }

    [Fact]
    public void TimeOnly_UsesTheTickFormat()
    {
        AssertEncoding(TimeOnly.MinValue, "02");
        AssertEncoding(new TimeOnly(12, 30), "03-28-C8-AF");
        AssertEncoding(new TimeOnly(0, 0, 0, 150), "03-04-96");

        Assert.False(TryDecode("03-1C-01", out TimeOnly _));             // negative
        Assert.False(TryDecode("03-0C-01", out TimeOnly _));             // 24:00
        Assert.False(TryDecode("03-0D-01", out TimeOnly _));             // kind must be 0
    }
#endif
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Collections;
using FeatureLoom.Serialization;
using Xunit;

namespace FeatureLoom.Tests.Serialization;

public class SelectiveSerializerTests
{
    private class Box<V>
    {
        public V Value;
    }

    private enum Color { None, Red, Green, Negative = -5 }
    private enum ByteEnum : byte { None, High = 200 }
    private enum ULongEnum : ulong { None, Max = ulong.MaxValue }

    public class Nested
    {
        public string Name { get; set; }
        public List<int> Numbers { get; set; }
    }

    public struct Point
    {
        public int X;
        public int Y;
    }

    private static SelectiveSerializer<Box<V>> CreateBoxSerializer<V>() =>
        new SelectiveSerializer<Box<V>>(() => new Box<V>()).Member(1, b => b.Value, (b, v) => b.Value = v);

    /// <summary>Round trip of a single member. The size includes one byte for the header.</summary>
    private static void AssertRoundTrip<V>(V value, int expectedSize, Func<V, object> identity = null)
    {
        var serializer = CreateBoxSerializer<V>();
        byte[] data = serializer.Serialize(new Box<V> { Value = value });
        Assert.True(serializer.TryDeserialize(data, out var restored));
        if (identity == null) Assert.Equal(value, restored.Value);
        else Assert.Equal(identity(value), identity(restored.Value));
        Assert.Equal(expectedSize, data.Length);

        // Every truncation must be detected.
        for (int length = 0; length < data.Length; length++) Assert.False(serializer.TryDeserialize(new ByteSegment(data, 0, length), out _));
        Assert.False(serializer.TryDeserialize(data.Concat(new byte[] { 0 }).ToArray(), out _));

        // Position within a larger array must not matter.
        var shifted = new byte[] { 0xFF, 0xFF }.Concat(data).Concat(new byte[] { 0xFF }).ToArray();
        Assert.True(serializer.TryDeserialize(new ByteSegment(shifted, 2, data.Length), out restored));
        if (identity == null) Assert.Equal(value, restored.Value);
        else Assert.Equal(identity(value), identity(restored.Value));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(-1, 2)]
    [InlineData(63, 2)]
    [InlineData(-64, 2)]
    [InlineData(64, 3)]
    [InlineData(8191, 3)]
    [InlineData(8192, 4)]
    [InlineData(int.MaxValue, 6)]
    [InlineData(int.MinValue, 6)]
    public void Int_RoundTrip(int value, int size) => AssertRoundTrip(value, size);

    [Theory]
    [InlineData(0L, 1)]
    [InlineData(1L << 54, 9)]
    [InlineData(1L << 55, 10)]
    [InlineData(long.MaxValue, 10)]
    [InlineData(long.MinValue, 10)]
    public void Long_RoundTrip(long value, int size) => AssertRoundTrip(value, size);

    [Fact]
    public void OtherIntegers_RoundTrip()
    {
        AssertRoundTrip<byte>(0, 1);
        AssertRoundTrip<byte>(255, 2);
        AssertRoundTrip<sbyte>(sbyte.MinValue, 3);
        AssertRoundTrip<sbyte>(sbyte.MaxValue, 3);
        AssertRoundTrip<short>(short.MinValue, 4);
        AssertRoundTrip<short>(short.MaxValue, 4);
        AssertRoundTrip<ushort>(127, 2);
        AssertRoundTrip<ushort>(ushort.MaxValue, 4);
        AssertRoundTrip<uint>(uint.MaxValue, 6);
        AssertRoundTrip<ulong>((1UL << 56) - 1, 9);
        AssertRoundTrip<ulong>(1UL << 56, 10);
        AssertRoundTrip<ulong>(ulong.MaxValue, 10);
        AssertRoundTrip('A', 2);
        AssertRoundTrip(char.MaxValue, 4);
    }

    [Fact]
    public void Bool_NeedsNoData()
    {
        AssertRoundTrip(false, 1);
        AssertRoundTrip(true, 1);
        AssertRoundTrip<bool?>(null, 1);
        AssertRoundTrip<bool?>(false, 2);
        AssertRoundTrip<bool?>(true, 2);
    }

    [Fact]
    public void Enum_RoundTrip()
    {
        AssertRoundTrip(Color.None, 1);
        AssertRoundTrip(Color.Green, 2);
        AssertRoundTrip(Color.Negative, 2);
        AssertRoundTrip((Color)int.MinValue, 6);
        AssertRoundTrip(ByteEnum.High, 3);
        AssertRoundTrip(ULongEnum.Max, 10);
        AssertRoundTrip<Color?>(null, 1);
        AssertRoundTrip<Color?>(Color.None, 2);
        AssertRoundTrip<Color?>(Color.Green, 2);
    }

    // Raw forms: 1 (header) + 1 (code) + 8 or 4 bytes.
    [Theory]
    [InlineData(0.0, 1)]
    [InlineData(-0.0, 6)]
    [InlineData(1.0, 2)]
    [InlineData(-3.0, 2)]
    [InlineData(21.5, 3)]
    [InlineData(21.53, 4)]
    [InlineData(-0.001, 2)]
    [InlineData(0.1, 2)]
    [InlineData(1234.5678, 5)]
    [InlineData(48.1234567, 6)]
    [InlineData(1e15, 9)]
    [InlineData(1099511627776.0, 6)]
    [InlineData(4503599627370495.5, 10)]
    [InlineData(4503599627370497.0, 10)]
    [InlineData(1e300, 10)]
    [InlineData(0.10000000149011612, 6)]
    [InlineData(1.0 / 3, 10)]
    [InlineData(Math.PI, 10)]
    [InlineData(double.Epsilon, 10)]
    [InlineData(double.MaxValue, 10)]
    [InlineData(double.MinValue, 10)]
    [InlineData(double.NaN, 6)]
    [InlineData(double.PositiveInfinity, 6)]
    [InlineData(double.NegativeInfinity, 6)]
    public void Double_RoundTripsExactly(double value, int size) => AssertRoundTrip(value, size, v => BitConverter.DoubleToInt64Bits(v));

    [Theory]
    [InlineData(0f, 1)]
    [InlineData(-0f, 6)]
    [InlineData(1f, 2)]
    [InlineData(21.53f, 4)]
    [InlineData(-0.1f, 2)]
    [InlineData(16777215f, 5)]
    [InlineData(16777216f, 6)]
    [InlineData(1f / 3, 6)]
    [InlineData(float.Epsilon, 6)]
    [InlineData(float.MaxValue, 6)]
    [InlineData(float.NaN, 6)]
    [InlineData(float.NegativeInfinity, 6)]
    public void Float_RoundTripsExactly(float value, int size) => AssertRoundTrip(value, size, v => BitConverter.ToInt32(BitConverter.GetBytes(v), 0));

    [Fact]
    public void FloatingPoint_RandomValues_RoundTripExactly()
    {
        var random = new Random(42);
        var doubles = CreateBoxSerializer<double>();
        var floats = CreateBoxSerializer<float>();
        var bytes = new byte[8];
        for (int i = 0; i < 200_000; i++)
        {
            random.NextBytes(bytes);
            double value = (i % 3) switch
            {
                0 => BitConverter.ToDouble(bytes, 0),
                1 => Math.Round((random.NextDouble() - 0.5) * Math.Pow(10, random.Next(12)), random.Next(9)),
                _ => (random.NextDouble() - 0.5) * 1000
            };
            byte[] data = doubles.Serialize(new Box<double> { Value = value });
            Assert.True(data.Length <= 10);
            Assert.True(doubles.TryDeserialize(data, out var restored));
            Assert.Equal(BitConverter.DoubleToInt64Bits(value), BitConverter.DoubleToInt64Bits(restored.Value));

            float single = i % 3 == 0 ? BitConverter.ToSingle(bytes, 0) : (float)value;
            data = floats.Serialize(new Box<float> { Value = single });
            Assert.True(data.Length <= 6);
            Assert.True(floats.TryDeserialize(data, out var restoredFloat));
            Assert.Equal(BitConverter.GetBytes(single), BitConverter.GetBytes(restoredFloat.Value));
        }
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("0.00", 3)]
    [InlineData("1", 3)]
    [InlineData("1.10", 3)]
    [InlineData("-19.99", 4)]
    [InlineData("18446744073709551615", 11)]
    [InlineData("18446744073709551616", 12)]
    [InlineData("79228162514264337593543950335", 16)]
    [InlineData("-79228162514264337593543950335", 16)]
    [InlineData("0.0000000000000000000000000001", 3)]
    public void Decimal_KeepsValueAndScale(string text, int size)
    {
        decimal value = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        int expected = text == "18446744073709551616" ? 4 : size; // Low part is zero.
        AssertRoundTrip(value, expected, v => string.Join(",", decimal.GetBits(v)));
    }

    [Fact]
    public void DateTime_KeepsTicksAndKind()
    {
        var day = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc);
        AssertRoundTrip(default(DateTime), 1, Identity);
        AssertRoundTrip(new DateTime(2020, 1, 1), 3, Identity);
        AssertRoundTrip(day, 4, Identity);
        AssertRoundTrip(day.AddSeconds(3601), 6, Identity);
        AssertRoundTrip(day.AddMilliseconds(3601), 7, Identity);
        AssertRoundTrip(day.AddTicks(3601), 9, Identity);
        AssertRoundTrip(DateTime.SpecifyKind(day, DateTimeKind.Local), 4, Identity);
        AssertRoundTrip(DateTime.SpecifyKind(day, DateTimeKind.Unspecified), 4, Identity);
        AssertRoundTrip(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), 5, Identity);
        AssertRoundTrip(DateTime.MaxValue, 10, Identity);
        AssertRoundTrip(new DateTime(1969, 7, 20, 20, 17, 40), 6, Identity);
        AssertRoundTrip<DateTime?>(null, 1);
        AssertRoundTrip<DateTime?>(default(DateTime), 5);

        static object Identity(DateTime value) => (value.Ticks, value.Kind);
    }

    [Fact]
    public void DateTimeOffset_KeepsTimeAndOffset()
    {
        var day = new DateTime(2026, 12, 28);
        AssertRoundTrip(default(DateTimeOffset), 1, Identity);
        AssertRoundTrip(new DateTimeOffset(day, TimeSpan.Zero), 5, Identity);
        AssertRoundTrip(new DateTimeOffset(day, TimeSpan.FromHours(1)), 7, Identity);
        AssertRoundTrip(new DateTimeOffset(day, TimeSpan.FromHours(14)), 8, Identity);
        AssertRoundTrip(new DateTimeOffset(day, TimeSpan.FromHours(-14)), 8, Identity);
        AssertRoundTrip(new DateTimeOffset(day, new TimeSpan(5, 45, 0)), 8, Identity);
        AssertRoundTrip(DateTimeOffset.MaxValue, 11, Identity);

        static object Identity(DateTimeOffset value) => (value.Ticks, value.Offset);
    }

    [Fact]
    public void TimeSpan_RoundTrip()
    {
        AssertRoundTrip(TimeSpan.Zero, 1);
        AssertRoundTrip(TimeSpan.FromMilliseconds(150), 3);
        AssertRoundTrip(TimeSpan.FromMinutes(-5), 4);
        AssertRoundTrip(TimeSpan.FromDays(3), 3);
        AssertRoundTrip(TimeSpan.FromTicks(1), 3);
        AssertRoundTrip(TimeSpan.MinValue, 10);
        AssertRoundTrip(TimeSpan.MaxValue, 10);
    }

#if NET && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
    [Fact]
    public void DateOnlyAndTimeOnly_RoundTrip()
    {
        AssertRoundTrip(default(DateOnly), 1);
        AssertRoundTrip(new DateOnly(2026, 12, 28), 3);
        AssertRoundTrip(DateOnly.MaxValue, 5);
        AssertRoundTrip<DateOnly?>(DateOnly.MinValue, 4);
        AssertRoundTrip(TimeOnly.MinValue, 1);
        AssertRoundTrip(new TimeOnly(12, 30), 4);
        AssertRoundTrip(TimeOnly.MaxValue, 7);
    }
#elif NET
    [Fact]
    public void DateOnlyAndTimeOnly_AreRejectedByNetStandardBuild()
    {
        Assert.Throws<NotSupportedException>(() => CreateBoxSerializer<DateOnly>());
        Assert.Throws<NotSupportedException>(() => CreateBoxSerializer<TimeOnly?>());
    }
#endif

    [Fact]
    public void Guid_RoundTrip()
    {
        AssertRoundTrip(Guid.Empty, 1);
        var guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        AssertRoundTrip(guid, 17);
        Assert.Equal(guid.ToByteArray(), CreateBoxSerializer<Guid>().Serialize(new Box<Guid> { Value = guid }).Skip(1));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 2)]
    [InlineData("abc", 5)]
    [InlineData("äöü€", 11)]
    [InlineData("😀", 6)]
    public void String_RoundTrip(string value, int size) => AssertRoundTrip(value, size);

    [Theory]
    [InlineData(42)]
    [InlineData(43)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(5000)]
    public void String_Lengths_RoundTrip(int length)
    {
        AssertRoundTrip(new string('x', length), 1 + (length < 128 ? 1 : 2) + length);
        var serializer = CreateBoxSerializer<string>();
        string wide = new string('€', length);
        Assert.True(serializer.TryDeserialize(serializer.Serialize(new Box<string> { Value = wide }), out var restored));
        Assert.Equal(wide, restored.Value);
    }

    [Fact]
    public void ByteArray_RoundTrip_IsACopy()
    {
        AssertRoundTrip<byte[]>(null, 1);
        AssertRoundTrip(new byte[0], 2);
        AssertRoundTrip(new byte[] { 1, 2, 3 }, 5);

        var serializer = CreateBoxSerializer<byte[]>();
        byte[] data = serializer.Serialize(new Box<byte[]> { Value = new byte[] { 1, 2, 3 } });
        Assert.True(serializer.TryDeserialize(data, out var restored));
        data[2] = 99;
        Assert.Equal(new byte[] { 1, 2, 3 }, restored.Value);
    }

    [Fact]
    public void HugeValue_RoundTrip()
    {
        var value = Enumerable.Range(0, 3_000_000).Select(i => (byte)i).ToArray();
        var serializer = CreateBoxSerializer<byte[]>();
        for (int i = 0; i < 2; i++)
        {
            Assert.True(serializer.TryDeserialize(serializer.Serialize(new Box<byte[]> { Value = value }), out var restored));
            Assert.Equal(value, restored.Value);
        }
    }

    [Fact]
    public void UnsupportedTypes_AreStoredAsJson()
    {
        var serializer = new SelectiveSerializer<(int Id, Nested Nested, List<string> Tags, Point Point, Point? Optional, Dictionary<string, int> Map)>()
            .Member(1, t => t.Id, (ref (int Id, Nested, List<string>, Point, Point?, Dictionary<string, int>) t, int v) => t.Id = v)
            .Member(2, t => t.Nested, (ref (int, Nested Nested, List<string>, Point, Point?, Dictionary<string, int>) t, Nested v) => t.Nested = v)
            .Member(3, t => t.Tags, (ref (int, Nested, List<string> Tags, Point, Point?, Dictionary<string, int>) t, List<string> v) => t.Tags = v)
            .Member(4, t => t.Point, (ref (int, Nested, List<string>, Point Point, Point?, Dictionary<string, int>) t, Point v) => t.Point = v)
            .Member(5, t => t.Optional, (ref (int, Nested, List<string>, Point, Point? Optional, Dictionary<string, int>) t, Point? v) => t.Optional = v)
            .Member(6, t => t.Map, (ref (int, Nested, List<string>, Point, Point?, Dictionary<string, int> Map) t, Dictionary<string, int> v) => t.Map = v);

        var item = (Id: 7, Nested: new Nested { Name = "n", Numbers = new List<int> { 1, 2 } }, Tags: new List<string> { "a", "b" },
            Point: new Point { X = 1, Y = 2 }, Optional: (Point?)new Point(), Map: new Dictionary<string, int> { ["k"] = 5 });
        byte[] data = serializer.Serialize(item);
        Assert.Contains("[\"a\",\"b\"]", System.Text.Encoding.UTF8.GetString(data));
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(7, restored.Id);
        Assert.Equal("n", restored.Nested.Name);
        Assert.Equal(new[] { 1, 2 }, restored.Nested.Numbers);
        Assert.Equal(item.Tags, restored.Tags);
        Assert.Equal(item.Point, restored.Point);
        Assert.Equal(item.Optional, restored.Optional);
        Assert.Equal(item.Map, restored.Map);
        for (int length = 0; length < data.Length; length++) Assert.False(serializer.TryDeserialize(new ByteSegment(data, 0, length), out _));

        // null isn't stored at all.
        data = serializer.Serialize(default);
        Assert.True(serializer.TryDeserialize(data, out restored));
        Assert.Null(restored.Nested);
        Assert.Null(restored.Tags);
        Assert.Null(restored.Optional);
    }

    [Fact]
    public void InvalidJson_ReturnsFalse()
    {
        var serializer = CreateBoxSerializer<List<int>>();
        byte[] data = serializer.Serialize(new Box<List<int>> { Value = new List<int> { 1, 2 } });
        data[2] = (byte)'x';
        Assert.False(serializer.TryDeserialize(data, out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void JsonSettings_AreUsed()
    {
        var serializer = new SelectiveSerializer<Box<Nested>>(() => new Box<Nested>(), new JsonSerializer.Settings { formatting = JsonSerializer.JsonFormatting.Indented })
            .Member(1, b => b.Value, (b, v) => b.Value = v);
        byte[] data = serializer.Serialize(new Box<Nested> { Value = new Nested { Name = "n" } });
        Assert.Contains((byte)'\n', data);
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal("n", restored.Value.Name);
    }

    private class Sample
    {
        public int A = -1;
        public string B = "factory";
        public double C = -1;
        public string Undeclared = "factory";
    }

    private static SelectiveSerializer<Sample> CreateSampleSerializer() => new SelectiveSerializer<Sample>(() => new Sample())
        .Member(1, s => s.A, (s, v) => s.A = v)
        .Member(2, s => s.B, (s, v) => s.B = v);

    [Fact]
    public void DefaultValues_OverwriteFactoryValues_UndeclaredMembersKeepThem()
    {
        var serializer = CreateSampleSerializer();
        byte[] data = serializer.Serialize(new Sample { A = 0, B = null, C = 5, Undeclared = "x" });
        Assert.Single(data);
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(0, restored.A);
        Assert.Null(restored.B);
        Assert.Equal(-1, restored.C);
        Assert.Equal("factory", restored.Undeclared);
    }

    [Fact]
    public void AddedMember_OldAndNewDataAreReadable()
    {
        var oldSerializer = CreateSampleSerializer();
        var newSerializer = CreateSampleSerializer().Member(3, s => s.C, (s, v) => s.C = v);

        Assert.True(newSerializer.TryDeserialize(oldSerializer.Serialize(new Sample { A = 5, B = "b" }), out var restored));
        Assert.Equal(5, restored.A);
        Assert.Equal("b", restored.B);
        Assert.Equal(-1, restored.C);

        foreach (double c in new[] { 0, 2.5 })
        {
            byte[] data = newSerializer.Serialize(new Sample { A = 5, B = "b", C = c });
            Assert.True(newSerializer.TryDeserialize(data, out restored));
            Assert.Equal(c, restored.C);
            Assert.True(oldSerializer.TryDeserialize(data, out restored));
            Assert.Equal(5, restored.A);
            Assert.Equal("b", restored.B);
            Assert.Equal(-1, restored.C);
        }
    }

    [Fact]
    public void RemovedMember_OldDataStaysReadable()
    {
        byte[] oldData = CreateSampleSerializer().Serialize(new Sample { A = 5, B = "b" });
        var newSerializer = new SelectiveSerializer<Sample>(() => new Sample()).Removed<int>(1).Member(2, s => s.B, (s, v) => s.B = v);
        Assert.True(newSerializer.TryDeserialize(oldData, out var restored));
        Assert.Equal(-1, restored.A);
        Assert.Equal("b", restored.B);

        byte[] newData = newSerializer.Serialize(new Sample { A = 5, B = "b" });
        Assert.Equal(3, newData.Length);
        Assert.True(CreateSampleSerializer().TryDeserialize(newData, out restored));
        Assert.Equal(0, restored.A);
        Assert.Equal("b", restored.B);
    }

    [Fact]
    public void WidenedTypes_AreCompatible_NarrowingIsDetected()
    {
        byte[] data = CreateBoxSerializer<short>().Serialize(new Box<short> { Value = -300 });
        Assert.True(CreateBoxSerializer<long>().TryDeserialize(data, out var asLong));
        Assert.Equal(-300, asLong.Value);
        Assert.True(CreateBoxSerializer<int?>().TryDeserialize(data, out var asNullable));
        Assert.Equal(-300, asNullable.Value);
        Assert.False(CreateBoxSerializer<sbyte>().TryDeserialize(data, out _));

        data = CreateBoxSerializer<ulong>().Serialize(new Box<ulong> { Value = 1UL << 40 });
        Assert.False(CreateBoxSerializer<uint>().TryDeserialize(data, out _));

        data = CreateBoxSerializer<float>().Serialize(new Box<float> { Value = 1f / 3 });
        Assert.True(CreateBoxSerializer<double>().TryDeserialize(data, out var asDouble));
        Assert.Equal(1f / 3, asDouble.Value);
        data = CreateBoxSerializer<double>().Serialize(new Box<double> { Value = 1.0 / 3 });
        Assert.False(CreateBoxSerializer<float>().TryDeserialize(data, out _));
    }

    [Theory]
    [InlineData(6, 1)]
    [InlineData(7, 2)]
    [InlineData(13, 2)]
    [InlineData(14, 3)]
    [InlineData(55, 8)]
    [InlineData(56, 9)]
    [InlineData(62, 9)]
    public void ManyMembers_HeaderSizeAndRoundTrip(int count, int headerSize)
    {
        var serializer = new SelectiveSerializer<int[]>(() => new int[count]);
        for (int i = 0; i < count; i++)
        {
            int index = i;
            serializer.Member(i + 1, a => a[index], (a, v) => a[index] = v);
        }
        Assert.Equal(headerSize, serializer.Serialize(new int[count]).Length);

        foreach (int step in new[] { 1, 2, 5, count })
        {
            var item = Enumerable.Range(1, count).Select(i => i % step == 0 ? i : 0).ToArray();
            byte[] data = serializer.Serialize(item);
            Assert.Equal(headerSize + item.Count(v => v != 0), data.Length);
            Assert.True(serializer.TryDeserialize(data, out var restored));
            Assert.Equal(item, restored);
        }
    }

    [Fact]
    public void InvalidDeclarations_Throw()
    {
        var serializer = CreateSampleSerializer();
        Assert.Throws<ArgumentException>(() => serializer.Member(2, s => s.C, (s, v) => s.C = v));
        Assert.Throws<ArgumentException>(() => serializer.Member(4, s => s.C, (s, v) => s.C = v));
        Assert.Throws<ArgumentException>(() => serializer.Removed<int>(1));
        Assert.Throws<ArgumentNullException>(() => serializer.Member(3, (Func<Sample, int>)null, (s, v) => { }));
        Assert.Throws<ArgumentNullException>(() => serializer.Member(3, s => s.C, (Action<Sample, double>)null));
        Assert.Throws<ArgumentNullException>(() => new SelectiveSerializer<Sample>());
        // The setter would change a copy of the struct.
        Assert.Throws<ArgumentException>(() => new SelectiveSerializer<Point>().Member(1, p => p.X, (p, v) => p.X = v));
        Assert.Throws<InvalidOperationException>(() => new SelectiveSerializer<Point>().Serialize(new Point()));

        for (int i = 3; i <= SelectiveSerializer<Sample>.MaxMemberCount; i++) serializer.Removed<int>(i);
        Assert.Throws<ArgumentException>(() => serializer.Removed<int>(SelectiveSerializer<Sample>.MaxMemberCount + 1));
    }

    [Fact]
    public void NullItem_RoundTrip()
    {
        var serializer = CreateSampleSerializer();
        byte[] data = serializer.Serialize(null);
        Assert.Equal(new byte[] { 0 }, data);
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Null(restored);

        var pointSerializer = new SelectiveSerializer<Point>().Member(1, p => p.X, (ref Point p, int v) => p.X = v);
        Assert.False(pointSerializer.TryDeserialize(data, out _));
        Assert.False(pointSerializer.TryDeserialize(default(ByteSegment), out _));
    }

    [Fact]
    public void RandomData_NeverThrows()
    {
        var serializer = new SelectiveSerializer<object[]>(() => new object[12])
            .Member(1, a => (int)a[0], (a, v) => a[0] = v)
            .Member(2, a => (decimal)a[1], (a, v) => a[1] = v)
            .Member(3, a => (DateTime)a[2], (a, v) => a[2] = v)
            .Member(4, a => (DateTimeOffset)a[3], (a, v) => a[3] = v)
            .Member(5, a => (TimeSpan)a[4], (a, v) => a[4] = v)
            .Member(6, a => (double)a[5], (a, v) => a[5] = v)
            .Member(7, a => (float)a[6], (a, v) => a[6] = v)
            .Member(8, a => (string)a[7], (a, v) => a[7] = v)
            .Member(9, a => (byte[])a[8], (a, v) => a[8] = v)
            .Member(10, a => (bool?)a[9], (a, v) => a[9] = v)
            .Member(11, a => (Guid)a[10], (a, v) => a[10] = v)
            .Member(12, a => (ByteEnum)a[11], (a, v) => a[11] = v);
        var random = new Random(1);
        int valid = 0;
        for (int i = 0; i < 200_000; i++)
        {
            var data = new byte[random.Next(40)];
            random.NextBytes(data);
            // Mostly small bytes, so more inputs get past the first members.
            if (i % 2 == 0) for (int n = 2; n < data.Length; n++) data[n] &= 0x0F;
            if (serializer.TryDeserialize(data, out _)) valid++;
        }
        Assert.True(valid > 0);
    }

    [Fact]
    public void NestedSerializationInGetter_DoesNotDisturbTheOuterOne()
    {
        var inner = CreateSampleSerializer();
        var outer = new SelectiveSerializer<Box<Sample>>(() => new Box<Sample>())
            .Member(1, b => b.Value.A, (b, v) => b.Value = new Sample { A = v })
            .Member(2, b => inner.Serialize(b.Value), (b, v) => { Assert.True(inner.TryDeserialize(v, out var s)); b.Value = s; });
        byte[] data = outer.Serialize(new Box<Sample> { Value = new Sample { A = 5, B = "inner" } });
        Assert.True(outer.TryDeserialize(data, out var restored));
        Assert.Equal(5, restored.Value.A);
        Assert.Equal("inner", restored.Value.B);
    }

    [Fact]
    public void ConcurrentUse_IsThreadSafe()
    {
        var serializer = new SelectiveSerializer<Nested>(() => new Nested())
            .Member(1, n => n.Name, (n, v) => n.Name = v)
            .Member(2, n => n.Numbers, (n, v) => n.Numbers = v);
        Parallel.For(0, 5000, i =>
        {
            byte[] data = serializer.Serialize(new Nested { Name = "name" + i, Numbers = new List<int> { i, i + 1 } });
            Assert.True(serializer.TryDeserialize(data, out var restored));
            Assert.Equal("name" + i, restored.Name);
            Assert.Equal(new[] { i, i + 1 }, restored.Numbers);
        });
    }

    [Fact]
    public void Stream_AppendsToExistingContent()
    {
        var serializer = CreateSampleSerializer();
        var item = new Sample { A = 5, B = "b" };
        var stream = new MemoryStream();
        stream.WriteByte(99);
        serializer.Serialize(stream, item);
        Assert.Equal(new byte[] { 99 }.Concat(serializer.Serialize(item)), stream.ToArray());
    }

    // The format is persisted: this test must never need a change.
    [Fact]
    public void Format_IsStable()
    {
        var serializer = new SelectiveSerializer<object[]>(() => new object[8])
            .Member(1, a => (int)a[0], (a, v) => a[0] = v)
            .Member(2, a => (bool)a[1], (a, v) => a[1] = v)
            .Member(3, a => (double)a[2], (a, v) => a[2] = v)
            .Member(4, a => (string)a[3], (a, v) => a[3] = v)
            .Member(5, a => (DateTime)a[4], (a, v) => a[4] = v)
            .Member(6, a => (decimal)a[5], (a, v) => a[5] = v)
            .Member(7, a => (long?)a[6], (a, v) => a[6] = v)
            .Member(8, a => (int[])a[7], (a, v) => a[7] = v);
        var item = new object[] { 300, true, 21.53, "hi", new DateTime(2020, 1, 2, 0, 0, 1, DateTimeKind.Utc), -1.5m, null, new[] { 1, 2 } };
        byte[] data = serializer.Serialize(item);
        Assert.Equal("BF-03-D8-04-92-8D-02-02-68-69-49-81-51-01-41-0F-05-5B-31-2C-32-5D", BitConverter.ToString(data));
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(item, restored);
    }
}

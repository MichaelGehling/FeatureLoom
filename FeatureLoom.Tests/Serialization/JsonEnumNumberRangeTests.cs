using System;
using System.Collections.Generic;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Covers numeric enum reading/writing (via EnumHelper) through JSON round trips of enums with every underlying type,
/// including min/max, values without a defined name and numbers outside the underlying range.
/// </summary>
public class JsonEnumNumberRangeTests
{
    public enum ByteEnum : byte { A = 1 }
    public enum SByteEnum : sbyte { A = 1 }
    public enum ShortEnum : short { A = 1 }
    public enum UShortEnum : ushort { A = 1 }
    public enum IntEnum { A = 1 }
    public enum UIntEnum : uint { A = 1 }
    public enum LongEnum : long { A = 1 }
    public enum ULongEnum : ulong { A = 1 }

    private static void AssertNumberRoundTrip<T>(T value, string expectedJson) where T : struct, Enum
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();
        string json = serializer.Serialize(value);
        Assert.Equal(expectedJson, json);
        Assert.True(new JsonDeserializer().TryDeserialize(json, out T copy), json);
        Assert.Equal(value, copy);

        Assert.True(new JsonDeserializer().TryDeserialize(json, out T? nullableCopy), json);
        Assert.Equal(value, nullableCopy);

        // As dictionary key the number is written as string.
        var dictionary = new Dictionary<T, int> { [value] = 1 };
        string dictionaryJson = serializer.Serialize(dictionary);
        Assert.Equal("{\"" + expectedJson + "\":1}", dictionaryJson);
        Assert.True(new JsonDeserializer().TryDeserialize(dictionaryJson, out Dictionary<T, int> dictionaryCopy), dictionaryJson);
        Assert.Equal(1, dictionaryCopy[value]);
    }

    private static void AssertRejected<T>(string json) where T : struct, Enum
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.False(new JsonDeserializer().TryDeserialize(json, out T _), json);
        Assert.False(new JsonDeserializer().TryDeserialize(json, out T? _), json);
    }

    [Fact]
    public void Byte_FullRange()
    {
        AssertNumberRoundTrip((ByteEnum)byte.MinValue, "0");
        AssertNumberRoundTrip((ByteEnum)byte.MaxValue, "255");
        AssertRejected<ByteEnum>("256");
        AssertRejected<ByteEnum>("-1");
    }

    [Fact]
    public void SByte_FullRange()
    {
        AssertNumberRoundTrip((SByteEnum)sbyte.MinValue, "-128");
        AssertNumberRoundTrip((SByteEnum)sbyte.MaxValue, "127");
        AssertRejected<SByteEnum>("128");
        AssertRejected<SByteEnum>("-129");
    }

    [Fact]
    public void Short_FullRange()
    {
        AssertNumberRoundTrip((ShortEnum)short.MinValue, "-32768");
        AssertNumberRoundTrip((ShortEnum)short.MaxValue, "32767");
        AssertRejected<ShortEnum>("32768");
        AssertRejected<ShortEnum>("-32769");
    }

    [Fact]
    public void UShort_FullRange()
    {
        AssertNumberRoundTrip((UShortEnum)ushort.MinValue, "0");
        AssertNumberRoundTrip((UShortEnum)ushort.MaxValue, "65535");
        AssertRejected<UShortEnum>("65536");
        AssertRejected<UShortEnum>("-1");
    }

    [Fact]
    public void Int_FullRange()
    {
        AssertNumberRoundTrip((IntEnum)int.MinValue, "-2147483648");
        AssertNumberRoundTrip((IntEnum)int.MaxValue, "2147483647");
        AssertRejected<IntEnum>("2147483648");
        AssertRejected<IntEnum>("-2147483649");
        // Must not wrap around to a valid value.
        AssertRejected<IntEnum>("4294967297");
        AssertRejected<ByteEnum>("4294967297");
    }

    [Fact]
    public void UInt_FullRange()
    {
        AssertNumberRoundTrip((UIntEnum)uint.MinValue, "0");
        AssertNumberRoundTrip((UIntEnum)uint.MaxValue, "4294967295");
        AssertRejected<UIntEnum>("4294967296");
        AssertRejected<UIntEnum>("-1");
    }

    [Fact]
    public void Long_FullRange()
    {
        AssertNumberRoundTrip((LongEnum)long.MinValue, "-9223372036854775808");
        AssertNumberRoundTrip((LongEnum)long.MaxValue, "9223372036854775807");
        AssertRejected<LongEnum>("9223372036854775808");
        AssertRejected<LongEnum>("-9223372036854775809");
    }

    [Fact]
    public void ULong_FullRange()
    {
        AssertNumberRoundTrip((ULongEnum)ulong.MinValue, "0");
        AssertNumberRoundTrip((ULongEnum)(1UL << 63), "9223372036854775808");
        AssertNumberRoundTrip((ULongEnum)ulong.MaxValue, "18446744073709551615");
        AssertRejected<ULongEnum>("18446744073709551616");
        AssertRejected<ULongEnum>("-1");
    }

    [Fact]
    public void NonIntegerNumbers_BehaveLikeForIntegerTargets()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var strict = new JsonDeserializer(settings => settings.strict = true);
        Assert.False(strict.TryDeserialize("1.5", out IntEnum _));
        Assert.False(strict.TryDeserialize("1.5", out LongEnum _));
        Assert.False(strict.TryDeserialize("1.5", out ULongEnum _));
        Assert.False(strict.TryDeserialize("1.5", out int _));

        // Non-strict integer reading drops the fraction, enums follow the same rule.
        var lenient = new JsonDeserializer();
        Assert.True(lenient.TryDeserialize("1.5", out int i));
        Assert.Equal(1, i);
        Assert.True(lenient.TryDeserialize("1.5", out IntEnum intEnum));
        Assert.Equal(IntEnum.A, intEnum);
        Assert.True(lenient.TryDeserialize("1.5", out LongEnum longEnum));
        Assert.Equal(LongEnum.A, longEnum);
        Assert.True(lenient.TryDeserialize("1.5", out ULongEnum ulongEnum));
        Assert.Equal(ULongEnum.A, ulongEnum);
    }

    [Fact]
    public void NullableEnum_ReadsNull()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer().TryDeserialize("null", out LongEnum? value));
        Assert.Null(value);
        Assert.Equal("null", new JsonSerializer().Serialize((ULongEnum?)null));
    }
}

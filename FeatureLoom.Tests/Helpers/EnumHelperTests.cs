using System;
using System.Text;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Helpers;

public class EnumHelperTests
{
    enum SequentialIntEnum { A = 0, B = 1, C = 2 }
    enum OffsetIntEnum { X = 10, Y = 11, Z = 12 }
    enum DuplicateEnum { A = 1, B = 2, C = 2, D = 3 }
    [Flags]
    enum FlagEnum { None = 0, A = 1, B = 2, C = 4, AB = A | B }
    enum ByteEnum : byte { A = 1, B = 2, C = 3 }
    enum ShortEnum : short { A = -1, B = 0, C = 1 }
    enum EmptyEnum { }

    [Fact]
    public void ToName_ReturnsCorrectName()
    {
        Assert.Equal("A", EnumHelper.ToName(SequentialIntEnum.A));
        Assert.Equal("Y", EnumHelper.ToName(OffsetIntEnum.Y));
        Assert.Equal("B", EnumHelper.ToName(DuplicateEnum.B));
        Assert.Equal("C", EnumHelper.ToName(ByteEnum.C));
        Assert.Equal("A", EnumHelper.ToName(ShortEnum.A));
    }

    [Fact]
    public void ToUtf8Name_ReturnsUtf8EncodedName()
    {
        Assert.Equal("A"u8.ToArray(), EnumHelper.ToUtf8Name(SequentialIntEnum.A));
        Assert.Equal("Y"u8.ToArray(), EnumHelper.ToUtf8Name(OffsetIntEnum.Y));
        Assert.Equal("B"u8.ToArray(), EnumHelper.ToUtf8Name(DuplicateEnum.B));
        Assert.Equal("C"u8.ToArray(), EnumHelper.ToUtf8Name(ByteEnum.C));
        Assert.Equal("A"u8.ToArray(), EnumHelper.ToUtf8Name(ShortEnum.A));
    }

    [Fact]
    public void ToUtf8Name_MatchesToName()
    {
        Assert.Equal(EnumHelper.ToName(FlagEnum.AB), Encoding.UTF8.GetString(EnumHelper.ToUtf8Name(FlagEnum.AB)));
        Assert.Equal(EnumHelper.ToName(ShortEnum.B), Encoding.UTF8.GetString(EnumHelper.ToUtf8Name(ShortEnum.B)));
    }

    [Fact]
    public void ToUtf8Name_ReturnsCachedInstance()
    {
        Assert.Same(EnumHelper.ToUtf8Name(OffsetIntEnum.Z), EnumHelper.ToUtf8Name(OffsetIntEnum.Z));
    }

    [Fact]
    public void ToInt_ReturnsUnderlyingValue()
    {
        Assert.Equal(0, EnumHelper.ToInt(SequentialIntEnum.A));
        Assert.Equal(11, EnumHelper.ToInt(OffsetIntEnum.Y));
        Assert.Equal(2, EnumHelper.ToInt(DuplicateEnum.C));
        Assert.Equal(3, EnumHelper.ToInt(ByteEnum.C));
        Assert.Equal(-1, EnumHelper.ToInt(ShortEnum.A));
    }

    [Fact]
    public void TryFromString_ParsesCorrectly()
    {
        Assert.True(EnumHelper.TryFromString("B", out SequentialIntEnum result));
        Assert.Equal(SequentialIntEnum.B, result);

        Assert.True(EnumHelper.TryFromString("c", out ByteEnum byteResult));
        Assert.Equal(ByteEnum.C, byteResult);

        Assert.False(EnumHelper.TryFromString("NotAValue", out OffsetIntEnum _));
    }

    [Fact]
    public void TryFromInt_ParsesCorrectly()
    {
        Assert.True(EnumHelper.TryFromInt(10, out OffsetIntEnum result));
        Assert.Equal(OffsetIntEnum.X, result);

        Assert.True(EnumHelper.TryFromInt(2, out DuplicateEnum dupResult));
        // Could be B or C, as both have value 2
        Assert.True(dupResult == DuplicateEnum.B || dupResult == DuplicateEnum.C);

        Assert.False(EnumHelper.TryFromInt(99, out ByteEnum _));
    }

    [Fact]
    public void IsFlagSet_WorksForFlags()
    {
        Assert.True(EnumHelper.IsFlagSet(FlagEnum.AB, FlagEnum.A));
        Assert.True(EnumHelper.IsFlagSet(FlagEnum.AB, FlagEnum.B));
        Assert.False(EnumHelper.IsFlagSet(FlagEnum.A, FlagEnum.B));
        Assert.False(EnumHelper.IsFlagSet(FlagEnum.None, FlagEnum.A));
    }

    [Fact]
    public void EmptyEnum_HandlesGracefully()
    {
        // Should not throw
        Assert.False(EnumHelper.TryFromString("A", out EmptyEnum _));
        Assert.False(EnumHelper.TryFromInt(0, out EmptyEnum _));
    }

    [Fact]
    public void NotSupportedEnumType_Throws()
    {
        // ulong is not supported
        Assert.Throws<NotSupportedException>(() => EnumHelper<NotSupportedEnum>.ToInt(NotSupportedEnum.A));
    }

    enum NotSupportedEnum : ulong { A = 1 }

    enum SparseEnum { A = 1, B = 5, C = 100 }

    [Fact]
    public void ToName_ValueWithoutDefinedName_FallsBackToEnumToString()
    {
        Assert.Equal("A, C", EnumHelper.ToName(FlagEnum.A | FlagEnum.C));
        Assert.Equal("AB", EnumHelper.ToName(FlagEnum.A | FlagEnum.B));
        Assert.Equal("42", EnumHelper.ToName((SequentialIntEnum)42));
        Assert.Equal("-1", EnumHelper.ToName((SequentialIntEnum)(-1)));
        Assert.Equal("7", EnumHelper.ToName((SparseEnum)7));
        Assert.Equal("0", EnumHelper.ToName((EmptyEnum)0));
    }

    [Fact]
    public void ToUtf8Name_ValueWithoutDefinedName_FallsBackToEnumToString()
    {
        Assert.Equal("A, C"u8.ToArray(), EnumHelper.ToUtf8Name(FlagEnum.A | FlagEnum.C));
        Assert.Equal("42"u8.ToArray(), EnumHelper.ToUtf8Name((OffsetIntEnum)42));
        Assert.Equal("7"u8.ToArray(), EnumHelper.ToUtf8Name((SparseEnum)7));
    }

    [Fact]
    public void NonSequentialEnum_ResolvesNamesAndValues()
    {
        Assert.Equal("B", EnumHelper.ToName(SparseEnum.B));
        Assert.Equal("C"u8.ToArray(), EnumHelper.ToUtf8Name(SparseEnum.C));
        Assert.True(EnumHelper.TryFromInt(100, out SparseEnum value));
        Assert.Equal(SparseEnum.C, value);
        Assert.False(EnumHelper.TryFromInt(2, out SparseEnum _));
    }

    [Fact]
    public void TryFromUtf8Name_ResolvesAllNamesIncludingAliases()
    {
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("B"u8.ToArray()), out DuplicateEnum b));
        Assert.Equal(DuplicateEnum.B, b);
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("C"u8.ToArray()), out DuplicateEnum c));
        Assert.Equal(DuplicateEnum.C, c);
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("xxAByy"u8.ToArray(), 2, 2), out FlagEnum ab));
        Assert.Equal(FlagEnum.AB, ab);
    }

    [Fact]
    public void TryFromUtf8Name_UnknownOrCaseMismatch_ReturnsFalse()
    {
        Assert.False(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("b"u8.ToArray()), out DuplicateEnum _));
        Assert.False(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("Z"u8.ToArray()), out DuplicateEnum _));
        Assert.False(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("None2"u8.ToArray()), out FlagEnum _));
        Assert.False(EnumHelper.TryFromUtf8Name(default, out FlagEnum _));
        Assert.False(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("A"u8.ToArray()), out EmptyEnum _));
    }

    [Fact]
    public void Compare_UsesUnderlyingValueOrder()
    {
        Assert.True(EnumHelper<ShortEnum>.Compare(ShortEnum.A, ShortEnum.C) < 0);
        Assert.True(EnumHelper<SparseEnum>.Compare(SparseEnum.C, SparseEnum.A) > 0);
        Assert.Equal(0, EnumHelper<SparseEnum>.Compare(SparseEnum.B, SparseEnum.B));
    }

    enum UShortEnum : ushort { A = 1, B = 60000 }
    enum SByteEnum : sbyte { A = -5, B = 5 }

    [Fact]
    public void UShortAndSByteEnums_AreSupported()
    {
        Assert.Equal(60000, EnumHelper.ToInt(UShortEnum.B));
        Assert.Equal("B", EnumHelper.ToName(UShortEnum.B));
        Assert.Equal(-5, EnumHelper.ToInt(SByteEnum.A));
        Assert.True(EnumHelper.TryFromInt(5, out SByteEnum value));
        Assert.Equal(SByteEnum.B, value);
    }

    enum LongEnum : long { Min = long.MinValue, Zero = 0, Max = long.MaxValue }
    enum UIntEnum : uint { A = 1, Max = uint.MaxValue }
    enum ULongEnum : ulong { A = 1, Max = ulong.MaxValue }
    [Flags] enum ULongFlags : ulong { None = 0, Low = 1, High = 1UL << 63 }
    [Flags] enum SByteFlags : sbyte { None = 0, A = 1, Neg = sbyte.MinValue }
    [Flags] enum TenFlags { F0 = 1, F1 = 2, F2 = 4, F3 = 8, F4 = 16, F5 = 32, F6 = 64, F7 = 128, F8 = 256, F9 = 512 }

    [Fact]
    public void WideEnums_NamesAndLookupsAreSupported()
    {
        Assert.Equal("Min", EnumHelper.ToName(LongEnum.Min));
        Assert.Equal("Max", EnumHelper.ToName(UIntEnum.Max));
        Assert.Equal("Max"u8.ToArray(), EnumHelper.ToUtf8Name(ULongEnum.Max));
        Assert.Same(EnumHelper.ToUtf8Name(ULongEnum.Max), EnumHelper.ToUtf8Name(ULongEnum.Max));
        Assert.Equal("5", EnumHelper.ToName((LongEnum)5));

        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("Max"u8.ToArray()), out ULongEnum ulongMax));
        Assert.Equal(ULongEnum.Max, ulongMax);
        Assert.True(EnumHelper.TryFromInt(1, out UIntEnum uintA));
        Assert.Equal(UIntEnum.A, uintA);
        Assert.True(EnumHelper.TryFromInt(0, out LongEnum zero));
        Assert.Equal(LongEnum.Zero, zero);
        Assert.False(EnumHelper.TryFromInt(5, out LongEnum _));
    }

    [Fact]
    public void ToInt_WideEnum_StillThrows()
    {
        Assert.Throws<NotSupportedException>(() => EnumHelper.ToInt(UIntEnum.A));
        Assert.Throws<NotSupportedException>(() => EnumHelper.ToInt(LongEnum.Zero));
    }

    [Fact]
    public void UnderlyingTypeInfo_IsReported()
    {
        Assert.Equal(TypeCode.Byte, EnumHelper<ByteEnum>.UnderlyingTypeCode);
        Assert.Equal(TypeCode.UInt64, EnumHelper<ULongEnum>.UnderlyingTypeCode);
        Assert.True(EnumHelper<UShortEnum>.IsIntCompatible);
        Assert.False(EnumHelper<UIntEnum>.IsIntCompatible);
        Assert.False(EnumHelper<LongEnum>.IsIntCompatible);
    }

    [Fact]
    public void ToLongAndToUlong_ReturnUnderlyingValues()
    {
        Assert.Equal(-1L, EnumHelper.ToLong(ShortEnum.A));
        Assert.Equal(60000L, EnumHelper.ToLong(UShortEnum.B));
        Assert.Equal(uint.MaxValue, EnumHelper.ToLong(UIntEnum.Max));
        Assert.Equal(long.MinValue, EnumHelper.ToLong(LongEnum.Min));
        Assert.Equal(ulong.MaxValue, EnumHelper.ToUlong(ULongEnum.Max));
        Assert.Equal(-1L, EnumHelper.ToLong(ULongEnum.Max)); // wraps, documented
        Assert.Equal(ulong.MaxValue, EnumHelper.ToUlong(ShortEnum.A)); // two's complement, documented
        Assert.Equal(200UL, EnumHelper.ToUlong((ByteEnum)200));
    }

    [Theory]
    [InlineData(200L, true)]
    [InlineData(255L, true)]
    [InlineData(256L, false)]
    [InlineData(-1L, false)]
    public void TryFromNumber_Byte_AcceptsUndefinedValuesInRange(long number, bool expected)
    {
        Assert.Equal(expected, EnumHelper.TryFromNumber(number, out ByteEnum value));
        if (expected) Assert.Equal(number, (long)value);
    }

    [Fact]
    public void TryFromNumber_ChecksTheUnderlyingRange()
    {
        Assert.True(EnumHelper.TryFromNumber(-128L, out SByteEnum sb));
        Assert.Equal((SByteEnum)(-128), sb);
        Assert.False(EnumHelper.TryFromNumber(128L, out SByteEnum _));
        Assert.False(EnumHelper.TryFromNumber(-32769L, out ShortEnum _));
        Assert.False(EnumHelper.TryFromNumber(65536L, out UShortEnum _));
        Assert.True(EnumHelper.TryFromNumber(42L, out SequentialIntEnum i));
        Assert.Equal((SequentialIntEnum)42, i);
        Assert.False(EnumHelper.TryFromNumber((long)int.MaxValue + 1, out SequentialIntEnum _));

        Assert.True(EnumHelper.TryFromNumber((long)uint.MaxValue, out UIntEnum ui));
        Assert.Equal(UIntEnum.Max, ui);
        Assert.False(EnumHelper.TryFromNumber((long)uint.MaxValue + 1, out UIntEnum _));
        Assert.False(EnumHelper.TryFromNumber(-1L, out UIntEnum _));

        Assert.True(EnumHelper.TryFromNumber(long.MinValue, out LongEnum l));
        Assert.Equal(LongEnum.Min, l);
        Assert.False(EnumHelper.TryFromNumber(ulong.MaxValue, out LongEnum _));
        Assert.True(EnumHelper.TryFromNumber((ulong)long.MaxValue, out LongEnum lmax));
        Assert.Equal(LongEnum.Max, lmax);

        Assert.True(EnumHelper.TryFromNumber(ulong.MaxValue, out ULongEnum ul));
        Assert.Equal(ULongEnum.Max, ul);
        Assert.False(EnumHelper.TryFromNumber(-1L, out ULongEnum _));
        Assert.True(EnumHelper.TryFromNumber(5UL, out SequentialIntEnum fromUlong));
        Assert.Equal((SequentialIntEnum)5, fromUlong);
        Assert.False(EnumHelper.TryFromNumber(ulong.MaxValue, out SequentialIntEnum _));
    }

    [Fact]
    public void IsDefined_DistinguishesNamedValues()
    {
        Assert.True(EnumHelper.IsDefined(OffsetIntEnum.Y));
        Assert.False(EnumHelper.IsDefined((OffsetIntEnum)42));
        Assert.True(EnumHelper.IsDefined(SparseEnum.C));
        Assert.False(EnumHelper.IsDefined((SparseEnum)7));
        Assert.True(EnumHelper.IsDefined(FlagEnum.AB));
        Assert.False(EnumHelper.IsDefined(FlagEnum.A | FlagEnum.C));
        Assert.True(EnumHelper.IsDefined(ULongEnum.Max));
        Assert.False(EnumHelper.IsDefined((EmptyEnum)0));
    }

    [Fact]
    public void IsFlags_ReflectsFlagsAttribute()
    {
        Assert.True(EnumHelper<FlagEnum>.IsFlags);
        Assert.True(EnumHelper<ULongFlags>.IsFlags);
        Assert.False(EnumHelper<SequentialIntEnum>.IsFlags);
    }

    [Fact]
    public void HasAllFlags_UsesEnumHasFlagSemantics()
    {
        Assert.True(EnumHelper.HasAllFlags(FlagEnum.AB, FlagEnum.A));
        Assert.True(EnumHelper.HasAllFlags(FlagEnum.AB | FlagEnum.C, FlagEnum.AB));
        Assert.False(EnumHelper.HasAllFlags(FlagEnum.A, FlagEnum.AB));
        Assert.True(EnumHelper.HasAllFlags(FlagEnum.A, FlagEnum.None));
        Assert.True(EnumHelper.HasAllFlags(ULongFlags.High | ULongFlags.Low, ULongFlags.High));
        Assert.False(EnumHelper.HasAllFlags(ULongFlags.Low, ULongFlags.High));
        Assert.True(EnumHelper.HasAllFlags(SByteFlags.Neg | SByteFlags.A, SByteFlags.Neg));

        // IsFlagSet keeps its "any common bit" semantics.
        Assert.True(EnumHelper.IsFlagSet(FlagEnum.A, FlagEnum.AB));
        Assert.False(EnumHelper.IsFlagSet(FlagEnum.A, FlagEnum.None));
        Assert.True(EnumHelper.IsFlagSet(ULongFlags.High, ULongFlags.High));
    }

    [Fact]
    public void WithFlagsAndWithoutFlags_CombineAndRemoveBits()
    {
        Assert.Equal(FlagEnum.A | FlagEnum.C, EnumHelper.WithFlags(FlagEnum.A, FlagEnum.C));
        Assert.Equal(FlagEnum.B, EnumHelper.WithoutFlags(FlagEnum.AB, FlagEnum.A));
        Assert.Equal(FlagEnum.A, EnumHelper.WithoutFlags(FlagEnum.A, FlagEnum.C));
        Assert.Equal(ULongFlags.High | ULongFlags.Low, EnumHelper.WithFlags(ULongFlags.Low, ULongFlags.High));
        Assert.Equal(ULongFlags.Low, EnumHelper.WithoutFlags(ULongFlags.High | ULongFlags.Low, ULongFlags.High));
        Assert.Equal(SByteFlags.A, EnumHelper.WithoutFlags(SByteFlags.Neg | SByteFlags.A, SByteFlags.Neg));
        Assert.Equal(SByteFlags.Neg | SByteFlags.A, EnumHelper.WithFlags(SByteFlags.A, SByteFlags.Neg));
    }

    [Fact]
    public void FlagCombinationNames_AreCachedAndMatchEnumToString()
    {
        var value = FlagEnum.A | FlagEnum.C;
        Assert.Same(EnumHelper.ToName(value), EnumHelper.ToName(value));
        Assert.Same(EnumHelper.ToUtf8Name(value), EnumHelper.ToUtf8Name(value));
        Assert.Equal("A, C", EnumHelper.ToName(value));
        Assert.Equal("Low, High", EnumHelper.ToName(ULongFlags.Low | ULongFlags.High));
        Assert.Equal("A, Neg", EnumHelper.ToName(SByteFlags.A | SByteFlags.Neg));
    }

    [Fact]
    public void FlagCombinationNames_AreCorrectBeyondTheCacheLimit()
    {
        // 1024 combinations exceed the bounded name cache; names must stay correct either way.
        for (int i = 0; i < 1024; i++)
        {
            var value = (TenFlags)i;
            string expected = value.ToString();
            Assert.Equal(expected, EnumHelper.ToName(value));
            Assert.Equal(Encoding.UTF8.GetBytes(expected), EnumHelper.ToUtf8Name(value));
        }
    }

    [Theory]
    [InlineData("A, C")]
    [InlineData("A,C")]
    [InlineData("C, A")]
    [InlineData(" A ,  C ")]
    [InlineData("A, C, A")]
    public void TryFromUtf8Name_ParsesFlagLists(string text)
    {
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), out FlagEnum value));
        Assert.Equal(FlagEnum.A | FlagEnum.C, value);
    }

    [Theory]
    [InlineData("A, X")]
    [InlineData("A,")]
    [InlineData(",A")]
    [InlineData("A, , C")]
    [InlineData("a, C")]
    [InlineData("A, 4")]
    [InlineData(" ")]
    public void TryFromUtf8Name_InvalidFlagLists_ReturnFalse(string text)
    {
        Assert.False(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), out FlagEnum _));
    }

    [Fact]
    public void TryFromUtf8Name_FlagListsRoundTripAllCombinations()
    {
        for (int i = 0; i < 1024; i++)
        {
            var value = (TenFlags)i;
            if (value == 0) continue; // "0" is a number, not a name
            Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>(EnumHelper.ToUtf8Name(value)), out TenFlags parsed));
            Assert.Equal(value, parsed);
        }
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("Low, High"u8.ToArray()), out ULongFlags wide));
        Assert.Equal(ULongFlags.Low | ULongFlags.High, wide);
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("xxA, Negyy"u8.ToArray(), 2, 6), out SByteFlags sb));
        Assert.Equal(SByteFlags.A | SByteFlags.Neg, sb);
    }

    [Fact]
    public void TryFromUtf8Name_ListOnNonFlagsEnum_MatchesEnumTryParse()
    {
        Assert.True(Enum.TryParse("B, C", out SequentialIntEnum expected));
        Assert.True(EnumHelper.TryFromUtf8Name(new ArraySegment<byte>("B, C"u8.ToArray()), out SequentialIntEnum value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void Extensions_ForwardFlagOperations()
    {
        Assert.True((FlagEnum.AB | FlagEnum.C).HasAllFlags(FlagEnum.AB));
        Assert.Equal(FlagEnum.AB, FlagEnum.A.WithFlags(FlagEnum.B));
        Assert.Equal(FlagEnum.A, FlagEnum.AB.WithoutFlags(FlagEnum.B));
        Assert.Equal(long.MinValue, LongEnum.Min.ToLong());
        Assert.Equal(ulong.MaxValue, ULongEnum.Max.ToUlong());
    }
}
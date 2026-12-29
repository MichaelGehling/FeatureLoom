using System;
using System.Text;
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
}
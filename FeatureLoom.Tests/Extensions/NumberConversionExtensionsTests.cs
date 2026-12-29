using FeatureLoom.Helpers;
using System;
using Xunit;

namespace FeatureLoom.Extensions;

public class NumberConversionExtensionsTests
{
    [Fact]
    public void ToBytes_UsesRequestedByteOrder()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new byte[] { 0x04, 0x03, 0x02, 0x01 }, 0x01020304.ToBytes(littleEndian: true));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, 0x01020304.ToBytes(littleEndian: false));
    }

    [Fact]
    public void ToInt32_UsesRequestedByteOrderAndStartIndex()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bytes = new byte[] { 0xFF, 0x01, 0x02, 0x03, 0x04 };

        Assert.Equal(0x04030201, bytes.ToInt32(1, littleEndian: true));
        Assert.Equal(0x01020304, bytes.ToInt32(1, littleEndian: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    [InlineData(123456789)]
    public void ToBytesAndToInt32_RoundTrip(int value)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(value, value.ToBytes(true).ToInt32(0, true));
        Assert.Equal(value, value.ToBytes(false).ToInt32(0, false));
    }

    [Fact]
    public void ToInt32_RejectsInvalidRange()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<ArgumentOutOfRangeException>(() => new byte[4].ToInt32(1, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new byte[4].ToInt32(-1, false));
        Assert.Throws<ArgumentNullException>(() => ((byte[])null).ToInt32(0, true));
    }

    [Theory]
    [InlineData(1e20, int.MaxValue)]
    [InlineData(-1e20, int.MinValue)]
    [InlineData(42.9, 42)]
    [InlineData(-42.9, -42)]
    [InlineData(double.PositiveInfinity, int.MaxValue)]
    [InlineData(double.NegativeInfinity, int.MinValue)]
    [InlineData(2147483647.5, int.MaxValue)]
    [InlineData(-2147483648.5, int.MinValue)]
    [InlineData(double.NaN, 0)] // Regression: (int)NaN is runtime dependent (int.MinValue on .NET Framework/.NET 8 x64)
    public void ToIntTruncated_TruncatesAndClamps(double input, int expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, input.ToIntTruncated());
    }

    [Theory]
    [InlineData(0L, 0.0)]
    [InlineData(-5L, -5.0)]
    [InlineData(long.MaxValue, 9.223372036854775807E18)]
    public void ToDouble_ConvertsLong(long value, double expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, value.ToDouble());
    }

    [Fact]
    public void ToBytes_ReturnsNewArrayPerCall()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.NotSame(1.ToBytes(true), 1.ToBytes(true));
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFE }, (-2).ToBytes(false));
    }
}

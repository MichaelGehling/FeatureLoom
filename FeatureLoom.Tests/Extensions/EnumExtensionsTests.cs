using FeatureLoom.Helpers;
using System;
using System.Text;
using Xunit;

namespace FeatureLoom.Extensions;

public class EnumExtensionsTests
{
    public enum Color
    {
        Red = 1,
        Green = 2,
        Blue = 3,
    }

    [Flags]
    public enum Options
    {
        None = 0,
        A = 1,
        B = 2,
        AB = A | B,
        C = 4,
    }

    [Fact]
    public void ToName_ReturnsEnumName()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal("Green", Color.Green.ToName());
        Assert.Equal("Green", Encoding.UTF8.GetString(Color.Green.ToUtf8Name()));
        Assert.Same(Color.Green.ToUtf8Name(), Color.Green.ToUtf8Name());
    }

    [Fact]
    public void ToInt_ReturnsUnderlyingValue()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(3, Color.Blue.ToInt());
        Assert.Equal(0, Options.None.ToInt());
    }

    [Theory]
    [InlineData(Options.AB, Options.A, true)]
    [InlineData(Options.A, Options.B, false)]
    [InlineData(Options.A, Options.AB, true)] // any bit of the flag is sufficient
    [InlineData(Options.A, Options.None, false)]
    [InlineData(Options.C, Options.C, true)]
    public void IsFlagSet_ChecksForAnyCommonBit(Options value, Options flag, bool expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, value.IsFlagSet(flag));
    }

    [Theory]
    [InlineData("Green", Color.Green)]
    [InlineData("green", Color.Green)]
    [InlineData("3", Color.Blue)]
    public void ToEnum_ParsesCaseInsensitive(string text, Color expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, text.ToEnum<Color>());
        Assert.Equal(expected, text.ToEnum(Color.Red));
        Assert.Equal(expected, text.ToNullableEnum<Color>());
        Assert.Equal(expected, text.ToNullableEnum<Color>(null));
    }

    [Fact]
    public void ToEnum_InvalidInput()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<ArgumentException>(() => "Purple".ToEnum<Color>());
        Assert.Throws<ArgumentNullException>(() => ((string)null).ToEnum<Color>());
        Assert.Throws<ArgumentException>(() => "Purple".ToNullableEnum<Color>());

        Assert.Equal(Color.Red, "Purple".ToEnum(Color.Red));
        Assert.Equal(Color.Red, ((string)null).ToEnum(Color.Red));
        Assert.Null("Purple".ToNullableEnum<Color>(null));
        Assert.Equal(Color.Blue, ((string)null).ToNullableEnum<Color>(Color.Blue));
    }

    [Theory]
    [InlineData(Color.Red, Color.Green, -1)]
    [InlineData(Color.Green, Color.Green, 0)]
    [InlineData(Color.Blue, Color.Green, 1)]
    public void ComparisonHelpers_CompareUnderlyingValues(Color left, Color right, int expectedSign)
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Called statically, because the instance method Enum.CompareTo(object) hides the extension method.
        Assert.Equal(expectedSign, Math.Sign(EnumExtensions.CompareTo(left, right)));
        Assert.Equal(expectedSign == 0, left.EqualTo(right));
        Assert.Equal(expectedSign > 0, left.GreaterThan(right));
        Assert.Equal(expectedSign < 0, left.LessThan(right));
        Assert.Equal(expectedSign >= 0, left.GreaterThanOrEqualTo(right));
        Assert.Equal(expectedSign <= 0, left.LessThanOrEqualTo(right));
    }
}

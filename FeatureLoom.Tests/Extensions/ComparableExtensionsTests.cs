using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Extensions;

public class ComparableExtensionsTests
{
    [Theory]
    [InlineData(5, 0, 10, 5)]
    [InlineData(-1, 0, 10, 0)]
    [InlineData(11, 0, 10, 10)]
    [InlineData(0, 0, 10, 0)]
    [InlineData(10, 0, 10, 10)]
    [InlineData(5, 7, 3, 7)] // min > max: min wins
    public void Clamp_LimitsToRange(int value, int min, int max, int expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, value.Clamp(min, max));
    }

    [Theory]
    [InlineData(5, 3, 5)]
    [InlineData(1, 3, 3)]
    [InlineData(3, 3, 3)]
    public void ClampLow_LimitsLowerBound(int value, int min, int expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, value.ClampLow(min));
    }

    [Theory]
    [InlineData(5, 3, 3)]
    [InlineData(1, 3, 1)]
    [InlineData(3, 3, 3)]
    public void ClampHigh_LimitsUpperBound(int value, int max, int expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, value.ClampHigh(max));
    }

    [Fact]
    public void Clamp_WorksForReferenceTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal("b", "b".Clamp("a", "c"));
        Assert.Equal("c", "d".Clamp("a", "c"));
        Assert.Equal("b", "a".ClampLow("b"));
        Assert.Equal("b", "c".ClampHigh("b"));
    }
}

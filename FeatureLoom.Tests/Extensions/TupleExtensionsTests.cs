using FeatureLoom.Helpers;
using System;
using Xunit;

namespace FeatureLoom.Extensions;

public class TupleExtensionsTests
{
    [Fact]
    public void TryOut_ValueTuple_ReturnsFlagAndOutputsRest()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True((true, 2).TryOut(out int a));
        Assert.Equal(2, a);
        Assert.False((false, 2, "3").TryOut(out a, out string b));
        Assert.Equal((2, "3"), (a, b));
        Assert.True((true, 2, "3", 4.0).TryOut(out a, out b, out double c));
        Assert.Equal((2, "3", 4.0), (a, b, c));
        Assert.False((false, 2, "3", 4.0, 'x').TryOut(out a, out b, out c, out char d));
        Assert.Equal((2, "3", 4.0, 'x'), (a, b, c, d));
    }

    [Fact]
    public void ReturnOut_ValueTuple_ReturnsFirstAndOutputsRest()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal("1", ("1", 2).ReturnOut(out int a));
        Assert.Equal(2, a);
        Assert.Equal("1", ("1", 2, "3").ReturnOut(out a, out string b));
        Assert.Equal((2, "3"), (a, b));
        Assert.Equal("1", ("1", 2, "3", 4.0).ReturnOut(out a, out b, out double c));
        Assert.Equal((2, "3", 4.0), (a, b, c));
        Assert.Equal("1", ("1", 2, "3", 4.0, 'x').ReturnOut(out a, out b, out c, out char d));
        Assert.Equal((2, "3", 4.0, 'x'), (a, b, c, d));
    }

    [Fact]
    public void AllOut_ValueTuple_OutputsAllItems()
    {
        using var testContext = TestHelper.PrepareTestContext();

        ("1", 2).AllOut(out string p1, out int p2);
        Assert.Equal(("1", 2), (p1, p2));
        ("1", 2, "3").AllOut(out p1, out p2, out string p3);
        Assert.Equal(("1", 2, "3"), (p1, p2, p3));
        ("1", 2, "3", 4.0).AllOut(out p1, out p2, out p3, out double p4);
        Assert.Equal(("1", 2, "3", 4.0), (p1, p2, p3, p4));
        ("1", 2, "3", 4.0, 'x').AllOut(out p1, out p2, out p3, out p4, out char p5);
        Assert.Equal(("1", 2, "3", 4.0, 'x'), (p1, p2, p3, p4, p5));
    }

    [Fact]
    public void TryOut_Tuple_ReturnsFlagAndOutputsRest()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(Tuple.Create(true, 2).TryOut(out int a));
        Assert.Equal(2, a);
        Assert.False(Tuple.Create(false, 2, "3").TryOut(out a, out string b));
        Assert.Equal((2, "3"), (a, b));
        Assert.True(Tuple.Create(true, 2, "3", 4.0).TryOut(out a, out b, out double c));
        Assert.Equal((2, "3", 4.0), (a, b, c));
        Assert.False(Tuple.Create(false, 2, "3", 4.0, 'x').TryOut(out a, out b, out c, out char d));
        Assert.Equal((2, "3", 4.0, 'x'), (a, b, c, d));
    }

    [Fact]
    public void AllOut_Tuple_OutputsAllItems()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Tuple.Create("1", 2).AllOut(out string p1, out int p2);
        Assert.Equal(("1", 2), (p1, p2));
        Tuple.Create("1", 2, "3").AllOut(out p1, out p2, out string p3);
        Assert.Equal(("1", 2, "3"), (p1, p2, p3));
        Tuple.Create("1", 2, "3", 4.0).AllOut(out p1, out p2, out p3, out double p4);
        Assert.Equal(("1", 2, "3", 4.0), (p1, p2, p3, p4));
        Tuple.Create("1", 2, "3", 4.0, 'x').AllOut(out p1, out p2, out p3, out p4, out char p5);
        Assert.Equal(("1", 2, "3", 4.0, 'x'), (p1, p2, p3, p4, p5));
    }

    [Fact]
    public void Tuple_NullThrows()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<NullReferenceException>(() => ((Tuple<bool, int>)null).TryOut(out _));
        Assert.Throws<NullReferenceException>(() => ((Tuple<int, int>)null).AllOut(out _, out _));
    }
}

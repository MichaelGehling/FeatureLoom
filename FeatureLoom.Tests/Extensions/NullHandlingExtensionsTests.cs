using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Extensions;

public class NullHandlingExtensionsTests
{
    [Fact]
    public void EmptyIfNull_ReplacesNullOnly()
    {
        using var testContext = TestHelper.PrepareTestContext();

        IEnumerable<int> enumerable = new[] { 1 };
        IEnumerable nonGeneric = new ArrayList { 1 };
        int[] array = { 1 };
        ICollection<int> collection = new List<int> { 1 };

        Assert.Same(enumerable, enumerable.EmptyIfNull());
        Assert.Same(nonGeneric, nonGeneric.EmptyIfNull());
        Assert.Same(array, array.EmptyIfNull());
        Assert.Same(collection, collection.EmptyIfNull());
        Assert.Equal("x", "x".EmptyIfNull());

        Assert.Empty(((IEnumerable<int>)null).EmptyIfNull());
        Assert.Empty(((IEnumerable)null).EmptyIfNull().Cast<object>());
        Assert.Empty(((int[])null).EmptyIfNull());
        Assert.Empty(((ICollection<int>)null).EmptyIfNull());
        Assert.Equal("", ((string)null).EmptyIfNull());
    }

    [Fact]
    public void EmptyIfNull_CollectionFallbackIsReadOnly()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var collection = ((ICollection<int>)null).EmptyIfNull();

        Assert.True(collection.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => collection.Add(1));
    }

    [Fact]
    public void NewIfNull_CreatesInstanceForNull()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var list = new List<int>();

        Assert.Same(list, list.NewIfNull());
        Assert.NotNull(((List<int>)null).NewIfNull());
    }

    [Fact]
    public void EmptyOrNull_DetectsNullAndEmpty()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(((string)null).EmptyOrNull());
        Assert.True("".EmptyOrNull());
        Assert.False(" ".EmptyOrNull());

        Assert.True(((int[])null).EmptyOrNull());
        Assert.True(new int[0].EmptyOrNull());
        Assert.False(new[] { 1 }.EmptyOrNull());

        Assert.True(((ICollection<int>)null).EmptyOrNull());
        Assert.True(((ICollection<int>)new List<int>()).EmptyOrNull());
        Assert.False(((ICollection<int>)new List<int> { 1 }).EmptyOrNull());

        Assert.True(((IEnumerable<int>)null).EmptyOrNull());
        Assert.True(Enumerable.Empty<int>().EmptyOrNull());
        Assert.False(Enumerable.Range(0, 1).EmptyOrNull());

        Assert.True(((IEnumerable)null).EmptyOrNull());
        Assert.True(((IEnumerable)new ArrayList()).EmptyOrNull());
        Assert.False(((IEnumerable)new ArrayList { null }).EmptyOrNull());
    }

    [Fact]
    public void AddIfNotNull_AddsOnlyNonNullItemsToNonNullCollection()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var list = new List<string>();

        list.AddIfNotNull("a");
        list.AddIfNotNull(null);
        ((List<string>)null).AddIfNotNull("b");

        Assert.Equal(new[] { "a" }, list);
    }

    [Fact]
    public void InvokeIfNotNull_InvokesOnlyForNonNullItemAndAction()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var invoked = new List<string>();
        Action<string> action = invoked.Add;

        action.InvokeIfNotNull("a");
        action.InvokeIfNotNull(null);
        ((Action<string>)null).InvokeIfNotNull("b");

        Assert.Equal(new[] { "a" }, invoked);
    }

    [Theory]
    [InlineData(0, "a")]
    [InlineData(1, "b")]
    [InlineData(2, null)]
    [InlineData(-1, null)]
    public void ItemOrNull_ReturnsItemOrNullForInvalidIndex(int index, string expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        IList<string> list = new[] { "a", "b" };

        Assert.Equal(expected, list.ItemOrNull(index));
    }
}

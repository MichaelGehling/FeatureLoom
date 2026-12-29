using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Extensions;

public class DictionaryExtensionsTests
{
    [Fact]
    public void GetOrAdd_AddsMissingAndReturnsExisting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var dict = new Dictionary<string, int>();

        Assert.Equal(1, dict.GetOrAdd("a", 1));
        Assert.Equal(1, dict.GetOrAdd("a", 2));
        Assert.Equal(1, dict["a"]);

        Assert.Equal(3, dict.GetOrAdd("b", 3, out bool existed));
        Assert.False(existed);
        Assert.Equal(3, dict.GetOrAdd("b", 4, out existed));
        Assert.True(existed);
        Assert.Equal(2, dict.Count);
    }

    [Fact]
    public void GetOrCreate_CreatesOnlyWhenMissing()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var dict = new Dictionary<string, string>();
        int calls = 0;
        Func<int, string> creator = i => { calls++; return "v" + i; };

        Assert.Equal("v1", dict.GetOrCreate("a", creator, 1));
        Assert.Equal("v1", dict.GetOrCreate("a", creator, 2));
        Assert.Equal(1, calls);

        Assert.Equal("v3", dict.GetOrCreate("b", creator, 3, out bool existed));
        Assert.False(existed);
        Assert.Equal("v3", dict.GetOrCreate("b", creator, 4, out existed));
        Assert.True(existed);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void GetOrCreate_ThrowingCreatorLeavesDictionaryUnchanged()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: on .NET 5+ a default entry was left behind when the creator threw.
        var dict = new Dictionary<string, string>();
        Func<int, string> creator = _ => throw new InvalidOperationException();

        Assert.Throws<InvalidOperationException>(() => dict.GetOrCreate("a", creator, 0));
        Assert.Throws<InvalidOperationException>(() => dict.GetOrCreate("a", creator, 0, out _));
        Assert.False(dict.ContainsKey("a"));
    }

    [Fact]
    public void GetOrCreate_CreatorMayModifyDictionary()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: on .NET 5+ the value was written through a ref that became stale when the creator resized the dictionary.
        var dict = new Dictionary<int, int>();
        Func<Dictionary<int, int>, int> creator = d =>
        {
            for (int i = 100; i < 200; i++) d[i] = i;
            return 42;
        };

        Assert.Equal(42, dict.GetOrCreate(1, creator, dict));
        Assert.Equal(42, dict[1]);

        Assert.Equal(43, dict.GetOrCreate(2, d => { for (int i = 200; i < 400; i++) d[i] = i; return 43; }, dict, out bool existed));
        Assert.False(existed);
        Assert.Equal(43, dict[2]);
    }

    [Fact]
    public void TryUpdate_UpdatesOnlyExistingKeys()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var dict = new Dictionary<string, int> { ["a"] = 1 };
        int calls = 0;

        Assert.True(dict.TryUpdate("a", 2));
        Assert.Equal(2, dict["a"]);
        Assert.False(dict.TryUpdate("b", 3));
        Assert.False(dict.ContainsKey("b"));

        Assert.True(dict.TryUpdate("a", i => { calls++; return i * 10; }, 5));
        Assert.Equal(50, dict["a"]);
        Assert.False(dict.TryUpdate("b", i => { calls++; return i; }, 5));
        Assert.False(dict.ContainsKey("b"));
        Assert.Equal(1, calls);
    }
}

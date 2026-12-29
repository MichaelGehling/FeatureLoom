using FeatureLoom.Helpers;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Extensions;

public class NetStandardCompatibilityExtensionsTests
{
    // The extensions only exist in the netstandard2.0 build of Core. They are called statically,
    // because on modern test hosts the BCL instance methods would take precedence.
#if CORE_NETSTANDARD2_0
    [Fact]
    public void TryAdd_AddsOnlyMissingKeys()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var dict = new Dictionary<string, int>();

        Assert.True(NetStandardCompatibilityExtensions.TryAdd(dict, "a", 1));
        Assert.False(NetStandardCompatibilityExtensions.TryAdd(dict, "a", 2));
        Assert.Equal(1, dict["a"]);
    }

    [Fact]
    public void TryDequeue_DequeuesIfAvailable()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var queue = new Queue<int>();

        Assert.False(NetStandardCompatibilityExtensions.TryDequeue(queue, out int item));
        Assert.Equal(0, item);
        queue.Enqueue(1);
        queue.Enqueue(2);
        Assert.True(NetStandardCompatibilityExtensions.TryDequeue(queue, out item));
        Assert.Equal(1, item);
        Assert.Single(queue);
    }

    [Theory]
    [InlineData("a,b,c", 2, new[] { "a", "b,c" })]
    [InlineData("a,b,c", 5, new[] { "a", "b", "c" })]
    [InlineData("a,b,c", 1, new[] { "a,b,c" })]
    [InlineData("a,b,c", 0, new string[0])]
    public void Split_LimitsNumberOfParts(string text, int count, string[] expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, NetStandardCompatibilityExtensions.Split(text, ',', count));
    }
#endif
}

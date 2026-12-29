using FeatureLoom.Helpers;
using System;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Extensions;

public class DelegateExtensionsTests
{
    [Fact]
    public void WrapInTryCatchIfAsync_ReturnsSameInstanceForSynchronousActions()
    {
        using var testContext = TestHelper.PrepareTestContext();

        int received = 0;
        Action<int> action = x => received = x;
        Action<int> wrapped = action.WrapInTryCatchIfAsync();
        Assert.Same(action, wrapped);
        wrapped(3);
        Assert.Equal(3, received);
    }

    [Fact]
    public void WrapInTryCatchIfAsync_WrapsAsyncActions()
    {
        using var testContext = TestHelper.PrepareTestContext();

        int received = 0;
        Action<int> action = async x =>
        {
            received = x; // runs synchronously before the first await
            await Task.Yield();
        };
        Action<int> wrapped = action.WrapInTryCatchIfAsync(false);
        Assert.NotSame(action, wrapped);
        wrapped(7);
        Assert.Equal(7, received);
    }

    [Fact]
    public void WrapInTryCatchIfAsync_ThrowsForNullAction()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Action<int> action = null;
        Assert.Throws<NullReferenceException>(() => action.WrapInTryCatchIfAsync());
    }
}

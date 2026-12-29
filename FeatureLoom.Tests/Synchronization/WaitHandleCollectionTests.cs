using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Synchronization;

public class WaitHandleCollectionTests
{
    [Fact]
    public void InitStoresTheGivenArray()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var collection = new WaitHandleCollection();
        Assert.Null(collection.All);

        var first = new AsyncManualResetEvent();
        var second = new AsyncManualResetEvent();
        var returned = collection.Init(first, second);
        Assert.Same(returned, collection.All);
        Assert.Equal(new IAsyncWaitHandle[] { first, second }, collection.All);

        var array = new IAsyncWaitHandle[] { second };
        Assert.Same(array, collection.Init(array));
        Assert.Same(array, collection.All);

        Assert.Empty(collection.Init());
    }
}

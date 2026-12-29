using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;
using Xunit;

namespace FeatureLoom.Extensions;

public class MetaDataExtensionsTests
{
    private sealed class Dummy
    {
        public int id;
    }

    [Fact]
    public void SetMetaData_TryGetMetaData_RoundTrip()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        obj.SetMetaData("key", 3.5);

        Assert.True(obj.TryGetMetaData("key", out double value));
        Assert.Equal(3.5, value);
        Assert.False(obj.TryGetMetaData("key", out int wrongType));
        Assert.Equal(0, wrongType);
        Assert.False(obj.TryGetMetaData("other", out double _));
        Assert.False(new Dummy().TryGetMetaData("key", out double _));
    }

    [Fact]
    public void GetHandle_ReturnsStableHandle()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        ObjectHandle handle = obj.GetHandle();
        Assert.True(handle.IsValid);
        Assert.Equal(handle, obj.GetHandle());
        Assert.Equal(MetaData.GetHandle(obj), handle);
        Assert.NotEqual(handle, new Dummy().GetHandle());
    }

    [Fact]
    public void GetLock_ReturnsSameLockForSameObject()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        FeatureLock featureLock = obj.GetLock();
        Assert.NotNull(featureLock);
        Assert.Same(featureLock, obj.GetLock());
        Assert.NotSame(featureLock, new Dummy().GetLock());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AttachRecordingDestructors(int id, ConcurrentQueue<string> calls)
    {
        var obj = new Dummy() { id = id };
        obj.AttachDestructor(o => calls.Enqueue("first:" + o.id));
        obj.AttachDestructor(o => calls.Enqueue("second:" + o.id));
    }

    [Fact]
    public void AttachDestructor_InvokesAllDestructorsWithTheObject()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var calls = new ConcurrentQueue<string>();
        AttachRecordingDestructors(17, calls);

        for (int i = 0; i < 10 && calls.Count < 2; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Equal(2, calls.Count);
        Assert.Contains("first:17", calls);
        Assert.Contains("second:17", calls);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AttachDestructorUsingMetaData(ManualResetEventSlim done)
    {
        var obj = new Dummy();
        obj.AttachDestructor(_ =>
        {
            // Creates metadata for another object from within the destructor callback.
            new Dummy().GetHandle();
            done.Set();
        });
    }

    [Fact]
    public void AttachDestructor_DestructorMayUseMetaData()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var done = new ManualResetEventSlim(false);
        AttachDestructorUsingMetaData(done);

        // WaitForPendingFinalizers is avoided on purpose: it would block forever if the finalizer thread deadlocks.
        for (int i = 0; i < 20 && !done.IsSet; i++)
        {
            GC.Collect();
            done.Wait(500);
        }

        Assert.True(done.IsSet);
    }
}

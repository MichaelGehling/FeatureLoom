using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Xunit;

namespace FeatureLoom.Extensions;

public class MetaDataTests
{
    private sealed class Dummy { }

    [Fact]
    public void GetHandle_IsStablePerObjectAndUniqueAcrossObjects()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj1 = new Dummy();
        var obj2 = new Dummy();
        ObjectHandle handle1 = MetaData.GetHandle(obj1);
        ObjectHandle handle2 = MetaData.GetHandle(obj2);

        Assert.True(handle1.IsValid);
        Assert.True(handle2.IsValid);
        Assert.Equal(handle1, MetaData.GetHandle(obj1));
        Assert.NotEqual(handle1, handle2);
    }

    [Fact]
    public void GetOrCreate_ReturnsSameInstanceForSameObject()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        MetaData metaData = MetaData.GetOrCreate(obj);
        Assert.NotNull(metaData);
        Assert.Same(metaData, MetaData.GetOrCreate(obj));
        Assert.NotSame(metaData, MetaData.GetOrCreate(new Dummy()));
    }

    [Fact]
    public void Register_CreatesHandle()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        MetaData.Register(obj);
        ObjectHandle handle = MetaData.GetHandle(obj);
        Assert.True(MetaData.Exists(handle));
        Assert.True(MetaData.TryGetObject(handle, out Dummy found));
        Assert.Same(obj, found);
    }

    [Fact]
    public void TryGetObject_ChecksHandleAndType()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        ObjectHandle handle = MetaData.GetHandle(obj);

        Assert.True(MetaData.TryGetObject(handle, out object untyped));
        Assert.Same(obj, untyped);
        Assert.False(MetaData.TryGetObject(handle, out string wrongType));
        Assert.Null(wrongType);
        Assert.False(MetaData.TryGetObject(ObjectHandle.Invalid, out object invalid));
        Assert.Null(invalid);
        Assert.False(MetaData.TryGetObject(new ObjectHandle(long.MaxValue), out object _));
    }

    [Fact]
    public void TryGetObjectType_ReturnsRuntimeType()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        ObjectHandle handle = MetaData.GetHandle(obj);

        Assert.True(MetaData.TryGetObjectType(handle, out Type type));
        Assert.Equal(typeof(Dummy), type);
        Assert.False(MetaData.TryGetObjectType(ObjectHandle.Invalid, out type));
        Assert.Null(type);
    }

    [Fact]
    public void Exists_ReturnsFalseForUnknownHandles()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.False(MetaData.Exists(ObjectHandle.Invalid));
        Assert.False(MetaData.Exists(new ObjectHandle(long.MaxValue)));
    }

    [Fact]
    public void SetMetaData_TryGetMetaData_StoresTypedValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        MetaData.SetMetaData(obj, "number", 42);
        MetaData.SetMetaData(obj, "text", "hello");

        Assert.True(MetaData.TryGetMetaData(obj, "number", out int number));
        Assert.Equal(42, number);
        Assert.True(MetaData.TryGetMetaData(obj, "text", out string text));
        Assert.Equal("hello", text);
        Assert.True(MetaData.TryGetMetaData(obj, "number", out object boxed));
        Assert.Equal(42, boxed);

        Assert.False(MetaData.TryGetMetaData(obj, "number", out string wrongType));
        Assert.Null(wrongType);
        Assert.False(MetaData.TryGetMetaData(obj, "missing", out int missing));
        Assert.Equal(0, missing);

        MetaData.SetMetaData(obj, "number", 43);
        Assert.True(MetaData.TryGetMetaData(obj, "number", out number));
        Assert.Equal(43, number);
    }

    [Fact]
    public void TryGetMetaData_ReturnsFalseForObjectsWithoutMetaData()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        Assert.False(MetaData.TryGetMetaData(obj, "key", out int value));
        Assert.Equal(0, value);

        MetaData.Register(obj);
        Assert.False(MetaData.TryGetMetaData(obj, "key", out value));
    }

    [Fact]
    public void NullObject_Throws()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<ArgumentNullException>(() => MetaData.GetHandle(null));
        Assert.Throws<ArgumentNullException>(() => MetaData.GetOrCreate(null));
        Assert.Throws<ArgumentNullException>(() => MetaData.SetMetaData(null, "key", 1));
        Assert.Throws<ArgumentNullException>(() => MetaData.TryGetMetaData(null, "key", out int _));
    }

    [Fact]
    public void UpdateSender_NotifiesAboutNewHandles()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var received = new ConcurrentQueue<MetaData.ObjectHandleInfo>();
        var sink = new ProcessingEndpoint<MetaData.ObjectHandleInfo>(info => received.Enqueue(info));
        MetaData.UpdateSender.ConnectTo(sink);
        try
        {
            ObjectHandle handle = MetaData.GetHandle(new Dummy());
            Assert.Contains(received, info => info.handle == handle && !info.removing);
        }
        finally
        {
            MetaData.UpdateSender.DisconnectFrom(sink);
        }
    }

    [Fact]
    public void MetaDataUpdateSender_NotifiesAboutUpdatedKeys()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        MetaData metaData = MetaData.GetOrCreate(obj);
        var received = new List<MetaData.MetaDataUpdateInfo>();
        metaData.MetaDataUpdateSender.ConnectTo(new ProcessingEndpoint<MetaData.MetaDataUpdateInfo>(info => received.Add(info)));

        MetaData.SetMetaData(obj, "key", 1);

        var update = Assert.Single(received);
        Assert.Equal("key", update.updatedKey);
        Assert.Equal(MetaData.GetHandle(obj), update.handle);
    }

    [Fact]
    public void Unregister_DetachesMetaDataFromObject()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var obj = new Dummy();
        ObjectHandle oldHandle = MetaData.GetHandle(obj);
        MetaData.SetMetaData(obj, "key", 1);

        MetaData.Unregister(obj);

        Assert.False(MetaData.TryGetMetaData(obj, "key", out int _));
        ObjectHandle newHandle = MetaData.GetHandle(obj);
        Assert.NotEqual(oldHandle, newHandle);

        MetaData.Unregister(new Dummy()); // unregistered objects are ignored
    }

    [Fact]
    public void ObjectHandleInfo_And_MetaDataUpdateInfo_StoreValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var info = new MetaData.ObjectHandleInfo(new ObjectHandle(5), true);
        Assert.Equal(new ObjectHandle(5), info.handle);
        Assert.True(info.removing);

        var update = new MetaData.MetaDataUpdateInfo(new ObjectHandle(6), "k");
        Assert.Equal(new ObjectHandle(6), update.handle);
        Assert.Equal("k", update.updatedKey);
    }

    [Fact]
    public void GetOrCreate_ConcurrentCallsForSameObjectReturnSameInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();

        const int rounds = 2000;
        int threadCount = Math.Max(4, Math.Min(8, Environment.ProcessorCount));
        var objects = Enumerable.Range(0, rounds).Select(_ => new Dummy()).ToArray();
        var results = new MetaData[rounds, threadCount];
        var exceptions = new ConcurrentQueue<Exception>();
        using var barrier = new Barrier(threadCount);

        var threads = new Thread[threadCount];
        for (int i = 0; i < threadCount; i++)
        {
            int t = i;
            threads[t] = new Thread(() =>
            {
                for (int round = 0; round < rounds; round++)
                {
                    barrier.SignalAndWait();
                    try
                    {
                        results[round, t] = MetaData.GetOrCreate(objects[round]);
                    }
                    catch (Exception e)
                    {
                        exceptions.Enqueue(e);
                    }
                }
            });
        }
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();

        Assert.Empty(exceptions);
        for (int round = 0; round < rounds; round++)
        {
            MetaData expected = MetaData.GetOrCreate(objects[round]);
            for (int t = 0; t < threadCount; t++) Assert.Same(expected, results[round, t]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ObjectHandle CreateHandleForTemporaryObject() => MetaData.GetHandle(new Dummy());

    [Fact]
    public void Handle_IsRemovedAfterObjectWasCollected()
    {
        using var testContext = TestHelper.PrepareTestContext();

        ObjectHandle handle = CreateHandleForTemporaryObject();
        Assert.True(handle.IsValid);

        for (int i = 0; i < 10 && MetaData.Exists(handle); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(MetaData.Exists(handle));
        Assert.False(MetaData.TryGetObject(handle, out object _));
        Assert.False(MetaData.TryGetObjectType(handle, out Type _));
    }
}

using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Synchronization;
using System;
using System.Threading;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;
using System.Linq;

namespace FeatureLoom.DependencyInversion;

public class ServiceTests
{

    private interface ITestService
    {
        int I { get; }
    }

    private class TestService : ITestService
    {
        public int i = 0;
        public int I => i;
    }

    private interface IUnimplementedService { }

    public class XmlDummy { public int Value { get; set; } }

    [Fact]
    public void IsInitializedDoesNotThrowAfterXmlSerializerEmittedDynamicAssembly()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(XmlDummy));
        using (var writer = new System.IO.StringWriter()) serializer.Serialize(writer, new XmlDummy { Value = 1 });

        Assert.False(Service<IUnimplementedService>.IsInitialized);
    }

    private interface IUnimplementedService2 { }

    [Fact]
    public void CachedFailedScanDoesNotHideLaterRegistration()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Second call hits the failed-scan cache.
        Assert.False(Service<IUnimplementedService2>.IsInitialized);
        Assert.False(Service<IUnimplementedService2>.IsInitialized);

        ServiceRegistry.ClearFailedAssemblySearchCache();
        Assert.False(Service<IUnimplementedService2>.IsInitialized);

        // No implementing type exists, so the creator returns null; only registration matters here.
        Service<IUnimplementedService2>.Init(_ => null);
        Assert.True(Service<IUnimplementedService2>.IsInitialized);
    }

    [Fact]
    public void NamedAndUnnamedServicesWorkIndependently()
    {
        using var testContext = TestHelper.PrepareTestContext();

        TestService unnamed = Service<TestService>.Get();
        unnamed.i = 123;
        TestService named = Service<TestService>.Get("Other");
        Assert.Equal(123, unnamed.i);
        Assert.Equal(0, named.i);

        named.i = 987;            
        ITestService iUnnamed = Service<ITestService>.Get();
        Assert.Equal(123, iUnnamed.I);
        ITestService iNamed = Service<ITestService>.Get("Other");
        Assert.Equal(987, iNamed.I);
        
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void LocalServiceInstancesAreKeptInLogicalThread()
    {
        Service<TestService>.Init(_ => new TestService());
        Assert.Equal(0, Service<TestService>.Instance.i);
        Service<TestService>.Instance.i = 42;
        Assert.Equal(42, Service<TestService>.Instance.i);

        Task.Run(() =>
        {
            Service<TestService>.CreateLocalServiceInstance();
            Assert.Equal(0, Service<TestService>.Instance.i);
            Service<TestService>.Instance.i = 3;
            Assert.Equal(3, Service<TestService>.Instance.i);
        }).WaitFor();
        Assert.Equal(42, Service<TestService>.Instance.i);

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
        async Task CopyContextInAsync()
#pragma warning restore CS1998 // Async method lacks 'await' operators and will run synchronously
        {
            Service<TestService>.CreateLocalServiceInstance();
            Service<TestService>.Instance.i = 4;
            Assert.Equal(4, Service<TestService>.Instance.i);
        }
        CopyContextInAsync().WaitFor();
        Assert.Equal(42, Service<TestService>.Instance.i);

        void CopyContextInSync()
        {
            Service<TestService>.CreateLocalServiceInstance();
            Service<TestService>.Instance.i = 4;
            Assert.Equal(4, Service<TestService>.Instance.i);
        }
        CopyContextInSync();
        Assert.Equal(4, Service<TestService>.Instance.i);

        Task.Run(() =>
        {
            Service<TestService>.Instance.i = 5;
            Assert.Equal(5, Service<TestService>.Instance.i);
        }).Wait();
        Assert.Equal(5, Service<TestService>.Instance.i);
    }

    //[Fact]
    [Fact(Skip = "Cant run in parallel")]
    public void ServicesWithDefaultConstructorDontNeedInit()
    {
        using var testContext = TestHelper.PrepareTestContext();

        ServiceRegistry.AllowToSearchAssembly = false;            
        Assert.Throws<Exception>(() => Service<ITestService>.Instance);
        ServiceRegistry.AllowToSearchAssembly = true;
        Assert.NotNull(Service<ITestService>.Instance);

        TestService service = Service<TestService>.Instance;
        Assert.NotNull(service);
        Assert.NotNull(Service<ITestService>.Instance);
        Assert.NotEqual(service, Service<ITestService>.Instance);

        Service<ITestService>.Reset();
        Assert.Equal(service, Service<ITestService>.Instance);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void ResetRemovesAllInstances()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<TestService>.Init(_ => new TestService());
        var instance1 = Service<TestService>.Get();
        Service<TestService>.Set("A", new TestService { i = 2 });
        var namedInstance1 = Service<TestService>.Get("A");

        Service<TestService>.Reset();

        var instance2 = Service<TestService>.Get();
        var namedInstance2 = Service<TestService>.Get("A");

        Assert.NotSame(instance1, instance2);
        Assert.NotSame(namedInstance1, namedInstance2);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void SetAndGetWorkForNamedAndUnnamed()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var unnamed = new TestService { i = 10 };
        var named = new TestService { i = 20 };
        Service<TestService>.Set(unnamed);
        Service<TestService>.Set("X", named);

        Assert.Equal(10, Service<TestService>.Get().i);
        Assert.Equal(20, Service<TestService>.Get("X").i);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void DeleteRemovesService()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var instance1 = new TestService { i = 5 };
        Service<TestService>.Set(instance1);
        Service<TestService>.Delete();
        var instance2 = Service<TestService>.Get();
        Assert.NotSame(instance1, instance2);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void DeleteNamedRemovesOnlyNamedService()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var namedInstance1 = new TestService { i = 7 };
        Service<TestService>.Set("Y", namedInstance1);
        Service<TestService>.Delete("Y");
        var namedInstance2 = Service<TestService>.Get("Y");
        Assert.NotSame(namedInstance1, namedInstance2);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void MultipleNamedInstancesAreIndependent()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<TestService>.Set("A", new TestService { i = 1 });
        Service<TestService>.Set("B", new TestService { i = 2 });

        Assert.Equal(1, Service<TestService>.Get("A").i);
        Assert.Equal(2, Service<TestService>.Get("B").i);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void SettingConcreteForInterfaceWorks()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var concrete = new TestService { i = 42 };
        Service<ITestService>.Set(concrete);
        Assert.Equal(42, Service<ITestService>.Get().I);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void ThreadSafetyWithParallelAccess()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<TestService>.Init(_ => new TestService());
        var results = new System.Collections.Concurrent.ConcurrentBag<int>();
        var threads = new List<Thread>();

        for (int t = 0; t < 10; t++)
        {
            int value = t;
            var thread = new Thread(() =>
            {
                Service<TestService>.CreateLocalServiceInstance(new TestService { i = value });
                results.Add(Service<TestService>.Instance.i);
            });
            threads.Add(thread);
            thread.Start();
        }
        foreach (var thread in threads) thread.Join();

        var sortedResults = results.ToList();
        sortedResults.Sort();
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(i, sortedResults[i]);
        }

        Assert.False(TestHelper.HasAnyLogError());
    }
}

public class ServiceDisposalTests
{
    private class DisposableTestService : IDisposable
    {
        public static int DisposeCount = 0;
        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCount);
        }
    }

    //[Fact]
    [Fact(Skip = "Cant run in parallel")]
    public void ServiceInstance_IsAutomaticallyDisposed_WhenUnreferenced()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Arrange
        DisposableTestService.DisposeCount = 0;
        WeakReference weakRef = null;

        void CreateAndRelease()
        {
            var instance = new DisposableTestService();
            Service<DisposableTestService>.Set(instance);
            weakRef = new WeakReference(instance);
        }

        CreateAndRelease();

        // Remove strong references
        Service<DisposableTestService>.Delete();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Assert: WeakReference should be invalid, and Dispose should have been called
        Assert.False(weakRef.IsAlive);
        // Give some time for the finalizer queue to process
        Thread.Sleep(100);
        Assert.True(DisposableTestService.DisposeCount > 0);

        Assert.False(TestHelper.HasAnyLogError());
    }

    private class DeleteEmptyNameService { }

    [Fact]
    public void Delete_WithEmptyName_DeletesUnnamedInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var original = new DeleteEmptyNameService();
        Service<DeleteEmptyNameService>.Instance = original;
        Service<DeleteEmptyNameService>.Delete("");

        Assert.NotSame(original, Service<DeleteEmptyNameService>.Instance);
    }

    private class LocalNullNameService { }

    [Fact]
    public void CreateLocalServiceInstance_WithNullName_UsesUnnamedInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();

        _ = Service<LocalNullNameService>.Instance;
        var local = new LocalNullNameService();
        Service<LocalNullNameService>.CreateLocalServiceInstance(null, local);
        try
        {
            Assert.Same(local, Service<LocalNullNameService>.Instance);
        }
        finally
        {
            Service<LocalNullNameService>.ClearAllLocalServiceInstances(false);
        }
    }

    private class ConcurrentNamedLocalService { }

    [Fact]
    public void CreateLocalServiceInstance_ConcurrentFirstCallsForSameName_DoNotThrow()
    {
        using var testContext = TestHelper.PrepareTestContext();

        for (int round = 0; round < 100; round++)
        {
            string name = "concurrent" + round;
            var errors = new Exception[4];
            var threads = new Thread[errors.Length];
            using var barrier = new Barrier(threads.Length);
            for (int i = 0; i < threads.Length; i++)
            {
                int index = i;
                threads[i] = new Thread(() =>
                {
                    barrier.SignalAndWait();
                    try { Service<ConcurrentNamedLocalService>.CreateLocalServiceInstance(name); }
                    catch (Exception e) { errors[index] = e; }
                });
                threads[i].Start();
            }
            foreach (var thread in threads) thread.Join();

            Assert.All(errors, Assert.Null);
        }
        Service<ConcurrentNamedLocalService>.ClearAllLocalServiceInstances(false, true);
    }

    private class ConcurrentNamedGetDeleteService { }

    [Fact]
    public void NamedGetAndDelete_Concurrently_DoNotCorruptNameCache()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Exception error = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var threads = new Thread[4];
        for (int i = 0; i < threads.Length; i++)
        {
            int offset = i * 10;
            threads[i] = new Thread(() =>
            {
                try
                {
                    int n = 0;
                    while (!cts.IsCancellationRequested)
                    {
                        string name = "n" + (offset + n++ % 10);
                        Assert.NotNull(Service<ConcurrentNamedGetDeleteService>.Get(name));
                        Service<ConcurrentNamedGetDeleteService>.Delete(name);
                    }
                }
                catch (Exception e) { Interlocked.CompareExchange(ref error, e, null); }
            });
            threads[i].Start();
        }
        foreach (var thread in threads) thread.Join();

        Assert.Null(error);
    }

    public abstract class AbstractServiceWithPublicCtor
    {
        public AbstractServiceWithPublicCtor() { }
    }

    public class ConcreteServiceFromAbstract : AbstractServiceWithPublicCtor { }

    [Fact]
    public void AbstractServiceType_WithPublicConstructor_ResolvesConcreteImplementation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.IsType<ConcreteServiceFromAbstract>(Service<AbstractServiceWithPublicCtor>.Instance);
    }
}
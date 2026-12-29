using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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

    private class DefaultCtorService { }

    [Fact]
    public void ServicesWithDefaultConstructorDontNeedInit()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(Service<DefaultCtorService>.IsInitialized);
        Assert.NotNull(Service<DefaultCtorService>.Instance);
        Assert.Same(Service<DefaultCtorService>.Instance, Service<DefaultCtorService>.Instance);

        Assert.False(TestHelper.HasAnyLogError());
    }

    private interface IScannedService { }
    private class ScannedService : IScannedService { }

    [Fact]
    public void InterfaceService_IsResolvedByAssemblySearch_AndPrefersExistingInstanceAfterReset()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var viaInterface = Service<IScannedService>.Instance;
        Assert.IsType<ScannedService>(viaInterface);

        // The concrete type gets its own container, so it doesn't share the instance created for the interface.
        var concrete = Service<ScannedService>.Instance;
        Assert.NotSame(viaInterface, concrete);

        // Without own container, the interface resolves to the already existing compatible service.
        Service<IScannedService>.Reset();
        Assert.Same(concrete, Service<IScannedService>.Instance);

        Assert.False(TestHelper.HasAnyLogError());
    }

    private interface INoDefaultCtorService { int Value { get; } }
    private class NoDefaultCtorService : INoDefaultCtorService
    {
        public int Value { get; }
        public NoDefaultCtorService(int value) => Value = value;
    }

    [Fact]
    public void SetBeforeFirstGet_UsesInitFactory_ForTypesWithoutDefaultConstructor()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<INoDefaultCtorService>.Init(_ => new NoDefaultCtorService(1));
        Service<INoDefaultCtorService>.Set(new NoDefaultCtorService(2));
        Assert.Equal(2, Service<INoDefaultCtorService>.Instance.Value);

        // New local instances are created by the Init factory.
        Task.Run(() =>
        {
            ServiceRegistry.CreateLocalInstancesForAllServices();
            Assert.Equal(1, Service<INoDefaultCtorService>.Instance.Value);
        }).WaitFor();

        Assert.False(TestHelper.HasAnyLogError());
    }

    private interface IInitThenSetService { string Origin { get; } }
    private class InitThenSetService : IInitThenSetService
    {
        public string Origin { get; }
        public InitThenSetService() => Origin = "default constructor";
        public InitThenSetService(string origin) => Origin = origin;
    }

    [Fact]
    public void SetBeforeFirstGet_NewLocalInstancesUseInitFactory_NotDefaultConstructor()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<IInitThenSetService>.Init(_ => new InitThenSetService("factory"));
        Service<IInitThenSetService>.Set(new InitThenSetService("set"));
        Assert.Equal("set", Service<IInitThenSetService>.Instance.Origin);

        Task.Run(() =>
        {
            ServiceRegistry.CreateLocalInstancesForAllServices();
            Assert.Equal("factory", Service<IInitThenSetService>.Instance.Origin);
        }).WaitFor();

        Assert.False(TestHelper.HasAnyLogError());
    }

    private class ContainerInfoService { }

    private class NullableSetService { }

    [Fact]
    public void SetNull_DiscardsInstance_AndNextAccessCreatesNewOne()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var original = new NullableSetService();
        Service<NullableSetService>.Instance = original;
        Service<NullableSetService>.Instance = null;

        var recreated = Service<NullableSetService>.Instance;
        Assert.NotNull(recreated);
        Assert.NotSame(original, recreated);

        Assert.False(TestHelper.HasAnyLogError());
    }

    private class NamedFactoryService
    {
        public string Name { get; }
        public NamedFactoryService(string name) => Name = name;
    }

    [Fact]
    public void InitFactory_ReceivesInstanceName()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<NamedFactoryService>.Init(name => new NamedFactoryService(name));

        Assert.True(Service<NamedFactoryService>.IsInitialized);
        Assert.Equal("", Service<NamedFactoryService>.Instance.Name);
        Assert.Equal("Alpha", Service<NamedFactoryService>.Get("Alpha").Name);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void GetAllRegisteredServices_ExposesContainerState()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var scoped = Service<ContainerInfoService>.Get("info");
        var container = ServiceRegistry.GetAllRegisteredServices()
            .Single(c => c.ServiceType == typeof(ContainerInfoService) && c.ServiceInstanceName == "info");

        Assert.Same(scoped, container.Instance);
        Assert.True(container.UsesLocalInstance);
        Assert.Null(container.GlobalInstance);
        Assert.Equal(typeof(ContainerInfoService), container.ServiceInstanceCreator.ServiceType);
        Assert.IsType<ContainerInfoService>(container.ServiceInstanceCreator.CreateServiceInstance<object>("info"));
        Assert.Null(container.ServiceInstanceCreator.CreateServiceInstance<string>("info"));

        container.CreateLocalServiceInstance();
        var local = Service<ContainerInfoService>.Get("info");
        Assert.NotSame(scoped, local);

        container.ClearAllLocalServiceInstances(useLocalInstanceAsGlobal: true);
        Assert.False(container.UsesLocalInstance);
        Assert.Same(local, container.GlobalInstance);
        Assert.Same(local, Service<ContainerInfoService>.Get("info"));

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
    // Instance-specific counters: a parallel test's scope may create further instances of the same type.
    private sealed class AutoDisposedService : IDisposable
    {
        public static readonly ConcurrentDictionary<int, int> DisposeCounts = new ConcurrentDictionary<int, int>();
        private static int nextId;
        public readonly int id = Interlocked.Increment(ref nextId);
        public void Dispose() => DisposeCounts.AddOrUpdate(id, 1, (_, count) => count + 1);
    }

    private sealed class RepeatedlySetDisposableService : IDisposable
    {
        public static readonly ConcurrentDictionary<int, int> DisposeCounts = new ConcurrentDictionary<int, int>();
        private static int nextId;
        public readonly int id = Interlocked.Increment(ref nextId);
        public void Dispose() => DisposeCounts.AddOrUpdate(id, 1, (_, count) => count + 1);
    }

    // Runs the action on a thread without the caller's execution context, so no local service scope (e.g. of the
    // test context) keeps the service instance alive.
    private static void RunWithoutServiceScope(Action action)
    {
        Exception error = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception e) { error = e; }
            });
            thread.Start();
        }
        thread.Join();
        if (error != null) throw new Exception("Action failed", error);
    }

    // A parallel test creating a scope at the wrong moment can keep the released container alive for a while, so retry.
    private static bool CollectGarbageUntil(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (condition()) return true;
            if (timer.Elapsed > TimeSpan.FromSeconds(10)) return false;
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void ServiceInstance_IsAutomaticallyDisposed_WhenUnreferenced()
    {
        using var testContext = TestHelper.PrepareTestContext();

        int id = 0;
        WeakReference weakRef = null;
        RunWithoutServiceScope(() =>
        {
            var instance = new AutoDisposedService();
            id = instance.id;
            weakRef = new WeakReference(instance);
            Service<AutoDisposedService>.Set(instance);
            Assert.Same(instance, Service<AutoDisposedService>.Instance);
            Service<AutoDisposedService>.Delete();
        });

        Assert.True(CollectGarbageUntil(() => AutoDisposedService.DisposeCounts.ContainsKey(id)));
        Assert.False(weakRef.IsAlive);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void ServiceInstance_SetRepeatedly_IsDisposedOnlyOnce()
    {
        using var testContext = TestHelper.PrepareTestContext();

        int id = 0;
        RunWithoutServiceScope(() =>
        {
            var instance = new RepeatedlySetDisposableService();
            id = instance.id;
            Service<RepeatedlySetDisposableService>.Set(instance);
            Service<RepeatedlySetDisposableService>.Set(instance);
            Service<RepeatedlySetDisposableService>.Set("", instance);
            Service<RepeatedlySetDisposableService>.Instance = instance;
            Service<RepeatedlySetDisposableService>.Delete();
        });

        Assert.True(CollectGarbageUntil(() => RepeatedlySetDisposableService.DisposeCounts.ContainsKey(id)));
        // All destructors of an object run within the same finalization, so the count is final here.
        Assert.Equal(1, RepeatedlySetDisposableService.DisposeCounts[id]);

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

/// <summary>
/// Tests that change global <see cref="ServiceRegistry"/> settings must run in this collection:
/// it is never executed in parallel with any other test, so no other test observes the changed settings.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ServiceRegistryGlobalStateCollection
{
    public const string Name = "ServiceRegistry global state";
}

[Collection(ServiceRegistryGlobalStateCollection.Name)]
public class ServiceRegistryGlobalSettingsTests
{
    private interface INotSearchedService { }
    private class NotSearchedService : INotSearchedService { }

    [Fact]
    public void AllowToSearchAssembly_False_PreventsResolvingImplementationsByAssemblySearch()
    {
        using var testContext = TestHelper.PrepareTestContext();

        try
        {
            ServiceRegistry.AllowToSearchAssembly = false;
            Assert.False(Service<INotSearchedService>.IsInitialized);
            Assert.Throws<Exception>(() => Service<INotSearchedService>.Instance);
        }
        finally
        {
            ServiceRegistry.AllowToSearchAssembly = true;
        }

        Assert.True(Service<INotSearchedService>.IsInitialized);
        Assert.IsType<NotSearchedService>(Service<INotSearchedService>.Instance);

        Assert.False(TestHelper.HasAnyLogError());
    }
}

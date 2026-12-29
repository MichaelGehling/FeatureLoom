using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.DependencyInversion;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/DependencyInversion/README.md.</summary>
/// <remarks>Factories registered via Init are global, so every snippet that calls Init uses its own service types.</remarks>
public class DependencyInversionGuideTests
{
    public class Settings
    {
        public TimeSpan Timeout { get; set; }
    }

    public interface IClock
    {
        DateTime Now { get; }
    }

    public class SystemClock : IClock
    {
        public DateTime Now => AppTime.Now;
    }

    public interface IConnection
    {
        string Name { get; }
    }

    public class Connection : IConnection
    {
        public Connection(string name) => Name = name;
        public string Name { get; }
    }

    public interface IPrinter { }

    public class Printer : IPrinter { }

    public interface IParser { }

    public class JsonParser : IParser { }

    public class FakeParser : IParser { }

    public class Cache : IDisposable
    {
        public void Dispose() { }
    }

    [Fact]
    public void QuickStart_InstanceAndInit()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<Settings>.Instance.Timeout = 5.Seconds();
        TimeSpan timeout = Service<Settings>.Instance.Timeout;

        Service<IClock>.Init(_ => new SystemClock());
        IClock clock = Service<IClock>.Instance;

        Assert.Equal(5.Seconds(), timeout);
        Assert.IsType<SystemClock>(clock);
        Assert.Same(clock, Service<IClock>.Instance);
    }

    [Fact]
    public void GettingAndSetting_NamedInstancesDeleteAndReset()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<Settings>.Set(new Settings { Timeout = 2.Seconds() });
        Settings backup = Service<Settings>.Get("backup");
        Assert.Equal(2.Seconds(), Service<Settings>.Instance.Timeout);
        Assert.NotSame(Service<Settings>.Instance, backup);

        Service<Settings>.Delete("backup");
        Assert.NotSame(backup, Service<Settings>.Get("backup"));

        var unnamed = Service<Settings>.Instance;
        Service<Settings>.Reset();
        Assert.NotSame(unnamed, Service<Settings>.Instance);
    }

    [Fact]
    public void Initialization_FactoryGetsInstanceName()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<IConnection>.Init(name => new Connection(name == "" ? "default" : name));
        IConnection main = Service<IConnection>.Instance;
        IConnection backup = Service<IConnection>.Get("backup");
        bool ready = Service<IConnection>.IsInitialized;

        Assert.Equal("default", main.Name);
        Assert.Equal("backup", backup.Name);
        Assert.True(ready);
    }

    [Fact]
    public void Initialization_InterfaceReusesExistingService()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Printer concrete = Service<Printer>.Instance;
        IPrinter viaInterface = Service<IPrinter>.Instance;

        Assert.Same(concrete, viaInterface);
    }

    [Fact]
    public async Task LocalScopes_ScopeInTaskDoesNotAffectCaller()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<Settings>.Instance.Timeout = 5.Seconds();
        TimeSpan inside = default;
        await Task.Run(() =>
        {
            ServiceRegistry.CreateLocalInstancesForAllServices();
            Service<Settings>.Instance.Timeout = 1.Seconds();
            inside = Service<Settings>.Instance.Timeout;
        });
        TimeSpan outside = Service<Settings>.Instance.Timeout;

        Assert.Equal(1.Seconds(), inside);
        Assert.Equal(5.Seconds(), outside);
    }

    [Fact]
    public void LocalScopes_SingleServiceOverrideAndDiagnostics()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<Settings>.CreateLocalServiceInstance(new Settings { Timeout = 3.Seconds() });
        TimeSpan local = Service<Settings>.Instance.Timeout;
        Assert.Equal(3.Seconds(), local);

        var container = ServiceRegistry.GetAllRegisteredServices().Single(s => s.ServiceType == typeof(Settings) && s.ServiceInstanceName == "");
        Assert.True(container.UsesLocalInstance);

        Service<Settings>.ClearAllLocalServiceInstances(useLocalInstanceAsGlobal: false);
        Assert.NotEqual(3.Seconds(), Service<Settings>.Instance.Timeout);
    }

    [Fact]
    public void Factory_OverrideReplacesCreation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        IParser parser = Factory.Create<IParser>(() => new JsonParser());
        Assert.IsType<JsonParser>(parser);

        Factory.Override<IParser>(() => new FakeParser());
        parser = Factory.Create<IParser>(() => new JsonParser());
        Assert.IsType<FakeParser>(parser);

        Factory.RemoveOverride<IParser>();
        Assert.IsType<JsonParser>(Factory.Create<IParser>(() => new JsonParser()));

        Assert.True(Factory.TryCreateFromType(typeof(JsonParser), out object created));
        Assert.IsType<JsonParser>(created);
    }

    [Fact]
    public void Disposal_SetAndDelete()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var cache = new Cache();
        Service<Cache>.Set(cache);
        Assert.Same(cache, Service<Cache>.Instance);

        Service<Cache>.Delete();
        Assert.NotSame(cache, Service<Cache>.Instance);
    }
}

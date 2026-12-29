using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Synchronization;
using System;
using System.Threading.Tasks;
using Xunit;
using System.Linq;

namespace FeatureLoom.DependencyInversion;

public class FactoryTests
{

    public interface ITest
    {
        string TestString { get; }
    }

    public class A : ITest
    {
        public string TestString => "A";
    }

    public class B : ITest
    {
        string s = "B";

        public B()
        {
        }

        public B(string s)
        {
            this.s = s;
        }

        public string TestString => s;
    }


    [Fact]
    public void FactoryCanBeOverriden()
    {
        using var testContext = TestHelper.PrepareTestContext();

        ITest testObj = Factory.Create<ITest>(() => new A());
        Assert.NotNull(testObj);
        Assert.Equal("A", testObj.TestString);

        Factory.Override<ITest>(() => new B());
        testObj = Factory.Create<ITest>(() => new A());
        Assert.NotNull(testObj);
        Assert.Equal("B", testObj.TestString);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void FactoryCanUseDefaultConstructor()
    {
        using var testContext = TestHelper.PrepareTestContext();

        B testObj = Factory.Create<B>();
        Assert.NotNull(testObj);
        Assert.Equal("B", testObj.TestString);

        Factory.Override<B>(() => new B("X"));
        testObj = Factory.Create<B>(() => new B());
        Assert.NotNull(testObj);
        Assert.Equal("X", testObj.TestString);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void OverrideCanBeRemoved()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Factory.Override<ITest>(() => new B());
        ITest testObj = Factory.Create<ITest>(() => new A());
        Assert.NotNull(testObj);
        Assert.Equal("B", testObj.TestString);

        Factory.RemoveOverride<ITest>();
        testObj = Factory.Create<ITest>(() => new A());
        Assert.NotNull(testObj);
        Assert.Equal("A", testObj.TestString);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void TryCreateFromType_CreatesInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();

        bool result = Factory.TryCreateFromType(typeof(B), out object instance);
        Assert.True(result);
        Assert.NotNull(instance);
        Assert.IsType<B>(instance);
        Assert.Equal("B", ((B)instance).TestString);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void TryCreateFromType_WithSimplifiedName_CreatesInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string typeName = typeof(B).FullName;
        bool result = Factory.TryCreateFromType(typeName, out object instance);
        Assert.True(result);
        Assert.NotNull(instance);
        Assert.IsType<B>(instance);

        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void Override_WithNull_RemovesOverride()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Factory.Override<ITest>(() => new B());
        ITest testObj = Factory.Create<ITest>(() => new A());
        Assert.Equal("B", testObj.TestString);

        Factory.Override<ITest>(null); // Should remove override
        testObj = Factory.Create<ITest>(() => new A());
        Assert.Equal("A", testObj.TestString);

        Assert.False(TestHelper.HasAnyLogError());
    }

    // Dedicated types per test: overrides are per type, so other tests can't influence the tested state.
    public class ReOverrideTarget
    {
        public string Value { get; } = "default";
        public ReOverrideTarget() { }
        public ReOverrideTarget(string value) => Value = value;
    }

    [Fact]
    public void OverrideAfterRemoveOverride_CanBeRemovedAgain()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Factory.Override(() => new ReOverrideTarget("first"));
        Factory.RemoveOverride<ReOverrideTarget>();
        Factory.Override(() => new ReOverrideTarget("second"));
        Assert.Equal("second", Factory.Create<ReOverrideTarget>().Value);

        Factory.RemoveOverride<ReOverrideTarget>();
        Assert.Equal("default", Factory.Create<ReOverrideTarget>().Value);
        Assert.True(Factory.TryCreateFromType(typeof(ReOverrideTarget), out var instance));
        Assert.Equal("default", ((ReOverrideTarget)instance).Value);

        Assert.False(TestHelper.HasAnyLogError());
    }

    public class TypeOverrideTarget
    {
        public string Value { get; } = "default";
        public TypeOverrideTarget() { }
        public TypeOverrideTarget(string value) => Value = value;
    }

    [Fact]
    public void TryCreateFromType_UsesOverride_WithoutPriorCreateCall()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Factory.Override(() => new TypeOverrideTarget("override"));

        Assert.True(Factory.TryCreateFromType(typeof(TypeOverrideTarget), out var instance));
        Assert.Equal("override", ((TypeOverrideTarget)instance).Value);

        Assert.False(TestHelper.HasAnyLogError());
    }

    public class ScopedOverrideTarget
    {
        public string Value { get; } = "default";
        public ScopedOverrideTarget() { }
        public ScopedOverrideTarget(string value) => Value = value;
    }

    [Fact]
    public void Override_InNestedScope_DoesNotAffectOuterScope()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal("default", Factory.Create<ScopedOverrideTarget>().Value);

        Task.Run(() =>
        {
            ServiceRegistry.CreateLocalInstancesForAllServices();
            Factory.Override(() => new ScopedOverrideTarget("nested"));
            Assert.Equal("nested", Factory.Create<ScopedOverrideTarget>().Value);
        }).WaitFor();

        Assert.Equal("default", Factory.Create<ScopedOverrideTarget>().Value);
        Assert.True(Factory.TryCreateFromType(typeof(ScopedOverrideTarget), out var instance));
        Assert.Equal("default", ((ScopedOverrideTarget)instance).Value);

        Assert.False(TestHelper.HasAnyLogError());
    }

    public class ValueOverrideTarget { }

    [Fact]
    public void Create_WithDefaultDelegate_UsesDelegateWithoutOverride()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var expected = new ValueOverrideTarget();
        Assert.Same(expected, Factory.Create(() => expected));
        Assert.False(Factory.TryCreateFromType((Type)null, out var instance));
        Assert.Null(instance);
        Assert.False(Factory.TryCreateFromType(typeof(IDisposable), out _));

        Assert.False(TestHelper.HasAnyLogError());
    }
}
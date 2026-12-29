using System;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Helpers;

public class LazyValueVariantsTests
{
    private class Counter
    {
        public int Value;
        public Counter() => Value++;
    }

    [Fact]
    public void LazyValue_CreatesOnceAndResets()
    {
        var lazy = new LazyValue<Counter>();
        var first = lazy.Obj;
        var second = lazy.Obj;
        Assert.Same(first, second);
        Assert.True(lazy.Exists);

        lazy.RemoveObj();
        Assert.False(lazy.Exists);

        var third = lazy.Obj;
        Assert.NotSame(first, third);
        Assert.True(lazy.Exists);
    }

    [Fact]
    public void LazyValue_ImplicitConversionWorks()
    {
        var counter = new Counter();
        LazyValue<Counter> lazy = counter;
        Assert.Same(counter, lazy.Obj);

        Counter direct = lazy;
        Assert.Same(counter, direct);
    }

    [Fact]
    public void LazyFactoryValue_CreatesOnceAndResets_WithFactoryClearing()
    {
        int factoryCalls = 0;
        var lazy = new LazyFactoryValue<Counter>(() => { factoryCalls++; return new Counter(); }, clearFactoryAfterConstruction: true);

        var first = lazy.Obj;
        Assert.Equal(1, factoryCalls);
        Assert.True(lazy.Exists);

        lazy.RemoveObj();
        Assert.False(lazy.Exists);

        Assert.Throws<InvalidOperationException>(() => { var _ = lazy.Obj; });
    }

    [Fact]
    public void LazyFactoryValue_CreatesOnceAndResets_WithoutFactoryClearing()
    {
        int factoryCalls = 0;
        var lazy = new LazyFactoryValue<Counter>(() => { factoryCalls++; return new Counter(); }, clearFactoryAfterConstruction: false);

        var first = lazy.Obj;
        Assert.Equal(1, factoryCalls);
        Assert.True(lazy.Exists);

        lazy.RemoveObj();
        Assert.False(lazy.Exists);

        var second = lazy.Obj;
        Assert.Equal(2, factoryCalls);
        Assert.True(lazy.Exists);
        Assert.NotSame(first, second);
    }

    [Fact]
    public void LazyFactoryValue_ThreadSafeInitialization()
    {
        int factoryCalls = 0;
        var lazy = new LazyFactoryValue<Counter>(() => { Interlocked.Increment(ref factoryCalls); return new Counter(); }, threadSafe: true);

        Counter[] results = new Counter[10];
        Parallel.For(0, 10, i => results[i] = lazy.Obj);

        // The factory may be called multiple times, but all results must be the same instance
        Assert.True(factoryCalls >= 1);
        Assert.All(results, c => Assert.Same(results[0], c));
    }

    [Fact]
    public void LazyFactoryValue_NonThreadSafeInitialization()
    {
        int factoryCalls = 0;
        var lazy = new LazyFactoryValue<Counter>(() => { factoryCalls++; return new Counter(); }, threadSafe: false, clearFactoryAfterConstruction: false);

        // Simulate sequential access (not thread-safe)
        var first = lazy.Obj;
        lazy.RemoveObj();
        var second = lazy.Obj;

        Assert.Equal(2, factoryCalls);
        Assert.NotSame(first, second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LazyFactoryValue_SetObj_KeepsAnExistingValue(bool threadSafe)
    {
        var lazy = new LazyFactoryValue<Counter>(() => new Counter(), threadSafe, clearFactoryAfterConstruction: false);
        Assert.Equal(threadSafe, lazy.ThreadSafe);
        Assert.False(lazy.ClearFactoryAfterConstruction);

        var provided = new Counter();
        lazy.SetObj(provided);
        Assert.Same(provided, lazy.ObjIfExists);

        lazy.SetObj(new Counter());
        Assert.Same(provided, lazy.Obj);

        // The factory was kept, so the value can be re-created after removal.
        lazy.RemoveObj();
        Assert.Null(lazy.ObjIfExists);
        Assert.NotNull(lazy.Obj);
    }

    [Fact]
    public void LazyFactoryValue_SetObjWithFactoryClearing_PreventsRecreation()
    {
        var lazy = new LazyFactoryValue<Counter>(() => new Counter());
        lazy.ThreadSafe = false;
        lazy.ClearFactoryAfterConstruction = true;

        lazy.SetObj(new Counter());
        lazy.RemoveObj();

        Assert.Throws<InvalidOperationException>(() => lazy.Obj);
    }

    [Fact]
    public void LazyFactoryValue_Setter_ReplacesValueAndFactory()
    {
        var lazy = new LazyFactoryValue<Counter>(() => new Counter(), clearFactoryAfterConstruction: false);
        Assert.NotNull(lazy.Obj);
        var replacement = new Counter();

        lazy.Obj = replacement;
        Assert.Same(replacement, lazy.Obj);

        lazy.RemoveObj();
        Assert.Throws<InvalidOperationException>(() => lazy.Obj);
        Assert.Throws<ArgumentNullException>(() => new LazyFactoryValue<Counter>(null));
    }

    [Fact]
    public void LazyFactoryValue_ConcurrentFirstAccessWithFactoryClearing_NeverFails()
    {
        // Regression: a reader that saw no value yet could find the factory already cleared by the winning thread and throw.
        const int rounds = 2000;
        int threadCount = Math.Max(2, Math.Min(4, Environment.ProcessorCount));
        var lazies = new LazyFactoryValue<object>[rounds];
        for (int i = 0; i < rounds; i++) lazies[i] = new LazyFactoryValue<object>(() => new object());
        var arrived = new int[rounds];
        int failures = 0;

        var threads = new Thread[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            threads[t] = new Thread(() =>
            {
                for (int i = 0; i < rounds; i++)
                {
                    // Spin barrier per round, so all threads hit the same uninitialized instance together.
                    Interlocked.Increment(ref arrived[i]);
                    var spinWait = new SpinWait();
                    while (Volatile.Read(ref arrived[i]) < threadCount) spinWait.SpinOnce();

                    try
                    {
                        if (lazies[i].Obj == null) Interlocked.Increment(ref failures);
                    }
                    catch
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            });
            threads[t].Start();
        }
        foreach (var thread in threads) thread.Join();

        Assert.Equal(0, failures);
    }

    [Fact]
    public void LazyUnsafeValue_CreatesOnceAndResets()
    {
        var lazy = new LazyUnsafeValue<Counter>();
        var first = lazy.Obj;
        var second = lazy.Obj;
        Assert.Same(first, second);
        Assert.True(lazy.Exists);

        lazy.RemoveObj();
        Assert.False(lazy.Exists);

        var third = lazy.Obj;
        Assert.NotSame(first, third);
        Assert.True(lazy.Exists);
    }

    [Fact]
    public void LazyUnsafeValue_ImplicitConversionWorks()
    {
        var counter = new Counter();
        LazyUnsafeValue<Counter> lazy = counter;
        Assert.Same(counter, lazy.Obj);

        Counter direct = lazy;
        Assert.Same(counter, direct);
    }
}
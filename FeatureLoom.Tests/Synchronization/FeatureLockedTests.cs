using FeatureLoom.Synchronization;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;

namespace FeatureLoom.Synchronization;

public class FeatureLockedTests
{
    private class TestClass
    {
        public int Value;
    }

    [Fact]
    public void UseWriteLocked_AllowsExclusiveAccess()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        using (locked.UseWriteLocked(out var obj))
        {
            obj.Value = 42;
        }
        Assert.Equal(42, locked.GetUnlocked().Value);
    }

    [Fact]
    public void UseReadLocked_AllowsReadAccess()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 99 });
        using (locked.UseReadLocked(out var obj))
        {
            Assert.Equal(99, obj.Value);
        }
    }

    [Fact]
    public void TryUseWriteLocked_ReturnsFalseIfAlreadyLocked()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        using (locked.UseWriteLocked(out var obj))
        {
            var result = locked.TryUseWriteLocked(out var handle, out var obj2);
            Assert.False(result);
            Assert.Null(obj2);
        }
    }

    [Fact]
    public void TryUseReadLocked_ReturnsTrueIfNotLocked()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        var result = locked.TryUseReadLocked(out var handle, out var obj);
        Assert.True(result);
        Assert.NotNull(obj);
        handle.Dispose();
    }

    [Fact]
    public async Task UseWriteLockedAsync_ProvidesExclusiveAccess()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        var (handle, obj) = await locked.UseWriteLockedAsync();
        obj.Value = 123;
        handle.Dispose();
        Assert.Equal(123, locked.GetUnlocked().Value);
    }

    [Fact]
    public async Task UseReadLockedAsync_ProvidesReadAccess()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 55 });
        var (handle, obj) = await locked.UseReadLockedAsync();
        Assert.Equal(55, obj.Value);
        handle.Dispose();
    }

    [Fact]
    public async Task UseLockedAsync_ExecutesDelegate()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        await locked.UseLockedAsync(obj =>
        {
            obj.Value = 77;
            return Task.CompletedTask;
        });
        Assert.Equal(77, locked.GetUnlocked().Value);
    }

    [Fact]
    public void UseLocked_ExecutesDelegate()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        locked.UseLocked(obj => obj.Value = 88);
        Assert.Equal(88, locked.GetUnlocked().Value);
    }

    [Fact]
    public void Set_ChangesValue()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        locked.Set(new TestClass { Value = 999 });
        Assert.Equal(999, locked.GetUnlocked().Value);
    }

    [Fact]
    public void IsLocked_ReflectsLockState()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        Assert.False(locked.IsLocked);
        var handle = locked.UseWriteLocked(out var obj);
        Assert.True(locked.IsLocked);
        handle.Dispose();
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public void UseReentrantWriteLocked_AllowsReentrancy()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        locked.UseReentrantWriteLocked(obj =>
        {
            obj.Value = 111;
            locked.UseReentrantWriteLocked(obj2 =>
            {
                obj2.Value = 222;
            });
        });
        Assert.Equal(222, locked.GetUnlocked().Value);
    }

    [Fact]
    public async Task UseReentrantWriteLockedAsync_AllowsReentrancyAsync()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        await locked.UseReentrantWriteLockedAsync(async obj =>
        {
            obj.Value = 444;
            await locked.UseReentrantWriteLockedAsync(obj2 =>
            {
                obj2.Value = 333;
                return Task.CompletedTask;
            });
        });
        Assert.Equal(333, locked.GetUnlocked().Value);
    }

    [Fact]
    public void UseReadLocked_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 10 });
        int result = locked.UseReadLocked(obj => obj.Value + 5);
        Assert.Equal(15, result);
    }

    [Fact]
    public void UseLocked_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 20 });
        int result = locked.UseLocked(obj => obj.Value * 2);
        Assert.Equal(40, result);
    }

    [Fact]
    public void UseReentrantReadLocked_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 30 });
        int result = locked.UseReentrantReadLocked(obj =>
        {
            return obj.Value + 1;
        });
        Assert.Equal(31, result);
    }

    [Fact]
    public void UseReentrantWriteLocked_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 40 });
        int result = locked.UseReentrantWriteLocked(obj =>
        {
            obj.Value += 2;
            return obj.Value;
        });
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task UseLockedAsync_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 50 });
        int result = await locked.UseLockedAsync(obj => Task.FromResult(obj.Value + 3));
        Assert.Equal(53, result);
    }

    [Fact]
    public async Task UseReadLockedAsync_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 60 });
        int result = await locked.UseReadLockedAsync(obj => Task.FromResult(obj.Value + 4));
        Assert.Equal(64, result);
    }

    [Fact]
    public async Task UseReentrantReadLockedAsync_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 70 });
        int result = await locked.UseReentrantReadLockedAsync(obj => Task.FromResult(obj.Value + 5));
        Assert.Equal(75, result);
    }

    [Fact]
    public async Task UseReentrantWriteLockedAsync_DelegateVariant()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 80 });
        int result = await locked.UseReentrantWriteLockedAsync(obj =>
        {
            obj.Value += 6;
            return Task.FromResult(obj.Value);
        });
        Assert.Equal(86, result);
    }

    [Fact]
    public void TryUseWriteLocked_Timeout_Success()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        bool result = locked.TryUseWriteLocked(TimeSpan.FromMilliseconds(100), out var handle, out var obj);
        Assert.True(result);
        obj.Value = 101;
        handle.Dispose();
        Assert.Equal(101, locked.GetUnlocked().Value);
    }

    [Fact]
    public void TryUseReadLocked_Timeout_Success()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 102 });
        bool result = locked.TryUseReadLocked(TimeSpan.FromMilliseconds(100), out var handle, out var obj);
        Assert.True(result);
        Assert.Equal(102, obj.Value);
        handle.Dispose();
    }

    [Fact]
    public async Task TryUseWriteLockedAsync_Timeout_Success()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass());
        var (success, handle, obj) = await locked.TryUseWriteLockedAsync(TimeSpan.FromMilliseconds(100));
        Assert.True(success);
        obj.Value = 103;
        handle.Dispose();
        Assert.Equal(103, locked.GetUnlocked().Value);
    }

    [Fact]
    public async Task TryUseReadLockedAsync_Timeout_Success()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 104 });
        var (success, handle, obj) = await locked.TryUseReadLockedAsync(TimeSpan.FromMilliseconds(100));
        Assert.True(success);
        Assert.Equal(104, obj.Value);
        handle.Dispose();
    }

    [Fact]
    public void TryUseLocked_Delegate_Immediate()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 105 });
        bool result = locked.TryUseLocked(obj => obj.Value = 106);
        Assert.True(result);
        Assert.Equal(106, locked.GetUnlocked().Value);
    }

    [Fact]
    public void TryUseLocked_Delegate_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 107 });
        bool result = locked.TryUseLocked(obj => obj.Value = 108, TimeSpan.FromMilliseconds(100));
        Assert.True(result);
        Assert.Equal(108, locked.GetUnlocked().Value);
    }

    [Fact]
    public async Task TryUseLockedAsync_Delegate_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 109 });
        bool result = await locked.TryUseLockedAsync(obj =>
        {
            obj.Value = 110;
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(100));
        Assert.True(result);
        Assert.Equal(110, locked.GetUnlocked().Value);
    }

    [Fact]
    public void TryUseReadLocked_Delegate_Immediate()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 111 });
        bool result = locked.TryUseReadLocked(obj => { var v = obj.Value; });
        Assert.True(result);
    }

    [Fact]
    public void TryUseReadLocked_Delegate_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 112 });
        bool result = locked.TryUseReadLocked(obj => { var v = obj.Value; }, TimeSpan.FromMilliseconds(100));
        Assert.True(result);
    }

    [Fact]
    public async Task TryUseReadLockedAsync_Delegate_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 113 });
        bool result = await locked.TryUseReadLockedAsync(obj =>
        {
            var v = obj.Value;
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(100));
        Assert.True(result);
    }

    [Fact]
    public void TryUseLocked_Delegate_WithResult()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 114 });
        bool result = locked.TryUseLocked(obj => obj.Value + 1, out int res);
        Assert.True(result);
        Assert.Equal(115, res);
    }

    [Fact]
    public void TryUseLocked_Delegate_WithResult_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 116 });
        bool result = locked.TryUseLocked(obj => obj.Value + 2, TimeSpan.FromMilliseconds(100), out int res);
        Assert.True(result);
        Assert.Equal(118, res);
    }

    [Fact]
    public async Task TryUseLockedAsync_Delegate_WithResult_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 119 });
        var (success, res) = await locked.TryUseLockedAsync(obj => Task.FromResult(obj.Value + 3), TimeSpan.FromMilliseconds(100));
        Assert.True(success);
        Assert.Equal(122, res);
    }

    [Fact]
    public void TryUseReadLocked_Delegate_WithResult()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 123 });
        bool result = locked.TryUseReadLocked(obj => obj.Value + 4, out int res);
        Assert.True(result);
        Assert.Equal(127, res);
    }

    [Fact]
    public void TryUseReadLocked_Delegate_WithResult_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 128 });
        bool result = locked.TryUseReadLocked(obj => obj.Value + 5, TimeSpan.FromMilliseconds(100), out int res);
        Assert.True(result);
        Assert.Equal(133, res);
    }

    [Fact]
    public async Task TryUseReadLockedAsync_Delegate_WithResult_Timeout()
    {
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 134 });
        var (success, res) = await locked.TryUseReadLockedAsync(obj => Task.FromResult(obj.Value + 6), TimeSpan.FromMilliseconds(100));
        Assert.True(success);
        Assert.Equal(140, res);
    }

    // Regression: the lazily created object was never stored (struct copy in LazyFactoryValue), so the factory ran on every access and changes got lost.
    [Fact]
    public void LazyFactory_IsCalledOnce_AndStateIsKept()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new FeatureLocked<TestClass>(() => { factoryCalls++; return new TestClass(); });
        Assert.Equal(0, factoryCalls);

        locked.UseLocked(obj => obj.Value = 5);
        Assert.Equal(5, locked.UseReadLocked(obj => obj.Value));
        using (locked.UseWriteLocked(out var obj)) Assert.Equal(5, obj.Value);
        Assert.Same(locked.GetUnlocked(), locked.GetUnlocked());
        Assert.Equal(1, factoryCalls);
    }

    // Regression: concurrent readers under the shared read lock could each create an own instance.
    [Fact]
    public void LazyFactory_ConcurrentFirstReaders_GetSameInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new FeatureLocked<TestClass>(() =>
        {
            Interlocked.Increment(ref factoryCalls);
            Thread.Sleep(100);
            return new TestClass();
        });

        const int readers = 4;
        using var barrier = new Barrier(readers);
        var results = new TestClass[readers];
        var threads = new Thread[readers];
        for (int i = 0; i < readers; i++)
        {
            int index = i;
            threads[i] = new Thread(() =>
            {
                barrier.SignalAndWait();
                results[index] = locked.UseReadLocked(obj => obj);
            }) { IsBackground = true };
            threads[i].Start();
        }
        foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(10)));

        Assert.Equal(1, factoryCalls);
        Assert.NotNull(results[0]);
        foreach (var result in results) Assert.Same(results[0], result);
    }

    // Regression: if the factory threw, the handle-based methods left the lock acquired forever.
    [Fact]
    public void LazyFactory_Throwing_ReleasesLock_AndIsRetried()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new FeatureLocked<TestClass>(() =>
        {
            if (++factoryCalls == 1) throw new InvalidOperationException("factory failed");
            return new TestClass { Value = 7 };
        });

        Assert.Throws<InvalidOperationException>(() => locked.UseWriteLocked(out _));
        Assert.False(locked.IsLocked);

        using (locked.UseReadLocked(out var obj)) Assert.Equal(7, obj.Value);
        Assert.Equal(2, factoryCalls);
    }

    [Fact]
    public async Task LazyFactory_Throwing_ReleasesLock_ForAsyncAndTryVariants()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new FeatureLocked<TestClass>(() =>
        {
            if (++factoryCalls <= 4) throw new InvalidOperationException("factory failed");
            return new TestClass { Value = 8 };
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => locked.UseWriteLockedAsync());
        Assert.False(locked.IsLocked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => locked.TryUseReadLockedAsync(TimeSpan.FromSeconds(1)));
        Assert.False(locked.IsLocked);
        Assert.Throws<InvalidOperationException>(() => locked.TryUseWriteLocked(out _, out _));
        Assert.False(locked.IsLocked);
        Assert.Throws<InvalidOperationException>(() => locked.UseLocked(obj => { }));
        Assert.False(locked.IsLocked);

        Assert.Equal(8, locked.UseReadLocked(obj => obj.Value));
        Assert.Equal(5, factoryCalls);
    }

    [Fact]
    public void LazyFactory_ReturningNull_IsNotCalledAgain()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new FeatureLocked<TestClass>(() => { factoryCalls++; return null; });

        Assert.Null(locked.GetUnlocked());
        Assert.Null(locked.UseReadLocked(obj => obj));
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public void Set_BeforeFirstAccess_DiscardsFactory()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new FeatureLocked<TestClass>(() => { factoryCalls++; return new TestClass { Value = 1 }; });

        locked.Set(new TestClass { Value = 2 });
        Assert.Equal(2, locked.GetUnlocked().Value);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void NullObject_IsProvidedAsNull()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>((TestClass)null);

        Assert.Null(locked.GetUnlocked());
        using (locked.UseWriteLocked(out var obj)) Assert.Null(obj);
        Assert.False(locked.IsLocked);

        locked.Set(new TestClass { Value = 3 });
        Assert.Equal(3, locked.GetUnlocked().Value);
        locked.Set(null);
        Assert.Null(locked.GetUnlocked());
    }

    [Fact]
    public void Constructor_NullFactory_Throws()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.Throws<ArgumentNullException>(() => new FeatureLocked<TestClass>((Func<TestClass>)null));
    }

    [Fact]
    public void TryVariants_FailWhileWriteLocked_AndDoNotExecuteDelegates()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 1 });
        var shortTimeout = TimeSpan.FromMilliseconds(20);
        bool executed = false;

        using (locked.UseWriteLocked(out _))
        {
            Assert.False(locked.TryUseWriteLocked(out var h1, out var o1));
            Assert.False(h1.IsActive);
            Assert.Null(o1);
            Assert.False(locked.TryUseReadLocked(out var h2, out var o2));
            Assert.False(h2.IsActive);
            Assert.Null(o2);
            Assert.False(locked.TryUseWriteLocked(shortTimeout, out _, out var o3));
            Assert.Null(o3);
            Assert.False(locked.TryUseReadLocked(shortTimeout, out _, out var o4));
            Assert.Null(o4);

            Assert.False(locked.TryUseLocked(obj => executed = true));
            Assert.False(locked.TryUseLocked(obj => { executed = true; return 1; }, out int r1));
            Assert.Equal(0, r1);
            Assert.False(locked.TryUseReadLocked(obj => executed = true));
            Assert.False(locked.TryUseReadLocked(obj => { executed = true; return 1; }, out int r2));
            Assert.Equal(0, r2);
            Assert.False(locked.TryUseReentrantReadLocked(obj => executed = true));
            Assert.False(locked.TryUseReentrantReadLocked(obj => { executed = true; return 1; }, out _));
            Assert.False(locked.TryUseReentrantWriteLocked(obj => executed = true));
            Assert.False(locked.TryUseReentrantWriteLocked(obj => { executed = true; return 1; }, out _));

            Assert.False(locked.TryUseLocked(obj => executed = true, shortTimeout));
            Assert.False(locked.TryUseLocked(obj => { executed = true; return 1; }, shortTimeout, out _));
            Assert.False(locked.TryUseReadLocked(obj => executed = true, shortTimeout));
            Assert.False(locked.TryUseReadLocked(obj => { executed = true; return 1; }, shortTimeout, out _));
            Assert.False(locked.TryUseReentrantReadLocked(obj => executed = true, shortTimeout));
            Assert.False(locked.TryUseReentrantReadLocked(obj => { executed = true; return 1; }, shortTimeout, out _));
            Assert.False(locked.TryUseReentrantWriteLocked(obj => executed = true, shortTimeout));
            Assert.False(locked.TryUseReentrantWriteLocked(obj => { executed = true; return 1; }, shortTimeout, out _));
        }

        Assert.False(executed);
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public async Task AsyncTryVariants_FailWhileWriteLocked_AndDoNotExecuteDelegates()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 1 });
        var shortTimeout = TimeSpan.FromMilliseconds(20);
        bool executed = false;
        Task Act(TestClass obj) { executed = true; return Task.CompletedTask; }
        Task<int> Func(TestClass obj) { executed = true; return Task.FromResult(1); }

        var handle = locked.UseWriteLocked(out _);
        try
        {
            var (s1, h1, o1) = await locked.TryUseWriteLockedAsync(shortTimeout).ConfiguredAwait();
            Assert.False(s1);
            Assert.False(h1.IsActive);
            Assert.Null(o1);
            var (s2, h2, o2) = await locked.TryUseReadLockedAsync(shortTimeout).ConfiguredAwait();
            Assert.False(s2);
            Assert.False(h2.IsActive);
            Assert.Null(o2);

            Assert.False(await locked.TryUseLockedAsync(Act, shortTimeout).ConfiguredAwait());
            Assert.False((await locked.TryUseLockedAsync(Func, shortTimeout).ConfiguredAwait()).Success);
            Assert.False(await locked.TryUseReadLockedAsync(Act, shortTimeout).ConfiguredAwait());
            Assert.False((await locked.TryUseReadLockedAsync(Func, shortTimeout).ConfiguredAwait()).Success);
            Assert.False(await locked.TryUseReentrantReadLockedAsync(Act, shortTimeout).ConfiguredAwait());
            Assert.False((await locked.TryUseReentrantReadLockedAsync(Func, shortTimeout).ConfiguredAwait()).Success);
            Assert.False(await locked.TryUseReentrantWriteLockedAsync(Act, shortTimeout).ConfiguredAwait());
            Assert.False((await locked.TryUseReentrantWriteLockedAsync(Func, shortTimeout).ConfiguredAwait()).Success);
        }
        finally
        {
            handle.Dispose();
        }

        Assert.False(executed);
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public void TryReentrantVariants_ReenterWithinReentrantLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass());
        var timeout = TimeSpan.FromSeconds(1);
        int calls = 0;

        locked.UseReentrantWriteLocked(outer =>
        {
            Assert.True(locked.TryUseReentrantWriteLocked(obj => calls++));
            Assert.True(locked.TryUseReentrantWriteLocked(obj => ++calls, out int r1));
            Assert.Equal(2, r1);
            Assert.True(locked.TryUseReentrantReadLocked(obj => calls++));
            Assert.True(locked.TryUseReentrantReadLocked(obj => ++calls, out int r2));
            Assert.Equal(4, r2);
            Assert.True(locked.TryUseReentrantWriteLocked(obj => calls++, timeout));
            Assert.True(locked.TryUseReentrantWriteLocked(obj => ++calls, timeout, out int r3));
            Assert.Equal(6, r3);
            Assert.True(locked.TryUseReentrantReadLocked(obj => calls++, timeout));
            Assert.True(locked.TryUseReentrantReadLocked(obj => ++calls, timeout, out int r4));
            Assert.Equal(8, r4);
            Assert.Equal(9, locked.UseReentrantReadLocked(obj => ++calls));
            Assert.Equal(10, locked.UseReentrantWriteLocked(obj => ++calls));
            // Non-reentrant variants must not enter.
            Assert.False(locked.TryUseLocked(obj => calls++));
            Assert.False(locked.TryUseReadLocked(obj => calls++));
        });

        Assert.Equal(10, calls);
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public async Task TryReentrantAsyncVariants_ReenterWithinReentrantLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 2 });
        var timeout = TimeSpan.FromSeconds(1);

        await locked.UseReentrantWriteLockedAsync(async outer =>
        {
            Assert.True(await locked.TryUseReentrantWriteLockedAsync(obj => { obj.Value++; return Task.CompletedTask; }, timeout).ConfiguredAwait());
            Assert.Equal((true, 3), await locked.TryUseReentrantWriteLockedAsync(obj => Task.FromResult(obj.Value), timeout).ConfiguredAwait());
            Assert.True(await locked.TryUseReentrantReadLockedAsync(obj => Task.CompletedTask, timeout).ConfiguredAwait());
            Assert.Equal((true, 3), await locked.TryUseReentrantReadLockedAsync(obj => Task.FromResult(obj.Value), timeout).ConfiguredAwait());
            Assert.Equal(3, await locked.UseReentrantReadLockedAsync(obj => Task.FromResult(obj.Value)).ConfiguredAwait());
            Assert.Equal(3, await locked.UseReentrantWriteLockedAsync(obj => Task.FromResult(obj.Value)).ConfiguredAwait());
        }).ConfiguredAwait();

        Assert.False(locked.IsLocked);
    }

    [Fact]
    public async Task AsyncDelegateVariants_ReturnResults_AndReleaseLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass { Value = 10 });

        await locked.UseWriteLockedAsync(obj => { obj.Value++; return Task.CompletedTask; }).ConfiguredAwait();
        Assert.Equal(11, await locked.UseWriteLockedAsync(obj => Task.FromResult(obj.Value)).ConfiguredAwait());
        Assert.Equal(11, await locked.UseLockedAsync(obj => Task.FromResult(obj.Value)).ConfiguredAwait());
        Assert.Equal(11, await locked.UseReadLockedAsync(obj => Task.FromResult(obj.Value)).ConfiguredAwait());
        await locked.UseReadLockedAsync(obj => Task.CompletedTask).ConfiguredAwait();
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public void DelegateVariants_ReleaseLock_WhenDelegateThrows()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass());

        Assert.Throws<InvalidOperationException>(() => locked.UseLocked(obj => throw new InvalidOperationException()));
        Assert.False(locked.IsLocked);
        Assert.Throws<InvalidOperationException>(() => locked.UseReadLocked<int>(obj => throw new InvalidOperationException()));
        Assert.False(locked.IsLocked);
        Assert.Throws<InvalidOperationException>(() => locked.TryUseReentrantWriteLocked(obj => throw new InvalidOperationException()));
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public void ReadLocks_AreShared_WriteLockIsExclusive()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new FeatureLocked<TestClass>(new TestClass());

        using (locked.UseReadLocked(out var first))
        {
            Assert.True(locked.TryUseReadLocked(out var secondHandle, out var second));
            Assert.Same(first, second);
            secondHandle.Dispose();
            Assert.False(locked.TryUseWriteLocked(out _, out _));
        }
        Assert.False(locked.IsLocked);
    }
}

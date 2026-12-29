using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Synchronization;

public class MicroLockedTests
{
    class TestClass
    {
        public int Value { get; set; }
    }

    [Fact]
    public void EagerInitialization_ReturnsObject()
    {
        var obj = new TestClass { Value = 42 };
        var locked = new MicroLocked<TestClass>(obj);

        using (locked.UseReadLocked(out var readObj))
        {
            Assert.Equal(42, readObj.Value);
        }
    }

    [Fact]
    public void LazyInitialization_CreatesObjectOnFirstAccess()
    {
        bool factoryCalled = false;
        var locked = new MicroLocked<TestClass>(() =>
        {
            factoryCalled = true;
            return new TestClass { Value = 99 };
        });

        Assert.False(factoryCalled);
        using (locked.UseReadLocked(out var obj))
        {
            Assert.True(factoryCalled);
            Assert.Equal(99, obj.Value);
        }
    }

    [Fact]
    public void Set_ReplacesObject()
    {
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 1 });
        locked.Set(new TestClass { Value = 2 });

        using (locked.UseReadLocked(out var obj))
        {
            Assert.Equal(2, obj.Value);
        }
    }

    [Fact]
    public void UseLocked_ExecutesAction()
    {
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 0 });
        locked.UseLocked(obj => obj.Value = 123);

        using (locked.UseReadLocked(out var obj))
        {
            Assert.Equal(123, obj.Value);
        }
    }

    [Fact]
    public void UseLocked_ReturnsResult()
    {
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 55 });
        int result = locked.UseLocked(obj => obj.Value * 2);
        Assert.Equal(110, result);
    }

    [Fact]
    public void TryUseWriteLocked_Succeeds()
    {
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 7 });
        Assert.True(locked.TryUseLocked(out var handle, out var obj));
        using (handle)
        {
            obj.Value = 8;
        }
        using (locked.UseReadLocked(out var readObj))
        {
            Assert.Equal(8, readObj.Value);
        }
    }

    [Fact]
    public void TryUseReadLocked_Succeeds()
    {
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 7 });
        Assert.True(locked.TryUseReadLocked(out var handle, out var obj));
        using (handle)
        {
            Assert.Equal(7, obj.Value);
        }
    }

    [Fact]
    public void GetUnlocked_ReturnsObjectWithoutLock()
    {
        var obj = new TestClass { Value = 42 };
        var locked = new MicroLocked<TestClass>(obj);
        Assert.Equal(42, locked.GetUnlocked().Value);
    }

    [Fact]
    public void UseReadLocked_AllowsLinqMaterialization()
    {
        var locked = new MicroLocked<List<int>>(new List<int> { 1, 2, 3, 4 });
        List<int> evens;
        using (locked.UseReadLocked(out var list))
        {
            evens = list.Where(x => x % 2 == 0).ToList();
        }
        Assert.Equal(new[] { 2, 4 }, evens);
    }

    [Fact]
    public void ThreadSafety_AllowsConcurrentReadsAndWrites()
    {
        var locked = new MicroLocked<List<int>>(new List<int>());
        int writeCount = 0;
        int readCount = 0;
        var cts = new CancellationTokenSource();
        var writeTask = Task.Run(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                locked.UseLocked(list => list.Add(1));
                Interlocked.Increment(ref writeCount);
            }
        });
        var readTask = Task.Run(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                locked.UseReadLocked(list => { var _ = list.Count; });
                Interlocked.Increment(ref readCount);
            }
        });

        Thread.Sleep(200);
        cts.Cancel();
        Task.WaitAll(writeTask, readTask);

        Assert.True(writeCount > 0);
        Assert.True(readCount > 0);
    }

    // Regression: the lazily created object was never stored (struct copy in LazyFactoryValue), so the factory ran on every access and changes got lost.
    [Fact]
    public void LazyFactory_IsCalledOnce_AndStateIsKept()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new MicroLocked<TestClass>(() => { factoryCalls++; return new TestClass(); });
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
        var locked = new MicroLocked<TestClass>(() =>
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
        var locked = new MicroLocked<TestClass>(() =>
        {
            if (++factoryCalls <= 4) throw new InvalidOperationException("factory failed");
            return new TestClass { Value = 7 };
        });

        Assert.Throws<InvalidOperationException>(() => locked.UseWriteLocked(out _));
        Assert.False(locked.IsLocked);
        Assert.Throws<InvalidOperationException>(() => locked.UseReadLocked(out _));
        Assert.False(locked.IsLocked);

        // The handle handed out via the out parameter must be deactivated, so disposing it cannot release a foreign lock.
        MicroLock.LockHandle writeHandle = default;
        Assert.Throws<InvalidOperationException>(() => locked.TryUseLocked(out writeHandle, out _));
        Assert.False(locked.IsLocked);
        Assert.False(writeHandle.IsActive);
        MicroLock.LockHandle readHandle = default;
        Assert.Throws<InvalidOperationException>(() => locked.TryUseReadLocked(out readHandle, out _));
        Assert.False(locked.IsLocked);
        Assert.False(readHandle.IsActive);

        using (locked.UseReadLocked(out var obj)) Assert.Equal(7, obj.Value);
        Assert.Equal(5, factoryCalls);
    }

    [Fact]
    public void LazyFactory_Throwing_InDelegateVariants_ReleasesLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new MicroLocked<TestClass>(() => throw new InvalidOperationException("factory failed"));

        Assert.Throws<InvalidOperationException>(() => locked.UseLocked(obj => { }));
        Assert.Throws<InvalidOperationException>(() => locked.UseReadLocked(obj => obj.Value));
        Assert.Throws<InvalidOperationException>(() => locked.TryUseLocked(obj => { }, TimeSpan.FromSeconds(1)));
        Assert.Throws<InvalidOperationException>(() => locked.TryUseReadLocked(obj => obj.Value, out _));
        Assert.Throws<InvalidOperationException>(() => locked.GetUnlocked());
        Assert.False(locked.IsLocked);
    }

    // Regression: a null object made every access throw InvalidOperationException ("Factory was already cleared").
    [Fact]
    public void NullObject_IsAllowed()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new MicroLocked<TestClass>((TestClass)null);
        Assert.Null(locked.GetUnlocked());
        Assert.Null(locked.UseLocked(obj => obj));
        using (locked.UseReadLocked(out var obj)) Assert.Null(obj);

        var other = new MicroLocked<TestClass>(new TestClass());
        other.Set(null);
        Assert.Null(other.GetUnlocked());
        Assert.Null(other.UseReadLocked(obj => obj));
    }

    // Regression: a factory returning null was called again on every access.
    [Fact]
    public void LazyFactory_ReturningNull_IsNotCalledAgain()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new MicroLocked<TestClass>(() => { factoryCalls++; return null; });

        Assert.Null(locked.GetUnlocked());
        Assert.Null(locked.UseLocked(obj => obj));
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public void Set_BeforeFirstAccess_DiscardsFactory()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int factoryCalls = 0;
        var locked = new MicroLocked<TestClass>(() => { factoryCalls++; return new TestClass { Value = 1 }; });

        var replacement = new TestClass { Value = 2 };
        locked.Set(replacement);

        Assert.Same(replacement, locked.GetUnlocked());
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void LazyConstructor_RejectsNullFactory()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.Throws<ArgumentNullException>(() => new MicroLocked<TestClass>((Func<TestClass>)null));
    }

    [Fact]
    public void TryVariants_FailWhileWriteLocked_AndReadVariantsSucceedWhileReadLocked()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 3 });
        bool executed = false;

        using (locked.UseWriteLocked(out _))
        {
            Assert.True(locked.IsLocked);
            Assert.False(locked.TryUseLocked(out var writeHandle, out var writeObj));
            Assert.False(writeHandle.IsActive);
            Assert.Null(writeObj);
            Assert.False(locked.TryUseReadLocked(out var readHandle, out var readObj));
            Assert.False(readHandle.IsActive);
            Assert.Null(readObj);
            Assert.False(locked.TryUseLocked(obj => executed = true));
            Assert.False(locked.TryUseLocked(obj => executed = true, TimeSpan.FromMilliseconds(20)));
            Assert.False(locked.TryUseLocked(obj => obj.Value, out int result));
            Assert.Equal(0, result);
            Assert.False(locked.TryUseLocked(obj => obj.Value, out result, TimeSpan.FromMilliseconds(20)));
            Assert.Equal(0, result);
            Assert.False(locked.TryUseReadLocked(obj => executed = true));
            Assert.False(locked.TryUseReadLocked(obj => executed = true, TimeSpan.FromMilliseconds(20)));
            Assert.False(locked.TryUseReadLocked(obj => obj.Value, out result));
            Assert.Equal(0, result);
            Assert.False(locked.TryUseReadLocked(obj => obj.Value, out result, TimeSpan.FromMilliseconds(20)));
            Assert.Equal(0, result);
        }
        Assert.False(executed);
        Assert.False(locked.IsLocked);

        using (locked.UseReadLocked(out _))
        {
            // Readers share the lock, writers are excluded.
            Assert.False(locked.TryUseLocked(obj => executed = true));
            Assert.True(locked.TryUseReadLocked(obj => obj.Value, out int result));
            Assert.Equal(3, result);
            Assert.True(locked.TryUseReadLocked(obj => obj.Value, out result, TimeSpan.FromMilliseconds(20)));
            Assert.Equal(3, result);
            Assert.True(locked.TryUseReadLocked(obj => executed = true));
            Assert.True(executed);
            executed = false;
            Assert.True(locked.TryUseReadLocked(obj => executed = true, TimeSpan.FromMilliseconds(20)));
            Assert.True(executed);
        }
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public void TryVariants_SucceedWhenFree_AndReleaseTheLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new MicroLocked<TestClass>(new TestClass { Value = 3 });

        Assert.True(locked.TryUseLocked(obj => obj.Value++));
        Assert.True(locked.TryUseLocked(obj => obj.Value++, TimeSpan.FromSeconds(1)));
        Assert.True(locked.TryUseLocked(obj => ++obj.Value, out int result));
        Assert.Equal(6, result);
        Assert.True(locked.TryUseLocked(obj => ++obj.Value, out result, TimeSpan.FromSeconds(1)));
        Assert.Equal(7, result);
        int seen = 0;
        Assert.True(locked.TryUseReadLocked(obj => seen = obj.Value));
        Assert.Equal(7, seen);
        Assert.False(locked.IsLocked);

        using (locked.UseReadLocked(out var obj)) Assert.Equal(7, obj.Value);
        locked.UseReadLocked(obj => seen = obj.Value + 1);
        Assert.Equal(8, seen);
        Assert.False(locked.IsLocked);
    }

    [Fact]
    public void TryUseLocked_WithTimeout_SucceedsWhenLockIsReleasedByOtherThread()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new MicroLocked<TestClass>(new TestClass());
        using var acquired = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var holder = new Thread(() =>
        {
            using (locked.UseWriteLocked(out _))
            {
                acquired.Set();
                release.Wait();
            }
        }) { IsBackground = true };
        holder.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(10)));

        var waiter = Task.Run(() => locked.TryUseLocked(obj => obj.Value = 1, TimeSpan.FromSeconds(10)));
        Thread.Sleep(50);
        Assert.False(waiter.IsCompleted);
        release.Set();

        Assert.True(waiter.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(waiter.Result);
        Assert.Equal(1, locked.GetUnlocked().Value);
        Assert.True(holder.Join(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void DelegateVariants_ReleaseLock_WhenDelegateThrows()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var locked = new MicroLocked<TestClass>(new TestClass());

        Assert.Throws<InvalidOperationException>(() => locked.UseLocked(obj => throw new InvalidOperationException()));
        Assert.Throws<InvalidOperationException>(() => locked.UseReadLocked(obj => throw new InvalidOperationException()));
        Assert.Throws<InvalidOperationException>(() => locked.TryUseLocked(obj => throw new InvalidOperationException()));
        Assert.Throws<InvalidOperationException>(() => locked.TryUseReadLocked(new Func<TestClass, int>(obj => throw new InvalidOperationException()), out _, TimeSpan.FromSeconds(1)));
        Assert.False(locked.IsLocked);
    }
}
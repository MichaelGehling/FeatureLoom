using FeatureLoom.Helpers;
using System;
using System.Threading;
using Xunit;

namespace FeatureLoom.Synchronization;

public class LockOrderDeadlockResolverTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void MonitorLock_InverseLockOrder_IsResolved_AndResolverStaysUsable()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object a = new object();
        object b = new object();
        RunInverseOrder(
            () => LockOrderDeadlockResolver.Lock(a),
            () => LockOrderDeadlockResolver.Lock(b));

        // A resolved deadlock must not leave internal state locked.
        RunWithTimeout(() => { using (LockOrderDeadlockResolver.Lock(new object())) { } });
    }

    [Fact]
    public void FeatureLock_InverseLockOrder_IsResolved_AndResolverStaysUsable()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var a = new FeatureLock();
        var b = new FeatureLock();
        RunInverseOrder(
            () => a.LockWithLockOrderDeadlockResolution(),
            () => b.LockWithLockOrderDeadlockResolution());

        RunWithTimeout(() => { using (new FeatureLock().LockWithLockOrderDeadlockResolution()) { } });
    }

    [Fact]
    public void MonitorLock_ReleasesLockForOtherThreads()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object a = new object();
        using (LockOrderDeadlockResolver.Lock(a)) { }

        RunWithTimeout(() => { using (LockOrderDeadlockResolver.Lock(a)) { } });
    }

    // Regression: releasing the inner of two nested Monitor locks unregistered the thread as holder, so a later deadlock was not detected.
    [Fact]
    public void MonitorLock_ReentrantInnerRelease_KeepsDeadlockDetection()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object x = new object();
        object y = new object();
        using var bHoldsY = new ManualResetEventSlim(false);
        using var bGo = new ManualResetEventSlim(false);
        Exception error = null;
        VolatileFlag aAboutToLockY = new VolatileFlag();

        var threadB = StartThread(() =>
        {
            using (LockOrderDeadlockResolver.Lock(y))
            {
                bHoldsY.Set();
                bGo.Wait();
                using (LockOrderDeadlockResolver.Lock(x)) { }
            }
        }, e => error = e);
        Assert.True(bHoldsY.Wait(Timeout));

        var threadA = StartThread(() =>
        {
            using (LockOrderDeadlockResolver.Lock(x))
            {
                using (LockOrderDeadlockResolver.Lock(x)) { }
                aAboutToLockY.Value = true;
                using (LockOrderDeadlockResolver.Lock(y)) { }
            }
        }, e => error = e);

        WaitUntilBlocked(threadA, aAboutToLockY);
        bGo.Set();

        Assert.True(threadA.Join(Timeout), "Thread A did not finish (deadlock).");
        Assert.True(threadB.Join(Timeout), "Thread B did not finish (deadlock).");
        Assert.Null(error);
    }

    // Regression: lock objects were tracked by Equals/GetHashCode, so locking an equal but distinct object overwrote and removed the holder entry.
    [Fact]
    public void MonitorLock_EqualButDistinctObjects_AreTrackedSeparately()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var e1 = new AlwaysEqual();
        var e2 = new AlwaysEqual();
        object y = new object();
        using var bHoldsE1 = new ManualResetEventSlim(false);
        using var bGo = new ManualResetEventSlim(false);
        using var aHoldsY = new ManualResetEventSlim(false);
        using var aGo = new ManualResetEventSlim(false);
        Exception error = null;
        VolatileFlag bAboutToLockY = new VolatileFlag();

        var threadB = StartThread(() =>
        {
            using (LockOrderDeadlockResolver.Lock(e1))
            {
                bHoldsE1.Set();
                bGo.Wait();
                bAboutToLockY.Value = true;
                using (LockOrderDeadlockResolver.Lock(y)) { }
            }
        }, e => error = e);
        Assert.True(bHoldsE1.Wait(Timeout));

        RunWithTimeout(() => { using (LockOrderDeadlockResolver.Lock(e2)) { } });

        var threadA = StartThread(() =>
        {
            using (LockOrderDeadlockResolver.Lock(y))
            {
                aHoldsY.Set();
                aGo.Wait();
                using (LockOrderDeadlockResolver.Lock(e1)) { }
            }
        }, e => error = e);
        Assert.True(aHoldsY.Wait(Timeout));

        bGo.Set();
        WaitUntilBlocked(threadB, bAboutToLockY);
        aGo.Set();

        Assert.True(threadA.Join(Timeout), "Thread A did not finish (deadlock).");
        Assert.True(threadB.Join(Timeout), "Thread B did not finish (deadlock).");
        Assert.Null(error);
    }

    // Regression: if waiting for a lock threw (here: Thread.Interrupt), the thread stayed marked as waiting,
    // so another thread detected a non-existing deadlock and entered a lock without holding it.
    [Fact]
    public void MonitorLock_InterruptedWait_DoesNotLeaveStaleWaitingState()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object l = new object();
        object m = new object();
        using var uHoldsL = new ManualResetEventSlim(false);
        using var uGo = new ManualResetEventSlim(false);
        using var tHoldsM = new ManualResetEventSlim(false);
        using var tRelease = new ManualResetEventSlim(false);
        Exception error = null;
        bool interrupted = false;
        bool enteredM = false;
        VolatileFlag tAboutToLockL = new VolatileFlag();
        VolatileFlag uAboutToLockM = new VolatileFlag();

        var threadU = StartThread(() =>
        {
            using (LockOrderDeadlockResolver.Lock(l))
            {
                uHoldsL.Set();
                uGo.Wait();
                uAboutToLockM.Value = true;
                using (LockOrderDeadlockResolver.Lock(m))
                {
                    enteredM = Monitor.IsEntered(m);
                }
            }
        }, e => error = e);
        Assert.True(uHoldsL.Wait(Timeout));

        var threadT = StartThread(() =>
        {
            tAboutToLockL.Value = true;
            try
            {
                using (LockOrderDeadlockResolver.Lock(l)) { }
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }

            using (LockOrderDeadlockResolver.Lock(m))
            {
                tHoldsM.Set();
                tRelease.Wait();
            }
        }, e => error = e);

        WaitUntilBlocked(threadT, tAboutToLockL);
        threadT.Interrupt();
        Assert.True(tHoldsM.Wait(Timeout));
        Assert.True(interrupted);

        uGo.Set();
        WaitUntilBlocked(threadU, uAboutToLockM);
        tRelease.Set();

        Assert.True(threadU.Join(Timeout), "Thread U did not finish.");
        Assert.True(threadT.Join(Timeout), "Thread T did not finish.");
        Assert.Null(error);
        Assert.True(enteredM, "Lock was borrowed although there was no deadlock.");
    }

    [Fact]
    public void MonitorLock_IsReentrant_AndReleasedAfterOuterDispose()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object a = new object();
        using (LockOrderDeadlockResolver.Lock(a))
        {
            using (LockOrderDeadlockResolver.Lock(a))
            {
                Assert.True(Monitor.IsEntered(a));
            }
            Assert.True(Monitor.IsEntered(a));
        }
        Assert.False(Monitor.IsEntered(a));

        RunWithTimeout(() => { using (LockOrderDeadlockResolver.Lock(a)) { } });
    }

    [Fact]
    public void MonitorLock_ProvidesMutualExclusion()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object a = new object();
        int counter = 0;
        const int threadCount = 4;
        const int iterations = 2000;
        var threads = new Thread[threadCount];
        Exception error = null;
        for (int i = 0; i < threadCount; i++)
        {
            threads[i] = StartThread(() =>
            {
                for (int j = 0; j < iterations; j++)
                {
                    using (LockOrderDeadlockResolver.Lock(a))
                    {
                        int value = counter;
                        if (j % 100 == 0) Thread.Yield();
                        counter = value + 1;
                    }
                }
            }, e => error = e);
        }
        foreach (var thread in threads) Assert.True(thread.Join(Timeout));
        Assert.Null(error);
        Assert.Equal(threadCount * iterations, counter);
    }

    [Fact]
    public void FeatureLock_ProvidesMutualExclusion_AndReleasesLock()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var featureLock = new FeatureLock();
        int counter = 0;
        const int threadCount = 4;
        const int iterations = 2000;
        var threads = new Thread[threadCount];
        Exception error = null;
        for (int i = 0; i < threadCount; i++)
        {
            bool prioritized = i % 2 == 0;
            threads[i] = StartThread(() =>
            {
                for (int j = 0; j < iterations; j++)
                {
                    using (featureLock.LockWithLockOrderDeadlockResolution(prioritized))
                    {
                        int value = counter;
                        if (j % 100 == 0) Thread.Yield();
                        counter = value + 1;
                    }
                }
            }, e => error = e);
        }
        foreach (var thread in threads) Assert.True(thread.Join(Timeout));
        Assert.Null(error);
        Assert.Equal(threadCount * iterations, counter);
        Assert.False(featureLock.IsLocked);
    }

    [Fact]
    public void FeatureLock_IsWriteLockedWhileHeld()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var featureLock = new FeatureLock();
        using (featureLock.LockWithLockOrderDeadlockResolution(prioritized: true))
        {
            Assert.True(featureLock.IsWriteLocked);
            Assert.False(featureLock.TryLock(out _));
        }
        Assert.False(featureLock.IsLocked);
    }

    [Fact]
    public void MonitorLock_ThreeThreadCycle_IsResolved()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object x = new object();
        object y = new object();
        object z = new object();
        RunCycle(
            () => LockOrderDeadlockResolver.Lock(x),
            () => LockOrderDeadlockResolver.Lock(y),
            () => LockOrderDeadlockResolver.Lock(z));
    }

    [Fact]
    public void FeatureLock_ThreeThreadCycle_WithPriority_IsResolved()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var x = new FeatureLock();
        var y = new FeatureLock();
        var z = new FeatureLock();
        RunCycle(
            () => x.LockWithLockOrderDeadlockResolution(prioritized: true),
            () => y.LockWithLockOrderDeadlockResolution(),
            () => z.LockWithLockOrderDeadlockResolution(prioritized: true));

        Assert.False(x.IsLocked);
        Assert.False(y.IsLocked);
        Assert.False(z.IsLocked);
    }

    [Fact]
    public void InvalidArguments_Throw()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<ArgumentNullException>(() => LockOrderDeadlockResolver.Lock(null));
        Assert.Throws<NullReferenceException>(() => ((FeatureLock)null).LockWithLockOrderDeadlockResolution());

        // The resolver must stay usable afterwards.
        RunWithTimeout(() => { using (LockOrderDeadlockResolver.Lock(new object())) { } });
    }

    [Fact]
    public void BorrowedOrDefaultHandles_DisposeWithoutEffect()
    {
        using var testContext = TestHelper.PrepareTestContext();

        new LockOrderDeadlockResolver.MonitorLockHandle(null).Dispose();
        default(LockOrderDeadlockResolver.MonitorLockHandle).Dispose();
        new LockOrderDeadlockResolver.FeatureLockHandle(null, default).Dispose();
        default(LockOrderDeadlockResolver.FeatureLockHandle).Dispose();
    }

    private sealed class AlwaysEqual
    {
        public override bool Equals(object obj) => obj is AlwaysEqual;
        public override int GetHashCode() => 0;
    }

    private sealed class VolatileFlag
    {
        private volatile bool value;
        public bool Value { get => value; set => this.value = value; }
    }

    private static Thread StartThread(Action action, Action<Exception> onError)
    {
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { onError(e); }
        }) { IsBackground = true };
        thread.Start();
        return thread;
    }

    // Waits until the thread signalled that it is about to request a lock and is blocked (or already finished).
    private static void WaitUntilBlocked(Thread thread, VolatileFlag aboutToLock)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!(aboutToLock.Value && ((thread.ThreadState & ThreadState.WaitSleepJoin) != 0 || !thread.IsAlive)))
        {
            Assert.True(DateTime.UtcNow < deadline, "Thread did not block.");
            Thread.Sleep(1);
        }
        // Give the thread time to settle in the blocking call (a short internal wait could also report WaitSleepJoin).
        Thread.Sleep(50);
        Assert.True((thread.ThreadState & ThreadState.WaitSleepJoin) != 0 || !thread.IsAlive, "Thread is not blocked.");
    }

    // Thread i locks lock i, then lock (i + 1) % n. Whichever thread closes the cycle borrows the lock.
    private static void RunCycle(params Func<IDisposable>[] locks)
    {
        using var allHoldFirstLock = new Barrier(locks.Length);
        Exception error = null;
        var threads = new Thread[locks.Length];
        for (int i = 0; i < locks.Length; i++)
        {
            var first = locks[i];
            var second = locks[(i + 1) % locks.Length];
            threads[i] = StartThread(() =>
            {
                using (first())
                {
                    allHoldFirstLock.SignalAndWait();
                    using (second()) { }
                }
            }, e => Interlocked.CompareExchange(ref error, e, null));
        }
        for (int i = 0; i < threads.Length; i++) Assert.True(threads[i].Join(Timeout), $"Thread {i} did not finish (deadlock).");
        Assert.Null(error);
    }
    // Thread 1 locks A then B, thread 2 locks B then A. Whichever thread detects the cycle borrows the lock.
    private static void RunInverseOrder(Func<IDisposable> lockA, Func<IDisposable> lockB)
    {
        using var bothHoldFirstLock = new Barrier(2);
        Exception error = null;

        void Run(Func<IDisposable> first, Func<IDisposable> second)
        {
            try
            {
                using (first())
                {
                    bothHoldFirstLock.SignalAndWait();
                    using (second()) { }
                }
            }
            catch (Exception e) { Interlocked.CompareExchange(ref error, e, null); }
        }

        var thread1 = new Thread(() => Run(lockA, lockB)) { IsBackground = true };
        var thread2 = new Thread(() => Run(lockB, lockA)) { IsBackground = true };
        thread1.Start();
        thread2.Start();

        Assert.True(thread1.Join(Timeout), "Thread 1 did not finish (deadlock).");
        Assert.True(thread2.Join(Timeout), "Thread 2 did not finish (deadlock).");
        Assert.Null(error);
    }

    private static void RunWithTimeout(Action action)
    {
        Exception error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(Timeout), "Action did not finish (lock left held).");
        Assert.Null(error);
    }
}

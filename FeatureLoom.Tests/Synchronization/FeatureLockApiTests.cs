using FeatureLoom.Helpers;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization;

// Covers the public API surface of FeatureLock (states, try variants, timeouts, reentrancy, upgrade/downgrade, priority, settings).
public class FeatureLockApiTests
{
    private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(5);

    private static void WaitUntil(Func<bool> condition, string message)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < LongTimeout, message);
            Thread.Sleep(1);
        }
    }

    private static Thread StartThread(Action action, Action<Exception> onError = null)
    {
        Thread thread;
        // Suppress the flow of the execution context, so the thread does not inherit a reentrancy context of the caller.
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception e) { onError?.Invoke(e); }
            }) { IsBackground = true };
            thread.Start();
        }
        return thread;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(LongTimeout)).ConfiguredAwait();
        Assert.Same(task, finished);
        return await task.ConfiguredAwait();
    }

    private static async Task WithTimeout(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(LongTimeout)).ConfiguredAwait();
        Assert.Same(task, finished);
        await task.ConfiguredAwait();
    }

    // Starts a thread that waits for the write lock (non-prioritized unless specified) until released via the returned event.
    private static (Thread thread, ManualResetEventSlim release) StartWaitingWriter(FeatureLock myLock, bool prioritized)
    {
        var release = new ManualResetEventSlim(false);
        var thread = StartThread(() =>
        {
            using (myLock.Lock(prioritized))
            {
                release.Wait();
            }
        });
        WaitUntil(() => myLock.IsAnyWaiting, "Writer did not start waiting.");
        return (thread, release);
    }

    [Fact]
    public void Properties_ReflectLockState()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        Assert.False(myLock.IsLocked);
        Assert.False(myLock.IsWriteLocked);
        Assert.False(myLock.IsReadOnlyLocked);
        Assert.Equal(0, myLock.CountParallelReadLocks);
        Assert.False(myLock.IsAnyWaiting);
        Assert.False(myLock.IsWriteLockWaitingForUpgrade);
        Assert.False(myLock.HasValidReentrancyContext);

        using (myLock.Lock())
        {
            Assert.True(myLock.IsLocked);
            Assert.True(myLock.IsWriteLocked);
            Assert.False(myLock.IsReadOnlyLocked);
            Assert.Equal(0, myLock.CountParallelReadLocks);
        }

        using (myLock.LockReadOnly())
        using (myLock.LockReadOnly())
        {
            Assert.True(myLock.IsLocked);
            Assert.False(myLock.IsWriteLocked);
            Assert.True(myLock.IsReadOnlyLocked);
            Assert.Equal(2, myLock.CountParallelReadLocks);
        }

        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void TryLock_Variants_FailWithoutWaiting_WhileWriteLocked()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (myLock.Lock())
        {
            Assert.False(myLock.TryLock(out var h1));
            Assert.False(h1.IsActive);
            Assert.False(myLock.TryLockReadOnly(out var h2));
            Assert.False(h2.IsActive);
            Assert.False(myLock.TryLockReentrant(out var h3));
            Assert.False(h3.IsActive);
            Assert.False(myLock.TryLockReentrantReadOnly(out var h4));
            Assert.False(h4.IsActive);
            Assert.False(myLock.TryLock(TimeSpan.Zero, out _));
            Assert.False(myLock.TryLockReadOnly(TimeSpan.FromMilliseconds(-1), out _));
            Assert.False(myLock.TryLockReentrant(TimeSpan.Zero, out _));
            Assert.False(myLock.TryLockReentrantReadOnly(TimeSpan.Zero, out _));
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task TryLockAsync_Variants_FailWithoutWaiting_WhileWriteLocked()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (myLock.Lock())
        {
            var attempts = new[]
            {
                myLock.TryLockAsync(TimeSpan.Zero),
                myLock.TryLockReadOnlyAsync(TimeSpan.Zero),
                myLock.TryLockReentrantAsync(TimeSpan.Zero),
                myLock.TryLockReentrantReadOnlyAsync(TimeSpan.Zero),
            };
            foreach (var attempt in attempts)
            {
                Assert.True(attempt.IsCompleted);
                Assert.False((await attempt.ConfiguredAwait()).Succeeded(out var handle));
                Assert.False(handle.IsActive);
            }
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void TryLock_WriteVariants_FailWithoutWaiting_WhileReadLocked()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (myLock.LockReadOnly())
        {
            Assert.False(myLock.TryLock(out _));
            Assert.False(myLock.TryLockReentrant(out _));
            Assert.True(myLock.TryLockReadOnly(out var readHandle));
            Assert.Equal(2, myLock.CountParallelReadLocks);
            readHandle.Dispose();
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void TryLock_WithTimeout_ReturnsFalseAfterTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var timeout = TimeSpan.FromMilliseconds(100);

        using (myLock.Lock())
        {
            var sw = Stopwatch.StartNew();
            Assert.False(myLock.TryLock(timeout, out var handle));
            sw.Stop();
            Assert.False(handle.IsActive);
            // Lower bound only, with tolerance for a coarse clock (e.g. ~15.6 ms on net48/Windows).
            Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(50), $"Returned too early: {sw.Elapsed}");

            Assert.False(myLock.TryLockReadOnly(timeout, out _));
            Assert.False(myLock.TryLockReentrant(timeout, out _));
            Assert.False(myLock.TryLockReentrantReadOnly(timeout, out _));
            Assert.True(myLock.IsWriteLocked);
        }
        Assert.False(myLock.IsLocked);
        Assert.True(myLock.TryLock(timeout, out var finalHandle));
        finalHandle.Dispose();
    }

    [Fact]
    public async Task TryLockAsync_WithTimeout_ReturnsFailedAttemptAfterTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var timeout = TimeSpan.FromMilliseconds(50);

        using (myLock.Lock())
        {
            Assert.False((await WithTimeout(myLock.TryLockAsync(timeout)).ConfiguredAwait()).Succeeded(out _));
            Assert.False((await WithTimeout(myLock.TryLockReadOnlyAsync(timeout)).ConfiguredAwait()).Succeeded(out _));
            Assert.False((await WithTimeout(myLock.TryLockReentrantAsync(timeout)).ConfiguredAwait()).Succeeded(out _));
            Assert.False((await WithTimeout(myLock.TryLockReentrantReadOnlyAsync(timeout)).ConfiguredAwait()).Succeeded(out _));
            Assert.True(myLock.IsWriteLocked);
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void TryLock_WithTimeout_SucceedsWhenReleasedWhileWaiting()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var holding = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var holder = StartThread(() =>
        {
            using (myLock.Lock())
            {
                holding.Set();
                release.Wait();
            }
        });
        holding.Wait();

        var releaser = Task.Run(async () =>
        {
            await Task.Delay(30).ConfiguredAwait();
            release.Set();
        });
        Assert.True(myLock.TryLock(LongTimeout, out var handle));
        Assert.True(myLock.IsWriteLocked);
        handle.Dispose();
        Assert.True(holder.Join(LongTimeout));
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task TryLockAsync_WithTimeout_SucceedsWhenReleasedWhileWaiting()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var handle = myLock.Lock();

        var attemptTask = myLock.TryLockReadOnlyAsync(LongTimeout);
        Assert.False(attemptTask.IsCompleted);
        handle.Dispose();

        var attempt = await WithTimeout(attemptTask).ConfiguredAwait();
        Assert.True(attempt.Succeeded(out var readHandle));
        Assert.True(myLock.IsReadOnlyLocked);
        readHandle.Dispose();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task LockAsync_CompletesSynchronously_WhenLockIsFree()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var writeTask = myLock.LockAsync();
        Assert.True(writeTask.IsCompleted);
        (await writeTask.ConfiguredAwait()).Dispose();

        var readTask1 = myLock.LockReadOnlyAsync();
        var readTask2 = myLock.LockReadOnlyAsync();
        Assert.True(readTask1.IsCompleted);
        Assert.True(readTask2.IsCompleted);
        Assert.Equal(2, myLock.CountParallelReadLocks);
        (await readTask1.ConfiguredAwait()).Dispose();
        (await readTask2.ConfiguredAwait()).Dispose();

        var attemptTask = myLock.TryLockAsync(TimeSpan.Zero);
        Assert.True(attemptTask.IsCompleted);
        Assert.True((await attemptTask.ConfiguredAwait()).Succeeded(out var handle));
        handle.Dispose();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task LockAsync_WaitsForReaders()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var readHandle = myLock.LockReadOnly();

        var writeTask = myLock.LockAsync();
        Assert.False(writeTask.IsCompleted);
        readHandle.Dispose();

        using (await WithTimeout(writeTask).ConfiguredAwait())
        {
            Assert.True(myLock.IsWriteLocked);
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void NonReentrantTryLock_FailsInSameContext_WhileReentrantLockIsHeld()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (myLock.LockReentrant())
        {
            Assert.False(myLock.TryLock(out _));
            Assert.False(myLock.TryLockReadOnly(out _));
            Assert.True(myLock.TryLockReentrant(out var reentered));
            Assert.True(reentered.IsActive);
            reentered.Dispose();
            Assert.True(myLock.IsWriteLocked);
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void ReentrantVariants_ReenterInSameContext_AndKeepWriteMode()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (myLock.LockReentrant())
        {
            Assert.True(myLock.HasValidReentrancyContext);
            Assert.True(myLock.TryReenterReadOnly());
            using (myLock.LockReentrant())
            using (myLock.LockReentrantReadOnly())
            {
                Assert.True(myLock.IsWriteLocked);
            }
            Assert.True(myLock.TryLockReentrant(TimeSpan.Zero, out var h1));
            Assert.True(myLock.TryLockReentrantReadOnly(out var h2));
            Assert.True(myLock.TryLockReentrantReadOnly(TimeSpan.Zero, out var h3));
            h3.Dispose();
            h2.Dispose();
            h1.Dispose();
            Assert.True(myLock.IsWriteLocked);
        }
        Assert.False(myLock.IsLocked);
        Assert.False(myLock.HasValidReentrancyContext);
        Assert.False(myLock.TryReenterReadOnly());
    }

    [Fact]
    public async Task ReentrantAsyncVariants_ReenterAcrossAwait()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (await myLock.LockReentrantAsync().ConfiguredAwait())
        {
            await Task.Yield();
            using (await WithTimeout(myLock.LockReentrantAsync()).ConfiguredAwait())
            using (await WithTimeout(myLock.LockReentrantReadOnlyAsync()).ConfiguredAwait())
            {
                Assert.True(myLock.IsWriteLocked);
            }
            Assert.True((await WithTimeout(myLock.TryLockReentrantAsync(TimeSpan.Zero)).ConfiguredAwait()).Succeeded(out var h1));
            Assert.True((await WithTimeout(myLock.TryLockReentrantReadOnlyAsync(TimeSpan.Zero)).ConfiguredAwait()).Succeeded(out var h2));
            h2.Dispose();
            h1.Dispose();
            Assert.True(myLock.IsWriteLocked);
        }
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void ReentrantReadLock_ReentersInSameContext_AndStaysShared()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        using (myLock.LockReentrantReadOnly())
        {
            Assert.True(myLock.TryReenterReadOnly());
            using (myLock.LockReentrantReadOnly())
            {
                Assert.Equal(1, myLock.CountParallelReadLocks);
            }
            Assert.True(myLock.IsReadOnlyLocked);
        }
        Assert.False(myLock.IsLocked);
        Assert.False(myLock.TryReenterReadOnly());
    }

    [Fact]
    public void ReentrantLock_FailsFromOtherContext()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        bool acquired = true;
        bool acquiredRead = true;

        using (myLock.LockReentrant())
        {
            var thread = StartThread(() =>
            {
                acquired = myLock.TryLockReentrant(TimeSpan.FromMilliseconds(20), out var h1);
                h1.Dispose();
                acquiredRead = myLock.TryLockReentrantReadOnly(TimeSpan.FromMilliseconds(20), out var h2);
                h2.Dispose();
            });
            Assert.True(thread.Join(LongTimeout));
        }
        Assert.False(acquired);
        Assert.False(acquiredRead);
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void RemoveReentrancyContext_PreventsReentering()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var handle = myLock.LockReentrant();
        Assert.True(myLock.HasValidReentrancyContext);
        myLock.RemoveReentrancyContext();
        Assert.False(myLock.HasValidReentrancyContext);
        Assert.False(myLock.TryLockReentrant(out _));
        Assert.False(myLock.TryReenterReadOnly());
        handle.Dispose();
        Assert.False(myLock.IsLocked);

        // Without any reentrancy context, it must be a no-op.
        myLock.RemoveReentrancyContext();
        Assert.False(myLock.HasValidReentrancyContext);
    }

    [Fact]
    public async Task RunDeferredAsync_WithResult_WaitsUntilOuterReentrantLockIsReleased()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        Task<int> deferred;

        using (myLock.LockReentrant())
        {
            deferred = myLock.RunDeferredAsync(async () =>
            {
                using (await myLock.LockReentrantAsync().ConfiguredAwait())
                {
                    return 42;
                }
            });
            await Task.WhenAny(deferred, Task.Delay(50)).ConfiguredAwait();
            Assert.False(deferred.IsCompleted);
            // The deferred call must not have removed the caller's own reentrancy context.
            Assert.True(myLock.HasValidReentrancyContext);
        }

        Assert.Equal(42, await WithTimeout(deferred).ConfiguredAwait());
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task RunDeferredAsync_And_RunDeferredTask_WaitUntilOuterReentrantLockIsReleased()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        int executed = 0;
        Task deferredAsync;
        Task deferredTask;

        using (myLock.LockReentrant())
        {
            deferredAsync = myLock.RunDeferredAsync(async () =>
            {
                using (await myLock.LockReentrantAsync().ConfiguredAwait()) Interlocked.Increment(ref executed);
            });
            deferredTask = myLock.RunDeferredTask(() =>
            {
                using (myLock.LockReentrant()) Interlocked.Increment(ref executed);
            });
            await Task.WhenAny(Task.WhenAll(deferredAsync, deferredTask), Task.Delay(50)).ConfiguredAwait();
            Assert.Equal(0, Volatile.Read(ref executed));
        }

        await WithTimeout(Task.WhenAll(deferredAsync, deferredTask)).ConfiguredAwait();
        Assert.Equal(2, executed);
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void LockHandle_DoubleDispose_IsNoOp_AndDefaultHandleIsInactive()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var defaultHandle = default(FeatureLock.LockHandle);
        Assert.False(defaultHandle.IsActive);
        defaultHandle.Exit();
        defaultHandle.Dispose();
        Assert.False(defaultHandle.TryUpgradeToWriteMode());
        Assert.False(defaultHandle.UpgradeToWriteMode());
        Assert.False(defaultHandle.TryDowngradeToReadOnlyMode());

        var first = myLock.Lock();
        Assert.True(first.IsActive);
        first.Exit();
        Assert.False(first.IsActive);
        Assert.False(myLock.IsLocked);

        var second = myLock.Lock();
        // Releasing the already released handle again must not release the lock that is held by another handle.
        first.Dispose();
        Assert.True(myLock.IsWriteLocked);
        second.Dispose();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void LockAttempt_Default_IsNotSucceeded()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.False(default(FeatureLock.LockAttempt).Succeeded(out var handle));
        Assert.False(handle.IsActive);
    }

    [Fact]
    public void TryDowngradeToReadOnlyMode_LetsOtherReadersIn_ButNoWriters()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var handle = myLock.Lock();
        Assert.True(handle.TryDowngradeToReadOnlyMode());
        Assert.True(myLock.IsReadOnlyLocked);
        // Already in read mode.
        Assert.True(handle.TryDowngradeToReadOnlyMode());

        Assert.True(myLock.TryLockReadOnly(out var otherReader));
        Assert.Equal(2, myLock.CountParallelReadLocks);
        Assert.False(myLock.TryLock(out _));
        otherReader.Dispose();

        Assert.True(handle.TryUpgradeToWriteMode());
        Assert.True(myLock.IsWriteLocked);
        handle.Dispose();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void TryDowngradeToReadOnlyMode_OfReentrantWriteLock_KeepsReentrancy()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var handle = myLock.LockReentrant();
        Assert.True(handle.TryDowngradeToReadOnlyMode());
        Assert.True(myLock.IsReadOnlyLocked);
        Assert.True(myLock.TryReenterReadOnly());
        using (myLock.LockReentrantReadOnly())
        {
            Assert.Equal(1, myLock.CountParallelReadLocks);
        }
        handle.Dispose();
        Assert.False(myLock.IsLocked);
        Assert.False(myLock.HasValidReentrancyContext);
    }

    [Fact]
    public void TryLockReentrant_UpgradeFails_WhileOtherReaderIsActive_AndKeepsReadLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var otherReader = myLock.LockReadOnly();
        var myReader = myLock.LockReentrantReadOnly();
        Assert.Equal(2, myLock.CountParallelReadLocks);

        Assert.False(myLock.TryLockReentrant(out _));
        Assert.False(myLock.TryLockReentrant(TimeSpan.FromMilliseconds(30), out _));
        Assert.False(myLock.TryLockReentrant(TimeSpan.Zero, out _));
        Assert.Equal(2, myLock.CountParallelReadLocks);
        Assert.False(myLock.IsWriteLockWaitingForUpgrade);

        otherReader.Dispose();
        Assert.True(myLock.TryLockReentrant(out var upgraded));
        Assert.True(myLock.IsWriteLocked);
        upgraded.Dispose();
        Assert.Equal(1, myLock.CountParallelReadLocks);
        myReader.Dispose();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task TryLockReentrantAsync_UpgradeTimesOut_WhileOtherReaderIsActive_AndKeepsReadLock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var otherReader = myLock.LockReadOnly();
        var myReader = myLock.LockReentrantReadOnly();

        Assert.False((await WithTimeout(myLock.TryLockReentrantAsync(TimeSpan.FromMilliseconds(30))).ConfiguredAwait()).Succeeded(out _));
        Assert.False((await WithTimeout(myLock.TryLockReentrantAsync(TimeSpan.Zero)).ConfiguredAwait()).Succeeded(out _));
        Assert.Equal(2, myLock.CountParallelReadLocks);
        Assert.False(myLock.IsWriteLockWaitingForUpgrade);

        otherReader.Dispose();
        Assert.True((await WithTimeout(myLock.TryLockReentrantAsync(TimeSpan.Zero)).ConfiguredAwait()).Succeeded(out var upgraded));
        Assert.True(myLock.IsWriteLocked);
        upgraded.Dispose();
        myReader.Dispose();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task LockReentrantAsync_UpgradesReentrantReadLock_WhenOtherReaderLeaves()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var otherReader = myLock.LockReadOnly();
        var releaser = Task.Run(async () =>
        {
            await Task.Delay(50).ConfiguredAwait();
            otherReader.Dispose();
        });

        using (myLock.LockReentrantReadOnly())
        {
            using (await WithTimeout(myLock.LockReentrantAsync()).ConfiguredAwait())
            {
                Assert.True(myLock.IsWriteLocked);
            }
            Assert.Equal(1, myLock.CountParallelReadLocks);
        }
        await releaser.ConfiguredAwait();
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void ConcurrentReentrantUpgrade_Throws_AndFirstUpgradeSucceedsAfterwards()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var aHoldsRead = new ManualResetEventSlim(false);
        var aGo = new ManualResetEventSlim(false);
        bool aUpgraded = false;
        Exception aError = null;

        var a = StartThread(() =>
        {
            using (myLock.LockReentrantReadOnly())
            {
                aHoldsRead.Set();
                aGo.Wait();
                using (myLock.LockReentrant())
                {
                    aUpgraded = myLock.IsWriteLocked;
                }
            }
        }, e => aError = e);

        Assert.True(aHoldsRead.Wait(LongTimeout));
        var myReader = myLock.LockReentrantReadOnly();
        aGo.Set();
        WaitUntil(() => myLock.IsWriteLockWaitingForUpgrade, "Upgrade did not start waiting.");

        Assert.Throws<InvalidOperationException>(() => myLock.TryLockReentrant(out _));

        myReader.Dispose();
        Assert.True(a.Join(LongTimeout));
        Assert.Null(aError);
        Assert.True(aUpgraded);
        Assert.False(myLock.IsLocked);
        Assert.False(myLock.IsWriteLockWaitingForUpgrade);
    }

    [Fact]
    public void Prioritized_TryLockReadOnly_JumpsAheadOfWaitingPrioritizedWriter()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var reader = myLock.LockReadOnly();
        var (writer, release) = StartWaitingWriter(myLock, prioritized: true);

        // A waiting prioritized writer blocks non-prioritized newcomers...
        Assert.False(myLock.TryLockReadOnly(out _));
        // ...but not prioritized ones.
        Assert.True(myLock.TryLockReadOnly(out var prioritizedReader, prioritized: true));
        prioritizedReader.Dispose();

        reader.Dispose();
        WaitUntil(() => myLock.IsWriteLocked, "Writer did not acquire the lock.");
        release.Set();
        Assert.True(writer.Join(LongTimeout));
        Assert.False(myLock.IsLocked);
    }

    // Regression: the timeout variants of TryLockReentrantReadOnly(Async) ignored the prioritized flag on the fast path.
    [Fact]
    public async Task Prioritized_TryLockReentrantReadOnly_WithTimeout_JumpsAheadOfWaitingPrioritizedWriter()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        var reader = myLock.LockReadOnly();
        var (writer, release) = StartWaitingWriter(myLock, prioritized: true);

        Assert.True(myLock.TryLockReentrantReadOnly(TimeSpan.Zero, out var h1, prioritized: true));
        h1.Dispose();
        Assert.True((await myLock.TryLockReentrantReadOnlyAsync(TimeSpan.Zero, prioritized: true).ConfiguredAwait()).Succeeded(out var h2));
        h2.Dispose();
        // Non-prioritized attempts must still respect the waiting prioritized writer.
        Assert.False(myLock.TryLockReentrantReadOnly(TimeSpan.Zero, out _));

        reader.Dispose();
        WaitUntil(() => myLock.IsWriteLocked, "Writer did not acquire the lock.");
        release.Set();
        Assert.True(writer.Join(LongTimeout));
        Assert.False(myLock.IsLocked);
    }

    // Regression: restrictQueueJumping of DefaultSettings was ignored by locks created without explicit settings.
    [Fact]
    public void RestrictQueueJumping_FromDefaultSettings_IsApplied()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var original = FeatureLock.DefaultSettings;
        FeatureLock myLock;
        try
        {
            var settings = original.Clone();
            settings.restrictQueueJumping = true;
            FeatureLock.DefaultSettings = settings;
            myLock = new FeatureLock();
        }
        finally
        {
            FeatureLock.DefaultSettings = original;
        }

        var reader = myLock.LockReadOnly();
        var (writer, release) = StartWaitingWriter(myLock, prioritized: false);

        Assert.False(myLock.TryLockReadOnly(out _));
        Assert.True(myLock.TryLockReadOnly(out var prioritizedReader, prioritized: true));
        prioritizedReader.Dispose();

        reader.Dispose();
        WaitUntil(() => myLock.IsWriteLocked, "Writer did not acquire the lock.");
        release.Set();
        Assert.True(writer.Join(LongTimeout));
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void FairnessSettings_RestrictQueueJumping()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(FeatureLock.FairnessSettings.restrictQueueJumping);
        Assert.False(FeatureLock.PerformanceSettings.restrictQueueJumping);

        var myLock = new FeatureLock(FeatureLock.FairnessSettings);
        var reader = myLock.LockReadOnly();
        var (writer, release) = StartWaitingWriter(myLock, prioritized: false);

        Assert.False(myLock.TryLockReadOnly(out _));

        reader.Dispose();
        WaitUntil(() => myLock.IsWriteLocked, "Writer did not acquire the lock.");
        release.Set();
        Assert.True(writer.Join(LongTimeout));
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void PerformanceSettings_AllowQueueJumpingOfReaders()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock(FeatureLock.PerformanceSettings);
        var reader = myLock.LockReadOnly();
        var (writer, release) = StartWaitingWriter(myLock, prioritized: false);

        Assert.True(myLock.TryLockReadOnly(out var secondReader));
        secondReader.Dispose();

        reader.Dispose();
        WaitUntil(() => myLock.IsWriteLocked, "Writer did not acquire the lock.");
        release.Set();
        Assert.True(writer.Join(LongTimeout));
        Assert.False(myLock.IsLocked);
    }

    // Regression: setting null was accepted and made every later lock operation fail with a NullReferenceException.
    [Fact]
    public void DefaultSettings_RejectsNull()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var original = FeatureLock.DefaultSettings;
        try
        {
            Assert.Throws<ArgumentNullException>(() => FeatureLock.DefaultSettings = null);
            Assert.Same(original, FeatureLock.DefaultSettings);
        }
        finally
        {
            FeatureLock.DefaultSettings = original;
        }
    }

    [Fact]
    public void FeatureLockSettings_Clone_IsIndependentCopy()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var original = new FeatureLock.FeatureLockSettings { passiveWaitThreshold = 7, schedulerDelayFactor = 50 };
        var clone = original.Clone();

        Assert.NotSame(original, clone);
        Assert.Equal(7, clone.passiveWaitThreshold);
        Assert.Equal(50, clone.schedulerDelayFactor);
        clone.passiveWaitThreshold = 8;
        Assert.Equal(7, original.passiveWaitThreshold);
    }

    [Fact]
    public void Lock_WithCustomSettings_WorksUnderContention()
    {
        using var testContext = TestHelper.PrepareTestContext();
        // Low thresholds force waiters to sleep, a low scheduler delay factor exercises the sub-millisecond scheduler delay path.
        var settings = new FeatureLock.FeatureLockSettings { passiveWaitThreshold = 0, sleepWaitThreshold = 1, schedulerDelayFactor = 10 };
        var myLock = new FeatureLock(settings);
        int counter = 0;
        var threads = new Thread[4];
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i] = StartThread(() =>
            {
                for (int j = 0; j < 200; j++)
                {
                    using (myLock.Lock()) counter++;
                }
            });
        }
        foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Equal(800, counter);
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public void GetLockFor_ReturnsSameLockForSameObject_AndDifferentForOthers()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var obj1 = new object();
        var obj2 = new object();

        Assert.Same(FeatureLock.GetLockFor(obj1), FeatureLock.GetLockFor(obj1));
        Assert.NotSame(FeatureLock.GetLockFor(obj1), FeatureLock.GetLockFor(obj2));
        Assert.Throws<ArgumentNullException>(() => FeatureLock.GetLockFor(null));
    }

    #region Reentrancy after asynchronous waiting

    // Calls start with a SynchronizationContext set, which makes FeatureLock continue waiting asynchronously instead of spinning.
    // Deliberately not async, so a reentrancy context is placed in the caller's context like with a direct call.
    private static T WithForcedAsyncWaiting<T>(Func<T> start)
    {
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try { return start(); }
        finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
    }

    private static async Task<FeatureLock.LockHandle> SucceededHandle(Task<FeatureLock.LockAttempt> attemptTask)
    {
        Assert.True((await attemptTask.ConfiguredAwait()).Succeeded(out var handle));
        return handle;
    }

    // Holds the write lock in an unrelated context until release is completed.
    private static async Task<(Task holder, TaskCompletionSource<bool> release)> HoldWriteLockElsewhere(FeatureLock myLock)
    {
        var holds = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holder;
        using (ExecutionContext.SuppressFlow())
        {
            holder = Task.Run(async () =>
            {
                using (await myLock.LockAsync().ConfiguredAwait())
                {
                    holds.SetResult(true);
                    await release.Task.ConfiguredAwait();
                }
            });
        }
        await WithTimeout(holds.Task).ConfiguredAwait();
        return (holder, release);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReentrantAsync_AfterAsynchronousWaiting_CallerCanReenter(bool readOnly, bool tryVariant)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var (holder, release) = await HoldWriteLockElsewhere(myLock);

        var outerTask = WithForcedAsyncWaiting(() => tryVariant
            ? SucceededHandle(readOnly ? myLock.TryLockReentrantReadOnlyAsync(LongTimeout) : myLock.TryLockReentrantAsync(LongTimeout))
            : (readOnly ? myLock.LockReentrantReadOnlyAsync() : myLock.LockReentrantAsync()));
        Assert.False(outerTask.IsCompleted);
        Assert.False(myLock.HasValidReentrancyContext);

        release.SetResult(true);
        using (await WithTimeout(outerTask))
        {
            Assert.True(myLock.HasValidReentrancyContext);
            var innerTask = readOnly ? myLock.TryLockReentrantReadOnlyAsync(TimeSpan.Zero) : myLock.TryLockReentrantAsync(TimeSpan.Zero);
            Assert.True((await WithTimeout(innerTask)).Succeeded(out var inner));
            inner.Dispose();
        }

        Assert.False(myLock.HasValidReentrancyContext);
        await WithTimeout(holder);
        Assert.False(myLock.IsLocked);
    }

    [Fact]
    public async Task ReentrantAsync_AfterAsynchronousWaiting_RemovingContextInChildKeepsCallerContext()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var (holder, release) = await HoldWriteLockElsewhere(myLock);

        var outerTask = WithForcedAsyncWaiting(() => myLock.LockReentrantAsync());
        release.SetResult(true);
        using (await WithTimeout(outerTask))
        {
            await Task.Run(() =>
            {
                Assert.True(myLock.HasValidReentrancyContext);
                myLock.RemoveReentrancyContext();
                Assert.False(myLock.HasValidReentrancyContext);
            });
            Assert.True(myLock.HasValidReentrancyContext);
        }

        Assert.False(myLock.HasValidReentrancyContext);
        await WithTimeout(holder);
    }

    [Fact]
    public async Task TryLockReentrantAsync_TimedOutAfterAsynchronousWaiting_LeavesNoReentrancyContext()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        var (holder, release) = await HoldWriteLockElsewhere(myLock);

        var attemptTask = WithForcedAsyncWaiting(() => myLock.TryLockReentrantAsync(TimeSpan.FromMilliseconds(30)));
        Assert.False((await WithTimeout(attemptTask)).Succeeded(out _));
        Assert.False(myLock.HasValidReentrancyContext);

        release.SetResult(true);
        await WithTimeout(holder);
        Assert.False(myLock.HasValidReentrancyContext);
        Assert.False(myLock.IsLocked);
    }

    #endregion Reentrancy after asynchronous waiting

    #region Bounded synchronous waiting of async attempts

    // Runs on a dedicated thread without SynchronizationContext, where an async attempt formerly kept waiting synchronously
    // in the calling thread until the lock was acquired, so a caller that releases the lock afterwards blocked forever.
    private static async Task AssertAsyncAttemptReturnsBeforeLockIsReleased(Func<Action> holdLock, Func<Task<Action>> startAttempt)
    {
        var result = new TaskCompletionSource<(bool returnedIncomplete, bool acquiredAfterRelease)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var releaseHolder = holdLock();
                var attempt = startAttempt();
                bool returnedIncomplete = !attempt.IsCompleted;
                releaseHolder();
                bool acquired = attempt.Wait(LongTimeout);
                if (acquired) attempt.Result();
                result.SetResult((returnedIncomplete, acquired));
            }
            catch (Exception e)
            {
                result.TrySetException(e);
            }
        });
        // On failure the thread may wait forever, so it must not keep the test host alive.
        thread.IsBackground = true;
        thread.Start();

        Assert.Same(result.Task, await Task.WhenAny(result.Task, Task.Delay(LongTimeout)));
        var (returnedIncomplete, acquiredAfterRelease) = await result.Task;
        Assert.True(returnedIncomplete);
        Assert.True(acquiredAfterRelease);
    }

    [Theory]
    [InlineData("LockAsync")]
    [InlineData("LockAsyncPrioritized")]
    [InlineData("LockReadOnlyAsync")]
    [InlineData("TryLockAsync")]
    [InlineData("LockReentrantAsync")]
    public async Task AsyncAttempt_WhileLockIsHeld_ReturnsToCallerBeforeAcquiring(string variant)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();

        await AssertAsyncAttemptReturnsBeforeLockIsReleased(
            () => { var holder = myLock.Lock(); return () => holder.Dispose(); },
            async () =>
            {
                FeatureLock.LockHandle handle;
                switch (variant)
                {
                    case "LockAsync": handle = await myLock.LockAsync(); break;
                    case "LockAsyncPrioritized": handle = await myLock.LockAsync(true); break;
                    case "LockReadOnlyAsync": handle = await myLock.LockReadOnlyAsync(); break;
                    case "TryLockAsync": Assert.True((await myLock.TryLockAsync(LongTimeout)).Succeeded(out handle)); break;
                    default: handle = await myLock.LockReentrantAsync(); break;
                }
                return () => handle.Dispose();
            });

        Assert.False(myLock.IsLocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsyncUpgrade_WhileOtherReaderIsActive_ReturnsToCallerBeforeUpgrading(bool tryVariant)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var myLock = new FeatureLock();
        FeatureLock.LockHandle reentrantReadHandle = default;

        await AssertAsyncAttemptReturnsBeforeLockIsReleased(
            () =>
            {
                var otherReader = myLock.LockReadOnly();
                reentrantReadHandle = myLock.LockReentrantReadOnly();
                return () => otherReader.Dispose();
            },
            async () =>
            {
                FeatureLock.LockHandle upgraded;
                if (tryVariant) Assert.True((await myLock.TryLockReentrantAsync(LongTimeout)).Succeeded(out upgraded));
                else upgraded = await myLock.LockReentrantAsync();
                Assert.True(myLock.IsWriteLocked);
                return () =>
                {
                    upgraded.Dispose();
                    reentrantReadHandle.Dispose();
                };
            });

        Assert.False(myLock.IsLocked);
    }

    #endregion Bounded synchronous waiting of async attempts
}

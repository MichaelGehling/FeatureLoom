using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization;

public class MicroValueLockTests
{
    // MicroValueLock is a mutable struct: it must live in a non-readonly field of a class to be shared.
    private sealed class Holder
    {
        public MicroValueLock Lock;
    }

    // Polls until the condition is true, without a tight upper time bound.
    private static bool WaitUntil(Func<bool> condition)
    {
        var timeout = new TimeFrame(10.Seconds());
        while (!condition())
        {
            if (timeout.Elapsed()) return false;
            Thread.Sleep(1);
        }
        return true;
    }

    [Fact]
    public void WriteLockIsExclusive()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        Assert.False(h.Lock.IsLocked);
        Assert.True(h.Lock.TryEnter());
        Assert.True(h.Lock.IsLocked);
        Assert.False(h.Lock.TryEnter());
        Assert.False(h.Lock.TryEnter(prioritized: true));
        Assert.False(h.Lock.TryEnterReadOnly());
        Assert.False(h.Lock.TryEnterReadOnly(prioritized: true));
        h.Lock.Exit();
        Assert.False(h.Lock.IsLocked);

        h.Lock.Enter();
        Assert.True(h.Lock.IsLocked);
        h.Lock.Exit();
        h.Lock.Enter(prioritized: true);
        h.Lock.Exit();
        Assert.False(h.Lock.IsLocked);
    }

    [Fact]
    public void ReadLocksAreSharedAndBlockWriters()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        Assert.True(h.Lock.TryEnterReadOnly());
        h.Lock.EnterReadOnly();
        h.Lock.EnterReadOnly(prioritized: true);
        Assert.True(h.Lock.TryEnterReadOnly(TimeSpan.Zero));
        Assert.False(h.Lock.TryEnter());

        h.Lock.ExitReadOnly();
        h.Lock.ExitReadOnly();
        h.Lock.ExitReadOnly();
        Assert.True(h.Lock.IsLocked);
        Assert.False(h.Lock.TryEnter());
        h.Lock.ExitReadOnly();
        Assert.False(h.Lock.IsLocked);

        Assert.True(h.Lock.TryEnter());
        h.Lock.Exit();
    }

    [Fact]
    public void TimedTryEnterFailsAfterTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        h.Lock.Enter();
        Assert.False(h.Lock.TryEnter(30.Milliseconds()));
        Assert.False(h.Lock.TryEnter(30.Milliseconds(), prioritized: true));
        Assert.False(h.Lock.TryEnterReadOnly(30.Milliseconds()));
        Assert.False(h.Lock.TryEnterReadOnly(30.Milliseconds(), prioritized: true));
        h.Lock.Exit();

        // A failed prioritized attempt must not leave the priority flag set.
        Assert.True(h.Lock.TryEnterReadOnly());
        h.Lock.ExitReadOnly();
        Assert.True(h.Lock.TryEnter());
        h.Lock.Exit();
    }

    [Fact]
    public void ZeroOrNegativeTimeoutMeansSingleAttempt()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        Assert.True(h.Lock.TryEnter(TimeSpan.Zero));
        // Current semantics (also for InfiniteTimeSpan): no waiting, so these return instead of spinning forever.
        Assert.False(h.Lock.TryEnter(TimeSpan.Zero));
        Assert.False(h.Lock.TryEnter(TimeSpan.FromSeconds(-1)));
        Assert.False(h.Lock.TryEnter(Timeout.InfiniteTimeSpan));
        Assert.False(h.Lock.TryEnterReadOnly(TimeSpan.Zero));
        Assert.False(h.Lock.TryEnterReadOnly(Timeout.InfiniteTimeSpan));
        h.Lock.Exit();
        Assert.True(h.Lock.TryEnterReadOnly(Timeout.InfiniteTimeSpan));
        h.Lock.ExitReadOnly();
    }

    [Fact]
    public void TimedTryEnterSucceedsWhenReleasedByOtherThread()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        foreach (bool readOnly in new[] { false, true })
        {
            using var acquired = new ManualResetEventSlim(false);
            var holderTask = Task.Run(() =>
            {
                h.Lock.Enter();
                acquired.Set();
                Thread.Sleep(50);
                h.Lock.Exit();
            });
            Assert.True(acquired.Wait(10.Seconds()));
            if (readOnly)
            {
                Assert.True(h.Lock.TryEnterReadOnly(10.Seconds()));
                h.Lock.ExitReadOnly();
            }
            else
            {
                Assert.True(h.Lock.TryEnter(10.Seconds()));
                h.Lock.Exit();
            }
            Assert.True(holderTask.Wait(10.Seconds()));
        }
        Assert.False(h.Lock.IsLocked);
    }

    [Fact]
    public void WaitingPrioritizedWriterBlocksNonPrioritizedAttempts()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        h.Lock.EnterReadOnly();
        var writer = Task.Run(() =>
        {
            h.Lock.Enter(prioritized: true);
            h.Lock.Exit();
        });

        // As soon as the writer waits, new non-prioritized readers are rejected.
        Assert.True(WaitUntil(() =>
        {
            if (!h.Lock.TryEnterReadOnly()) return true;
            h.Lock.ExitReadOnly();
            return false;
        }));
        Assert.False(h.Lock.TryEnter());

        // Prioritized readers still get in.
        Assert.True(h.Lock.TryEnterReadOnly(prioritized: true));
        h.Lock.ExitReadOnly();

        h.Lock.ExitReadOnly();
        Assert.True(writer.Wait(10.Seconds()));
        Assert.False(h.Lock.IsLocked);
        Assert.True(h.Lock.TryEnterReadOnly());
        h.Lock.ExitReadOnly();
    }

    [Fact]
    public void WaitingWriterBlocksNewReadersToPreventStarvation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        h.Lock.EnterReadOnly();
        var writer = Task.Run(() =>
        {
            h.Lock.Enter();
            h.Lock.Exit();
        });

        Assert.True(WaitUntil(() =>
        {
            if (!h.Lock.TryEnterReadOnly()) return true;
            h.Lock.ExitReadOnly();
            return false;
        }));

        h.Lock.ExitReadOnly();
        Assert.True(writer.Wait(10.Seconds()));
        Assert.True(h.Lock.TryEnterReadOnly());
        h.Lock.ExitReadOnly();
        Assert.False(h.Lock.IsLocked);
    }

    [Fact]
    public void ConcurrentAccessKeepsWritersExclusive()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        int counter = 0;
        int writersInside = 0;
        bool violation = false;
        var tasks = new Task[4];
        for (int t = 0; t < tasks.Length; t++)
        {
            bool prioritized = t == 0;
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 10_000; i++)
                {
                    h.Lock.Enter(prioritized);
                    if (Interlocked.Increment(ref writersInside) != 1) violation = true;
                    counter++;
                    Interlocked.Decrement(ref writersInside);
                    h.Lock.Exit();

                    h.Lock.EnterReadOnly(prioritized);
                    if (Volatile.Read(ref writersInside) != 0) violation = true;
                    h.Lock.ExitReadOnly();
                }
            });
        }
        Assert.True(Task.WaitAll(tasks, 30.Seconds()));
        Assert.False(violation);
        Assert.Equal(40_000, counter);
        Assert.False(h.Lock.IsLocked);
    }

#if DEBUG
    [Fact]
    public void MisuseIsDetectedInDebugBuilds()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var h = new Holder();
        Assert.Throws<MicroValueLock.MicroValueLockException>(() => h.Lock.Exit());
        Assert.Throws<MicroValueLock.MicroValueLockException>(() => h.Lock.ExitReadOnly());

        h.Lock.EnterReadOnly();
        Assert.Throws<MicroValueLock.MicroValueLockException>(() => h.Lock.Exit());
        h.Lock.ExitReadOnly();

        h.Lock.Enter();
        var e = Assert.Throws<MicroValueLock.MicroValueLockException>(() => h.Lock.ExitReadOnly());
        Assert.Contains("ExitReadOnly()", e.Message);
        h.Lock.Exit();
        Assert.False(h.Lock.IsLocked);
    }
#endif

    [Fact]
    public void ExceptionConstructorsKeepMessageAndInnerException()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var inner = new InvalidOperationException("inner");
        Assert.Equal("msg", new MicroValueLock.MicroValueLockException("msg").Message);
        Assert.Same(inner, new MicroValueLock.MicroValueLockException("msg", inner).InnerException);
        Assert.NotNull(new MicroValueLock.MicroValueLockException().Message);
    }
}

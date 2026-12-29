using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization;

public class TaskExtensionsTests
{
    [Fact]
    public async Task TryWaitAsyncReturnsTrueWhenTaskCompletes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = tcs.Task.TryWaitAsync(10.Seconds());
        tcs.SetResult(true);
        Assert.True(await waiting);

        Assert.True(await Task.CompletedTask.TryWaitAsync());
        Assert.True(await Task.CompletedTask.TryWaitAsync(10.Seconds()));
        Assert.True(await Task.CompletedTask.TryWaitAsync(CancellationToken.None));
        Assert.True(await Task.CompletedTask.TryWaitAsync(10.Seconds(), CancellationToken.None));
    }

    [Fact]
    public async Task TryWaitAsyncReturnsFalseOnTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await tcs.Task.TryWaitAsync(50.Milliseconds()));
        Assert.False(await tcs.Task.TryWaitAsync(50.Milliseconds(), CancellationToken.None));
        Assert.False(await tcs.Task.TryWaitAsync(TimeSpan.Zero));
        Assert.False(await tcs.Task.TryWaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task TryWaitAsyncTreatsInfiniteTimeSpanAsInfinite()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var withoutToken = tcs.Task.TryWaitAsync(Timeout.InfiniteTimeSpan);
        var withToken = tcs.Task.TryWaitAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);

        Assert.False(withoutToken.IsCompleted);
        Assert.False(withToken.IsCompleted);

        tcs.SetResult(true);

        Assert.True(await withoutToken);
        Assert.True(await withToken);
    }

    [Fact]
    public void TryWaitAsyncRejectsInvalidTimeoutsSynchronously()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tooLarge = TimeSpan.FromMilliseconds((double)uint.MaxValue);

        // Thrown synchronously, not returned as a faulted task, consistent with Task.Delay/Task.WaitAsync.
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = tcs.Task.TryWaitAsync(TimeSpan.FromMilliseconds(-2)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = tcs.Task.TryWaitAsync(TimeSpan.FromSeconds(-1)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = tcs.Task.TryWaitAsync(tooLarge); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = tcs.Task.TryWaitAsync(TimeSpan.FromMilliseconds(-2), CancellationToken.None); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = tcs.Task.TryWaitAsync(tooLarge, CancellationToken.None); });

        // Validation happens even for already completed tasks, so the contract does not depend on timing.
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Task.CompletedTask.TryWaitAsync(TimeSpan.FromSeconds(-1)); });
    }

    [Fact]
    public async Task TryWaitAsyncReturnsFalseOnCancellation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var withoutTimeout = tcs.Task.TryWaitAsync(cts.Token);
        var withTimeout = tcs.Task.TryWaitAsync(10.Seconds(), cts.Token);

        cts.Cancel();

        Assert.False(await withoutTimeout);
        Assert.False(await withTimeout);

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        Assert.False(await tcs.Task.TryWaitAsync(cancelledCts.Token));
        Assert.False(await tcs.Task.TryWaitAsync(10.Seconds(), cancelledCts.Token));
    }

    [Fact]
    public async Task TryWaitAsyncNeverThrowsOnFaultedOrCancelledTask()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var faulted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingForFault = faulted.Task.TryWaitAsync();
        var waitingForFaultWithToken = faulted.Task.TryWaitAsync(CancellationToken.None);
        var waitingForFaultWithTimeout = faulted.Task.TryWaitAsync(10.Seconds());
        var waitingForFaultWithBoth = faulted.Task.TryWaitAsync(10.Seconds(), CancellationToken.None);
        faulted.SetException(new InvalidOperationException("test"));

        Assert.False(await waitingForFault);
        Assert.False(await waitingForFaultWithToken);
        Assert.False(await waitingForFaultWithTimeout);
        Assert.False(await waitingForFaultWithBoth);

        // Already faulted / cancelled tasks
        Assert.False(await faulted.Task.TryWaitAsync());
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancelled.SetCanceled();
        Assert.False(await cancelled.Task.TryWaitAsync());
        Assert.False(await cancelled.Task.TryWaitAsync(10.Seconds()));
        Assert.False(await cancelled.Task.TryWaitAsync(CancellationToken.None));
        Assert.False(await cancelled.Task.TryWaitAsync(10.Seconds(), CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryWaitAsyncDoesNotRunContinuationsInsideCancel(bool withTimeout)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        int continuationThreadId = -1;
        var done = new ManualResetEventSlim(false);

        _ = Task.Run(async () =>
        {
            if (withTimeout) await tcs.Task.TryWaitAsync(10.Seconds(), cts.Token);
            else await tcs.Task.TryWaitAsync(cts.Token);
            continuationThreadId = Thread.CurrentThread.ManagedThreadId;
            done.Set();
        });

        Thread.Sleep(50);
        int cancellingThreadId = Thread.CurrentThread.ManagedThreadId;
        cts.Cancel();

        Assert.True(done.Wait(10.Seconds()));
        Assert.NotEqual(cancellingThreadId, continuationThreadId);
    }

    [Fact]
    public void CancellationTokenAsTaskDoesNotRunContinuationsInsideCancel()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var cts = new CancellationTokenSource();
        var task = cts.Token.AsTask();

        int continuationThreadId = -1;
        var done = new ManualResetEventSlim(false);

        _ = task.ContinueWith(_ =>
        {
            continuationThreadId = Thread.CurrentThread.ManagedThreadId;
            done.Set();
        }, TaskContinuationOptions.ExecuteSynchronously);

        Thread.Sleep(50);
        int cancellingThreadId = Thread.CurrentThread.ManagedThreadId;
        cts.Cancel();

        Assert.True(done.Wait(10.Seconds()));
        Assert.NotEqual(cancellingThreadId, continuationThreadId);
    }

    [Fact]
    public async Task CancellationTokenAsTaskCompletesOnCancellation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var cts = new CancellationTokenSource();
        var task = cts.Token.AsTask();
        Assert.False(task.IsCompleted);

        cts.Cancel();
        Assert.True(await task.TryWaitAsync(10.Seconds()));

        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        Assert.True(alreadyCancelled.Token.AsTask().IsCompleted);

        Assert.False(CancellationToken.None.AsTask().IsCompleted);
    }

    [Fact]
    public void SuspendRemovesAndRestoresTheCurrentSynchronizationContext()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var original = new SynchronizationContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(original);

            using (SynchronizationContext.Current.Suspend())
            {
                Assert.Null(SynchronizationContext.Current);
            }
            Assert.Same(original, SynchronizationContext.Current);

            // Even when called on a foreign context, the context that was current gets restored.
            using (new SynchronizationContext().Suspend())
            {
                Assert.Null(SynchronizationContext.Current);
            }
            Assert.Same(original, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void SuspendWithoutCurrentContextIsANoOp()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(null);
            using (SynchronizationContext.Current.Suspend())
            {
                Assert.Null(SynchronizationContext.Current);
            }
            Assert.Null(SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void WaitForUnwrapsExceptionsByDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var failing = Task.Run(() => throw new InvalidOperationException("test"));
        Assert.Throws<InvalidOperationException>(() => failing.WaitFor());

        var failingAgain = Task.Run(() => throw new InvalidOperationException("test"));
        Assert.Throws<AggregateException>(() => failingAgain.WaitFor(unwrapException: false));
    }

    // Resumes on the captured SynchronizationContext, which is what makes blocking on it deadlock-prone.
    private static async Task ResumeOnCapturedContextAsync()
    {
        await Task.Delay(20).ConfigureAwait(true);
    }

    [Fact]
    public void SuspendAroundTheInvocationPreventsSyncOverAsyncDeadlock()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var context = new SingleThreadSynchronizationContext();

        Exception error = null;
        var finished = new ManualResetEventSlim(false);

        context.Post(_ =>
        {
            try
            {
                // The async method must be STARTED inside the suspended region, because its continuation
                // captures SynchronizationContext.Current when the await is reached. Suspending only around
                // the blocking wait would be too late and would still deadlock.
                using (SynchronizationContext.Current.Suspend())
                {
                    ResumeOnCapturedContextAsync().WaitFor();
                }
                Assert.NotNull(SynchronizationContext.Current); // context must be restored afterwards
            }
            catch (Exception e)
            {
                error = e;
            }
            finished.Set();
        }, null);

        Assert.True(finished.Wait(10.Seconds()));
        Assert.Null(error);
    }

    // WaitForUsesGlobalUnwrapExceptionsDefault moved to AwaitConfigGlobalDefaultTests (non-parallel collection).

    [Fact]
    public void PublicMethodsRejectNullTaskSynchronously()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Task task = null;
        Task<int> intTask = null;
        Task<(bool, int)> tupleTask = null;

        Assert.Throws<ArgumentNullException>(() => task.WaitFor());
        Assert.Throws<ArgumentNullException>(() => intTask.WaitFor());
        Assert.Throws<ArgumentNullException>(() => tupleTask.WaitFor(out int _));
        Assert.Throws<ArgumentNullException>(() => task.WaitFor(1.Seconds()));
        Assert.Throws<ArgumentNullException>(() => intTask.WaitFor(1.Seconds(), out int _));
        Assert.Throws<ArgumentNullException>(() => { _ = task.TryWaitAsync(); });
        Assert.Throws<ArgumentNullException>(() => { _ = task.TryWaitAsync(1.Seconds()); });
        Assert.Throws<ArgumentNullException>(() => { _ = task.TryWaitAsync(CancellationToken.None); });
        Assert.Throws<ArgumentNullException>(() => { _ = task.TryWaitAsync(1.Seconds(), CancellationToken.None); });
    }

    [Fact]
    public void WaitForTupleSplitsResult()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(Task.FromResult((true, 5)).WaitFor(out int value));
        Assert.Equal(5, value);
        Assert.False(Task.FromResult((false, 6)).WaitFor(out value));
        Assert.Equal(6, value);
        Assert.Equal(7, Task.FromResult(7).WaitFor());
    }

    [Fact]
    public void BoundedWaitForReturnsTrueWhenTaskCompletesInTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(Task.CompletedTask.WaitFor(TimeSpan.Zero));
        Assert.True(Task.FromResult(1).WaitFor(TimeSpan.Zero, out int result));
        Assert.Equal(1, result);

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfiguredAwait();
            tcs.SetResult(2);
        });
        Assert.True(tcs.Task.WaitFor(10.Seconds(), out result));
        Assert.Equal(2, result);
        Assert.True(((Task)tcs.Task).WaitFor(10.Seconds()));

        var infinite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfiguredAwait();
            infinite.SetResult(true);
        });
        Assert.True(infinite.Task.WaitFor(Timeout.InfiniteTimeSpan, out bool infiniteResult));
        Assert.True(infiniteResult);
    }

    [Fact]
    public void BoundedWaitForReturnsFalseOnTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(tcs.Task.WaitFor(TimeSpan.Zero));
        Assert.False(tcs.Task.WaitFor(50.Milliseconds()));
        Assert.False(tcs.Task.WaitFor(50.Milliseconds(), out int result));
        Assert.Equal(default, result);
        Assert.False(tcs.Task.IsCompleted);
    }

    [Fact]
    public void BoundedWaitForThrowsTaskFailureAccordingToUnwrapSetting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var failed = Task.FromException<int>(new FormatException("fail"));
        Assert.Throws<FormatException>(() => failed.WaitFor(TimeSpan.Zero, unwrapException: true));
        Assert.Throws<FormatException>(() => failed.WaitFor(TimeSpan.Zero, out _, unwrapException: true));
        var wrapped = Assert.Throws<AggregateException>(() => failed.WaitFor(TimeSpan.Zero, unwrapException: false));
        Assert.IsType<FormatException>(wrapped.InnerException);
        wrapped = Assert.Throws<AggregateException>(() => failed.WaitFor(TimeSpan.Zero, out _, unwrapException: false));
        Assert.IsType<FormatException>(wrapped.InnerException);

        // Failing while being waited for.
        var failingLater = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfiguredAwait();
            failingLater.SetException(new FormatException("fail"));
        });
        Assert.Throws<FormatException>(() => failingLater.Task.WaitFor(10.Seconds(), out _, unwrapException: true));

        var cancelledLater = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfiguredAwait();
            cancelledLater.SetCanceled();
        });
        Assert.Throws<TaskCanceledException>(() => cancelledLater.Task.WaitFor(10.Seconds(), unwrapException: true));
        wrapped = Assert.Throws<AggregateException>(() => cancelledLater.Task.WaitFor(10.Seconds(), unwrapException: false));
        Assert.IsType<TaskCanceledException>(wrapped.InnerException);
    }

    [Fact]
    public void BoundedWaitForRejectsInvalidTimeouts()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tooLarge = TimeSpan.FromMilliseconds((double)int.MaxValue + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => Task.CompletedTask.WaitFor(TimeSpan.FromMilliseconds(-2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Task.CompletedTask.WaitFor(tooLarge));
        Assert.Throws<ArgumentOutOfRangeException>(() => Task.FromResult(1).WaitFor(TimeSpan.FromSeconds(-1), out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => Task.FromResult(1).WaitFor(tooLarge, out _));
    }

    [Fact]
    public void BoundedWaitForDoesNotChangeExistingOverloadResolution()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // `default` and `null` still bind to the unbounded WaitFor(bool?) overloads.
        Task.CompletedTask.WaitFor(default);
        Task.CompletedTask.WaitFor(null);
        Assert.Equal(3, Task.FromResult(3).WaitFor(default));
        Assert.True(Task.FromResult((true, 4)).WaitFor(out int value, default));
        Assert.Equal(4, value);
    }
}

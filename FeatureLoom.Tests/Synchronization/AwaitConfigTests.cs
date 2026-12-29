using FeatureLoom.Helpers;
using System;
using System.Threading;
using System.Threading.Tasks;
// The ValueTask overloads of AwaitConfig do not exist in the netstandard2.0 build of Core (used by the net8.0 and net48 test runs).
#if !CORE_NETSTANDARD2_0
using System.Threading.Tasks.Sources;
#endif
using Xunit;

namespace FeatureLoom.Synchronization;

/// <summary>
/// Tests that change the global <see cref="AwaitConfig"/> switches must run in this collection:
/// it is never executed in parallel with any other test, so no other test observes the changed defaults.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AwaitConfigGlobalStateCollection
{
    public const string Name = "AwaitConfig global state";
}

// Shared helpers for the AwaitConfig tests.
internal static class AwaitConfigTestHelpers
{
    // Counts posts, so a test can see if a continuation was marshalled back to the captured context.
    public sealed class CountingContext : SynchronizationContext
    {
        public int Posts;

        public override void Post(SendOrPostCallback d, object state)
        {
            Interlocked.Increment(ref Posts);
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }
    }

    /// <summary>
    /// Starts <paramref name="awaitPending"/> with a pending task while a <see cref="CountingContext"/> is current,
    /// completes the task and returns how often the continuation was posted to the context.
    /// </summary>
    public static int CountContextPosts(Func<Task<bool>, Task> awaitPending)
    {
        var context = new CountingContext();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = SynchronizationContext.Current;
        Task running;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            // The async lambda runs synchronously up to its first await, where it captures the current context.
            running = awaitPending(tcs.Task);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        Assert.False(running.IsCompleted);
        tcs.SetResult(true);
        Assert.True(running.Wait(TimeSpan.FromSeconds(10)));
        return Volatile.Read(ref context.Posts);
    }

    public static Task FailingTask() => Task.FromException(new InvalidOperationException("fail"));
    public static Task<T> FailingTaskOf<T>() => Task.FromException<T>(new InvalidOperationException("fail"));

#if !CORE_NETSTANDARD2_0
    // A ValueTask source like the ones used by sockets/channels: GetResult must not be called before completion.
    public sealed class ManualValueTaskSource<T> : IValueTaskSource<T>, IValueTaskSource
    {
        // Mutable struct, must not be readonly.
        private ManualResetValueTaskSourceCore<T> core = new ManualResetValueTaskSourceCore<T> { RunContinuationsAsynchronously = true };

        public ValueTask<T> Task => new ValueTask<T>(this, core.Version);
        public ValueTask VoidTask => new ValueTask(this, core.Version);
        public void SetResult(T result) => core.SetResult(result);
        public void SetException(Exception exception) => core.SetException(exception);
        public T GetResult(short token) => core.GetResult(token);
        void IValueTaskSource.GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) => core.OnCompleted(continuation, state, token, flags);
    }

    public static void CompleteLater(Action complete) => _ = Task.Run(async () =>
    {
        await Task.Delay(50).ConfiguredAwait();
        complete();
    });
#endif
}

public class AwaitConfigTests
{
    [Fact]
    public void ConfiguredAwait_ExplicitTrue_ResumesOnCapturedContext()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await ((Task)t).ConfiguredAwait(true)) > 0);
        Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await t.ConfiguredAwait(true)) > 0);
#if !CORE_NETSTANDARD2_0
        Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await new ValueTask(t).ConfiguredAwait(true)) > 0);
        Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await new ValueTask<bool>(t).ConfiguredAwait(true)) > 0);
#endif
    }

    [Fact]
    public void ConfiguredAwait_ExplicitFalse_DoesNotResumeOnCapturedContext()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await ((Task)t).ConfiguredAwait(false)));
        Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await t.ConfiguredAwait(false)));
#if !CORE_NETSTANDARD2_0
        Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await new ValueTask(t).ConfiguredAwait(false)));
        Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await new ValueTask<bool>(t).ConfiguredAwait(false)));
#endif
    }

    [Fact]
    public async Task ConfiguredAwait_ReturnsResultAndPropagatesExceptions()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(5, await Task.FromResult(5).ConfiguredAwait(false));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await AwaitConfigTestHelpers.FailingTask().ConfiguredAwait(false));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await AwaitConfigTestHelpers.FailingTaskOf<int>().ConfiguredAwait(false));
#if !CORE_NETSTANDARD2_0
        Assert.Equal(6, await new ValueTask<int>(6).ConfiguredAwait(false));
        await new ValueTask().ConfiguredAwait(false);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await new ValueTask(AwaitConfigTestHelpers.FailingTask()).ConfiguredAwait(false));
#endif
    }

    [Fact]
    public void WaitConfigured_Task_ReturnsAndBlocksUntilCompletion()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Task.CompletedTask.WaitConfigured(true);
        Task.CompletedTask.WaitConfigured(false);
        Assert.Equal(3, Task.FromResult(3).WaitConfigured(true));
        Assert.Equal(3, Task.FromResult(3).WaitConfigured(false));

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfiguredAwait();
            tcs.SetResult(4);
        });
        Assert.Equal(4, tcs.Task.WaitConfigured(true));
        tcs.Task.WaitConfigured(false);
    }

    [Fact]
    public void WaitConfigured_Task_ExplicitUnwrapping()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<InvalidOperationException>(() => AwaitConfigTestHelpers.FailingTask().WaitConfigured(true));
        Assert.Throws<InvalidOperationException>(() => AwaitConfigTestHelpers.FailingTaskOf<int>().WaitConfigured(true));
        var wrapped = Assert.Throws<AggregateException>(() => AwaitConfigTestHelpers.FailingTask().WaitConfigured(false));
        Assert.IsType<InvalidOperationException>(wrapped.InnerException);
        wrapped = Assert.Throws<AggregateException>(() => AwaitConfigTestHelpers.FailingTaskOf<int>().WaitConfigured(false));
        Assert.IsType<InvalidOperationException>(wrapped.InnerException);

        var cancelled = Task.FromCanceled<int>(new CancellationToken(true));
        Assert.Throws<TaskCanceledException>(() => cancelled.WaitConfigured(true));
        Assert.Throws<AggregateException>(() => cancelled.WaitConfigured(false));
    }

#if !CORE_NETSTANDARD2_0
    [Fact]
    public void WaitConfigured_CompletedValueTask()
    {
        using var testContext = TestHelper.PrepareTestContext();

        new ValueTask().WaitConfigured(true);
        new ValueTask().WaitConfigured(false);
        Assert.Equal(7, new ValueTask<int>(7).WaitConfigured(true));
        Assert.Equal(7, new ValueTask<int>(7).WaitConfigured(false));

        Assert.Throws<InvalidOperationException>(() => new ValueTask(AwaitConfigTestHelpers.FailingTask()).WaitConfigured(true));
        Assert.Throws<InvalidOperationException>(() => new ValueTask<int>(AwaitConfigTestHelpers.FailingTaskOf<int>()).WaitConfigured(true));
        var wrapped = Assert.Throws<AggregateException>(() => new ValueTask(AwaitConfigTestHelpers.FailingTask()).WaitConfigured(false));
        Assert.IsType<InvalidOperationException>(wrapped.InnerException);
        wrapped = Assert.Throws<AggregateException>(() => new ValueTask<int>(AwaitConfigTestHelpers.FailingTaskOf<int>()).WaitConfigured(false));
        Assert.IsType<InvalidOperationException>(wrapped.InnerException);
    }

    [Fact]
    public void WaitConfigured_PendingTaskBackedValueTask_Blocks()
    {
        using var testContext = TestHelper.PrepareTestContext();

        foreach (bool unwrap in new[] { true, false })
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwaitConfigTestHelpers.CompleteLater(() => tcs.SetResult(8));
            Assert.Equal(8, new ValueTask<int>(tcs.Task).WaitConfigured(unwrap));

            var voidTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwaitConfigTestHelpers.CompleteLater(() => voidTcs.SetResult(true));
            new ValueTask(voidTcs.Task).WaitConfigured(unwrap);
            Assert.True(voidTcs.Task.IsCompleted);
        }
    }

    // Regression: with unwrapping, GetResult() was called on the pending ValueTask, which throws InvalidOperationException
    // for IValueTaskSource-backed value tasks instead of blocking.
    [Fact]
    public void WaitConfigured_PendingSourceBackedValueTask_Blocks()
    {
        using var testContext = TestHelper.PrepareTestContext();

        foreach (bool unwrap in new[] { true, false })
        {
            var source = new AwaitConfigTestHelpers.ManualValueTaskSource<int>();
            AwaitConfigTestHelpers.CompleteLater(() => source.SetResult(9));
            Assert.Equal(9, source.Task.WaitConfigured(unwrap));

            var voidSource = new AwaitConfigTestHelpers.ManualValueTaskSource<int>();
            bool completed = false;
            AwaitConfigTestHelpers.CompleteLater(() => { Volatile.Write(ref completed, true); voidSource.SetResult(0); });
            voidSource.VoidTask.WaitConfigured(unwrap);
            Assert.True(Volatile.Read(ref completed));
        }
    }

    [Fact]
    public void WaitConfigured_PendingSourceBackedValueTask_Faulting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // FormatException, because the old bug surfaced as InvalidOperationException.
        var source = new AwaitConfigTestHelpers.ManualValueTaskSource<int>();
        AwaitConfigTestHelpers.CompleteLater(() => source.SetException(new FormatException("fail")));
        Assert.Throws<FormatException>(() => source.Task.WaitConfigured(true));

        source = new AwaitConfigTestHelpers.ManualValueTaskSource<int>();
        AwaitConfigTestHelpers.CompleteLater(() => source.SetException(new FormatException("fail")));
        Assert.Throws<FormatException>(() => source.VoidTask.WaitConfigured(true));

        source = new AwaitConfigTestHelpers.ManualValueTaskSource<int>();
        AwaitConfigTestHelpers.CompleteLater(() => source.SetException(new FormatException("fail")));
        var wrapped = Assert.Throws<AggregateException>(() => source.VoidTask.WaitConfigured(false));
        Assert.IsType<FormatException>(wrapped.InnerException);
    }
#endif
}

[Collection(AwaitConfigGlobalStateCollection.Name)]
public class AwaitConfigGlobalDefaultTests
{
    [Fact]
    public void ConfiguredAwait_WithoutArgument_UsesGlobalContextDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var original = AwaitConfig.ContinueOnCapturedContextByDefault;
        try
        {
            AwaitConfig.ContinueOnCapturedContextByDefault = false;
            Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await ((Task)t).ConfiguredAwait()));
            Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await t.ConfiguredAwait()));

            AwaitConfig.ContinueOnCapturedContextByDefault = true;
            Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await ((Task)t).ConfiguredAwait()) > 0);
            Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await t.ConfiguredAwait()) > 0);
#if !CORE_NETSTANDARD2_0
            Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await new ValueTask(t).ConfiguredAwait()) > 0);
            Assert.True(AwaitConfigTestHelpers.CountContextPosts(async t => await new ValueTask<bool>(t).ConfiguredAwait()) > 0);
#endif
            // An explicit argument still wins over the global default.
            Assert.Equal(0, AwaitConfigTestHelpers.CountContextPosts(async t => await t.ConfiguredAwait(false)));
        }
        finally
        {
            AwaitConfig.ContinueOnCapturedContextByDefault = original;
        }
    }

    [Fact]
    public void WaitConfigured_WithoutArgument_UsesGlobalUnwrapDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var original = AwaitConfig.UnwrapExceptionsByDefault;
        try
        {
            AwaitConfig.UnwrapExceptionsByDefault = true;
            Assert.Throws<InvalidOperationException>(() => AwaitConfigTestHelpers.FailingTask().WaitConfigured());
            Assert.Throws<InvalidOperationException>(() => AwaitConfigTestHelpers.FailingTaskOf<int>().WaitConfigured());
#if !CORE_NETSTANDARD2_0
            Assert.Throws<InvalidOperationException>(() => new ValueTask(AwaitConfigTestHelpers.FailingTask()).WaitConfigured());
            Assert.Throws<InvalidOperationException>(() => new ValueTask<int>(AwaitConfigTestHelpers.FailingTaskOf<int>()).WaitConfigured());
#endif

            AwaitConfig.UnwrapExceptionsByDefault = false;
            Assert.Throws<AggregateException>(() => AwaitConfigTestHelpers.FailingTask().WaitConfigured());
            Assert.Throws<AggregateException>(() => AwaitConfigTestHelpers.FailingTaskOf<int>().WaitConfigured());
#if !CORE_NETSTANDARD2_0
            Assert.Throws<AggregateException>(() => new ValueTask(AwaitConfigTestHelpers.FailingTask()).WaitConfigured());
            Assert.Throws<AggregateException>(() => new ValueTask<int>(AwaitConfigTestHelpers.FailingTaskOf<int>()).WaitConfigured());
#endif

            // An explicit argument still wins over the global default.
            Assert.Throws<InvalidOperationException>(() => AwaitConfigTestHelpers.FailingTask().WaitConfigured(true));
        }
        finally
        {
            AwaitConfig.UnwrapExceptionsByDefault = original;
        }
    }

    // Moved from TaskExtensionsTests, so it does not run in parallel with tests relying on the default.
    [Fact]
    public void WaitForUsesGlobalUnwrapExceptionsDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var original = AwaitConfig.UnwrapExceptionsByDefault;
        try
        {
            AwaitConfig.UnwrapExceptionsByDefault = true;
            Assert.Throws<InvalidOperationException>(() => FailingTask().WaitFor());
            Assert.Throws<InvalidOperationException>(() => FailingTaskOf<int>().WaitFor());

            AwaitConfig.UnwrapExceptionsByDefault = false;
            Assert.Throws<AggregateException>(() => FailingTask().WaitFor());
            Assert.Throws<AggregateException>(() => FailingTaskOf<int>().WaitFor());

            // An explicit argument still wins over the global default.
            Assert.Throws<InvalidOperationException>(() => FailingTask().WaitFor(true));
        }
        finally
        {
            AwaitConfig.UnwrapExceptionsByDefault = original;
        }

        static Task FailingTask() => Task.FromException(new InvalidOperationException("fail"));
        static Task<T> FailingTaskOf<T>() => Task.FromException<T>(new InvalidOperationException("fail"));
    }
}

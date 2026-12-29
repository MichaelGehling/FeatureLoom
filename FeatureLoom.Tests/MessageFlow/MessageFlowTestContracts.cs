using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Reusable contract assertions shared by MessageFlow element tests.
/// </summary>
internal static class MessageFlowTestContracts
{
    /// <summary>
    /// Verifies the complete connection management surface of a message source:
    /// ConnectTo (both overloads), IsConnected, GetConnectedSinks, CountConnectedSinks, NoConnectedSinks,
    /// DisconnectFrom, DisconnectAll and pruning of collected weak references.
    /// The source must be disconnected on entry and is left disconnected.
    /// </summary>
    public static void AssertConnectionManagement(IMessageSource source)
    {
        Assert.True(source.NoConnectedSinks);
        Assert.Equal(0, source.CountConnectedSinks);
        Assert.Empty(source.GetConnectedSinks());

        var sinkA = new QueueReceiver<object>();
        var sinkB = new Forwarder();
        Assert.False(source.IsConnected(sinkA));

        source.ConnectTo(sinkA);
        Assert.Same(sinkB, source.ConnectTo(sinkB));

        Assert.False(source.NoConnectedSinks);
        Assert.Equal(2, source.CountConnectedSinks);
        Assert.True(source.IsConnected(sinkA));
        Assert.True(source.IsConnected(sinkB));
        var sinks = source.GetConnectedSinks();
        Assert.Equal(2, sinks.Length);
        Assert.Contains(sinkA, sinks);
        Assert.Contains(sinkB, sinks);

        source.DisconnectFrom(sinkA);
        Assert.False(source.IsConnected(sinkA));
        Assert.True(source.IsConnected(sinkB));
        Assert.Equal(1, source.CountConnectedSinks);

        source.DisconnectAll();
        Assert.True(source.NoConnectedSinks);
        Assert.False(source.IsConnected(sinkB));
        Assert.Empty(source.GetConnectedSinks());

        // A weakly connected sink that gets collected must no longer be reported.
        var strongSink = new QueueReceiver<object>();
        source.ConnectTo(strongSink);
        ConnectCollectableWeakSink(source);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.Equal(1, source.CountConnectedSinks);
        Assert.Single(source.GetConnectedSinks());
        Assert.True(source.IsConnected(strongSink));
        source.DisconnectAll();
        Assert.True(source.NoConnectedSinks);
        GC.KeepAlive(strongSink);
    }

    /// <summary>
    /// Receives all currently available items of a receiver.
    /// </summary>
    public static T[] Drain<T>(IReceiver<T> receiver)
    {
        var items = new List<T>();
        while (receiver.TryReceive(out T item)) items.Add(item);
        return items.ToArray();
    }

    /// <summary>
    /// Waits (up to 5 s) until the test context recorded at least <paramref name="count"/> logged errors.
    /// </summary>
    public static bool WaitForLoggedErrors(TestHelper.TestContext testContext, int count = 1)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            using (testContext.contextLock.Lock())
            {
                if (testContext.logErrors.Count >= count) return true;
            }
            Thread.Sleep(5);
        }
        return false;
    }

    /// <summary>
    /// Posts a message via one of the three posting variants: 0 = Post(M), 1 = Post(in M), 2 = PostAsync(M).
    /// </summary>
    public static Task PostVariant<M>(IMessageSink sink, M message, int variant)
    {
        switch (variant)
        {
            case 0: sink.Post(message); return Task.CompletedTask;
            case 1: sink.Post(in message); return Task.CompletedTask;
            default: return sink.PostAsync(message);
        }
    }

    /// <summary>
    /// Connects a new sink via weak reference without keeping any strong reference, so it can be collected by the next GC.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ConnectCollectableWeakSink(IMessageSource source)
    {
        source.ConnectTo(new QueueReceiver<object>(), weakReference: true);
    }

    /// <summary>
    /// Performs a full blocking garbage collection including finalizers.
    /// </summary>
    public static void FullGC()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// Verifies that all wait overloads of a signaled handle return true without blocking.
    /// </summary>
    public static async Task AssertSignaledAsync(IAsyncWaitHandle handle)
    {
        var timeout = TimeSpan.FromSeconds(1);
        using var cts = new CancellationTokenSource();

        Assert.False(handle.WouldWait());
        Assert.True(handle.WaitingTask.IsCompleted);
        Assert.True(handle.Wait());
        Assert.True(handle.Wait(timeout));
        Assert.True(handle.Wait(cts.Token));
        Assert.True(handle.Wait(timeout, cts.Token));
        Assert.True(await handle.WaitAsync());
        Assert.True(await handle.WaitAsync(timeout));
        Assert.True(await handle.WaitAsync(cts.Token));
        Assert.True(await handle.WaitAsync(timeout, cts.Token));
    }

    /// <summary>
    /// Verifies that all bounded wait overloads of a non-signaled handle return false on timeout or cancellation.
    /// </summary>
    public static async Task AssertNotSignaledAsync(IAsyncWaitHandle handle)
    {
        var shortTimeout = TimeSpan.FromMilliseconds(10);
        var longTimeout = TimeSpan.FromSeconds(5);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.True(handle.WouldWait());
        Assert.False(handle.WaitingTask.IsCompleted);
        Assert.False(handle.Wait(shortTimeout));
        Assert.False(handle.Wait(cancelled.Token));
        Assert.False(handle.Wait(longTimeout, cancelled.Token));
        Assert.False(await handle.WaitAsync(shortTimeout));
        Assert.False(await handle.WaitAsync(cancelled.Token));
        Assert.False(await handle.WaitAsync(longTimeout, cancelled.Token));
    }
}

using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Tests for <see cref="SourceHelper"/> and <see cref="TypedSourceHelper{T}"/> including the weak-reference
/// and copy-on-write paths of the underlying <see cref="SourceValueHelper"/> / <see cref="TypedSourceValueHelper{T}"/>.
/// </summary>
public class SourceHelperTests
{
    /// <summary>Abstraction over both helpers so every test runs against the untyped and the typed variant.</summary>
    public sealed class HelperAdapter
    {
        public readonly string name;
        public readonly IMessageSource source;
        public readonly Action<int> forward;
        public readonly Action<int> forwardByRef;
        public readonly Func<int, Task> forwardAsync;

        public HelperAdapter(string name, IMessageSource source, Action<int> forward, Action<int> forwardByRef, Func<int, Task> forwardAsync)
        {
            this.name = name;
            this.source = source;
            this.forward = forward;
            this.forwardByRef = forwardByRef;
            this.forwardAsync = forwardAsync;
        }

        public override string ToString() => name;
    }

    private static HelperAdapter CreateHelper(bool typed)
    {
        if (typed)
        {
            var helper = new TypedSourceHelper<int>();
            return new HelperAdapter("typed", helper, m => helper.Forward(m), m => helper.Forward(in m), m => helper.ForwardAsync(m));
        }
        else
        {
            var helper = new SourceHelper();
            return new HelperAdapter("untyped", helper, m => helper.Forward(m), m => helper.Forward(in m), m => helper.ForwardAsync(m));
        }
    }

    private static Task Forward(HelperAdapter helper, int message, int variant)
    {
        switch (variant)
        {
            case 0: helper.forward(message); return Task.CompletedTask;
            case 1: helper.forwardByRef(message); return Task.CompletedTask;
            default: return helper.forwardAsync(message);
        }
    }

    /// <summary>Sink whose PostAsync stays pending until released.</summary>
    private sealed class PendingSink : IMessageSink
    {
        private readonly TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<object> received = new List<object>();

        public void Post<M>(in M message) => received.Add(message);
        public void Post<M>(M message) => received.Add(message);
        public Task PostAsync<M>(M message)
        {
            received.Add(message);
            return tcs.Task;
        }
        public void Release() => tcs.TrySetResult(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectionManagement(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        MessageFlowTestContracts.AssertConnectionManagement(helper.source);
        Assert.False(helper.source.IsConnected(null));
    }

    [Fact]
    public void TypedHelperReportsSentMessageType()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(typeof(int), new TypedSourceHelper<int>().SentMessageType);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task ForwardsToAllSinksInOrderAndIgnoresUnconnected(bool typed, int variant)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        await Forward(helper, 0, variant); // not connected: no-op

        var order = new List<string>();
        helper.source.ProcessMessage<int>(m => order.Add($"A{m}"));
        helper.source.ProcessMessage<int>(m => order.Add($"B{m}"));
        await Forward(helper, 1, variant);

        Assert.Equal(new[] { "A1", "B1" }, order);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task CollectedWeakSinksArePrunedWhileForwarding(bool typed, int variant)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        var strong = new QueueReceiver<int>();
        MessageFlowTestContracts.ConnectCollectableWeakSink(helper.source);
        helper.source.ConnectTo(strong);
        MessageFlowTestContracts.FullGC();

        await Forward(helper, 1, variant);

        Assert.Equal(new[] { 1 }, MessageFlowTestContracts.Drain(strong));
        Assert.Single(helper.source.GetConnectedSinks());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleCollectedWeakSinkIsPrunedByForwardAsync(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        MessageFlowTestContracts.ConnectCollectableWeakSink(helper.source);
        MessageFlowTestContracts.FullGC();

        var task = helper.forwardAsync(1);

        Assert.True(task.IsCompleted);
        await task;
        Assert.True(helper.source.NoConnectedSinks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingAsyncSinkIsAwaitedBeforeRemainingSinksAndCollectedSinksArePruned(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        var pending = new PendingSink();
        var last = new QueueReceiver<int>();
        helper.source.ConnectTo(pending);
        MessageFlowTestContracts.ConnectCollectableWeakSink(helper.source);
        helper.source.ConnectTo(last);
        MessageFlowTestContracts.FullGC();

        var task = helper.forwardAsync(7);

        Assert.False(task.IsCompleted);
        Assert.Equal(new object[] { 7 }, pending.received);
        Assert.True(last.IsEmpty);

        pending.Release();
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Equal(new[] { 7 }, MessageFlowTestContracts.Drain(last));
        Assert.Equal(2, helper.source.GetConnectedSinks().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingLastSinkTaskIsReturnedAndCollectedSinksArePruned(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        var pending = new PendingSink();
        MessageFlowTestContracts.ConnectCollectableWeakSink(helper.source);
        helper.source.ConnectTo(pending);
        MessageFlowTestContracts.FullGC();

        var task = helper.forwardAsync(3);

        Assert.False(task.IsCompleted);
        Assert.Single(helper.source.GetConnectedSinks());
        pending.Release();
        await task;
        Assert.Equal(new object[] { 3 }, pending.received);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectingAfterAllSinksWereCollectedStartsFresh(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        MessageFlowTestContracts.ConnectCollectableWeakSink(helper.source);
        MessageFlowTestContracts.FullGC();

        var sink = new QueueReceiver<int>();
        helper.source.ConnectTo(sink);

        Assert.Equal(1, helper.source.CountConnectedSinks);
        helper.forward(4);
        Assert.Equal(new[] { 4 }, MessageFlowTestContracts.Drain(sink));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisconnectFromHandlesUnknownAndCollectedSinks(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        var unknown = new QueueReceiver<int>();
        helper.source.DisconnectFrom(unknown); // not connected at all: no-op
        helper.source.DisconnectAll();         // not connected at all: no-op

        // Single entry that was collected is removed by any DisconnectFrom call.
        MessageFlowTestContracts.ConnectCollectableWeakSink(helper.source);
        MessageFlowTestContracts.FullGC();
        helper.source.DisconnectFrom(unknown);
        Assert.True(helper.source.NoConnectedSinks);

        // Single entry that is alive and different is kept.
        var a = new QueueReceiver<int>();
        helper.source.ConnectTo(a);
        helper.source.DisconnectFrom(unknown);
        Assert.True(helper.source.IsConnected(a));

        // Multiple entries: unknown sink leaves all connected, known sinks are removed at any position.
        var b = new QueueReceiver<int>();
        var c = new QueueReceiver<int>();
        helper.source.ConnectTo(b);
        helper.source.ConnectTo(c);
        helper.source.DisconnectFrom(unknown);
        Assert.Equal(3, helper.source.CountConnectedSinks);
        helper.source.DisconnectFrom(b);
        Assert.Equal(new IMessageSink[] { a, c }, helper.source.GetConnectedSinks());
        helper.source.DisconnectFrom(c);
        Assert.Equal(new IMessageSink[] { a }, helper.source.GetConnectedSinks());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SinkCanBeDisconnectedConcurrently(bool typed)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = CreateHelper(typed);
        var sink = new Forwarder();
        using var barrier = new Barrier(3);
        var disconnecting = new Task[2];
        for (int t = 0; t < disconnecting.Length; t++)
        {
            disconnecting[t] = Task.Factory.StartNew(() =>
            {
                Exception exception = null;
                for (int i = 0; i < 20_000; i++)
                {
                    barrier.SignalAndWait();
                    try
                    {
                        helper.source.DisconnectFrom(sink);
                    }
                    catch (Exception e)
                    {
                        exception = e;
                    }
                    barrier.SignalAndWait();
                }
                if (exception != null) throw exception;
            }, TaskCreationOptions.LongRunning);
        }

        for (int i = 0; i < 20_000; i++)
        {
            helper.source.ConnectTo(sink);
            barrier.SignalAndWait();
            barrier.SignalAndWait();
        }
        Task.WaitAll(disconnecting);
        Assert.Equal(0, helper.source.CountConnectedSinks);
    }

    [Fact]
    public void TypedHelperRejectsIncompatibleTypedSink()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var helper = new TypedSourceHelper<int>();
        Assert.ThrowsAny<Exception>(() => helper.ConnectTo(new Forwarder<string>()));
        helper.ConnectTo(new Forwarder<object>());
        Assert.Equal(1, helper.CountConnectedSinks);
    }
}

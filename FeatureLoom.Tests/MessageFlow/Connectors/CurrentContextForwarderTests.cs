using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

public class CurrentContextForwarderTests
{
    [Fact]
    public async Task Executes_in_construction_context()
    {
        string message = "TestMessage";
        Sender sender = new Sender();
        AsyncManualResetEvent connected = new AsyncManualResetEvent(false);
        AsyncManualResetEvent processed = new AsyncManualResetEvent(false);
        SingleThreadSynchronizationContext testCtx = new SingleThreadSynchronizationContext();
        testCtx.Post(_ =>
        {
            var forwarder = new CurrentContextForwarder<string>();
            sender.ConnectTo(forwarder).ProcessMessage<string>(msg =>
            {
                Assert.Equal(Thread.CurrentThread, testCtx.Thread);
                Assert.Equal(message, msg);
                processed.Set();
            });
            connected.Set();
        }, null);

        await connected.WaitAsync(100.Milliseconds());
        Assert.Equal(1, sender.CountConnectedSinks);

        sender.Send(message);
        bool success = await processed.WaitAsync(100.Milliseconds());
        Assert.True(success);
    }

    [Fact]
    public async Task Cancel_completes_loop_gracefully_and_Restart_resumes_forwarding()
    {
        var forwarder = new CurrentContextForwarder<int>();
        var receiver = new QueueReceiver<int>();
        forwarder.ConnectTo(receiver);

        forwarder.Post(1);
        Assert.True(await receiver.WaitAsync(1.Seconds()));
        Assert.True(receiver.TryReceive(out int first));
        Assert.Equal(1, first);

        Task loop = forwarder.Cancel();
        Assert.True(forwarder.IsCancelled);
        await Task.WhenAny(loop, Task.Delay(1.Seconds()));
        Assert.Equal(TaskStatus.RanToCompletion, loop.Status);

        await forwarder.Restart();
        Assert.False(forwarder.IsCancelled);
        forwarder.Post(2);
        Assert.True(await receiver.WaitAsync(1.Seconds()));
        Assert.True(receiver.TryReceive(out int second));
        Assert.Equal(2, second);

        forwarder.Dispose();
    }

    [Fact]
    public void ConnectionManagementAndTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var forwarder = new CurrentContextForwarder<int>();
        Assert.Equal(typeof(int), forwarder.SentMessageType);
        Assert.Equal(typeof(int), forwarder.ConsumedMessageType);
        MessageFlowTestContracts.AssertConnectionManagement(forwarder);
    }

    [Fact]
    public async Task AllPostVariantsForwardTypedMessagesInOrderAndIgnoreOthers()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var forwarder = new CurrentContextForwarder<int>();
        var receiver = new QueueReceiver<object>();
        forwarder.ConnectTo(receiver);

        // While cancelled, messages are only queued, so the ordering of the queue can be checked deterministically.
        await forwarder.Cancel();
        for (int postVariant = 0; postVariant < 3; postVariant++)
        {
            await MessageFlowTestContracts.PostVariant(forwarder, postVariant, postVariant);
            await MessageFlowTestContracts.PostVariant(forwarder, "ignored", postVariant);
        }
        Assert.Equal(3, forwarder.Count);

        await forwarder.Restart();
        var received = new List<object>();
        while (received.Count < 3 && await receiver.WaitAsync(5.Seconds()))
        {
            received.AddRange(MessageFlowTestContracts.Drain(receiver));
        }
        Assert.Equal(new object[] { 0, 1, 2 }, received);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MessagesAreDroppedWhenNotConnected(int postVariant)
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var forwarder = new CurrentContextForwarder<int>();
        await MessageFlowTestContracts.PostVariant(forwarder, 1, postVariant);

        Assert.Equal(0, forwarder.Count);
    }

    [Fact]
    public async Task QueuedMessagesAreClearedWhenSinksWereDisconnectedBeforeForwarding()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var forwarder = new CurrentContextForwarder<int>();
        var receiver = new QueueReceiver<int>();
        forwarder.ConnectTo(receiver);
        await forwarder.Cancel();
        forwarder.Post(1);
        Assert.Equal(1, forwarder.Count);
        forwarder.DisconnectAll();

        await forwarder.Restart();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (forwarder.Count > 0 && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert.Equal(0, forwarder.Count);
        Assert.True(receiver.IsEmpty);
    }

    [Fact]
    public async Task RestartWithoutCancelIsNoOp()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var forwarder = new CurrentContextForwarder();
        await forwarder.Restart();
        Assert.False(forwarder.IsCancelled);

        var receiver = new QueueReceiver<string>();
        forwarder.ConnectTo(receiver);
        forwarder.Post("still running");
        Assert.True(await receiver.WaitAsync(5.Seconds()));
        Assert.Equal(new[] { "still running" }, MessageFlowTestContracts.Drain(receiver));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SinkExceptionsAreLoggedAndForwardingContinues(int postVariant)
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var forwarder = new CurrentContextForwarder<int>();
        var receiver = new QueueReceiver<int>();
        forwarder.ProcessMessage<int>(i => { if (i == 1) throw new InvalidOperationException("sink failed"); });
        forwarder.ConnectTo(receiver);

        await MessageFlowTestContracts.PostVariant(forwarder, 1, postVariant);
        await MessageFlowTestContracts.PostVariant(forwarder, 2, postVariant);

        Assert.True(MessageFlowTestContracts.WaitForLoggedErrors(testContext));
        Assert.True(await receiver.WaitAsync(5.Seconds()));
        Assert.Contains(2, MessageFlowTestContracts.Drain(receiver));
    }

}
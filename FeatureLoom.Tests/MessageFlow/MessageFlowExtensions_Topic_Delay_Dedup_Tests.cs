using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

public class MessageFlowExtensions_Topic_Delay_Dedup_Tests
{
    [Fact]
    public async Task ProcessMessage_with_async_action_processes_typed_messages()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var processed = new List<int>();
        source.ProcessMessage<int>(async i =>
        {
            await Task.Yield();
            lock (processed) processed.Add(i);
        });

        await source.SendAsync(1);
        await source.SendAsync("ignored");
        source.Send(2);

        Assert.Equal(new[] { 1, 2 }, processed);
    }

    [Fact]
    public async Task ProcessMessage_with_async_bool_action_routes_declined_to_else()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var accepted = new List<int>();
        source.ProcessMessage<int>(async i =>
        {
            await Task.Yield();
            if (i < 0) return false;
            lock (accepted) accepted.Add(i);
            return true;
        }, out var elseSource);
        var elseSink = new QueueReceiver<object>();
        elseSource.ConnectTo(elseSink);

        await source.SendAsync(1);
        await source.SendAsync(-1);
        await source.SendAsync("other");

        Assert.Equal(new[] { 1 }, accepted);
        Assert.Equal(new object[] { -1, "other" }, MessageFlowTestContracts.Drain(elseSink));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FilterMessage_with_else_routes_declined_and_handles_other_types(bool forwardOtherMessages)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var accepted = new QueueReceiver<object>();
        var declined = new QueueReceiver<object>();
        source.FilterMessage<int>(i => i > 0, out var elseSource, forwardOtherMessages).ConnectTo(accepted);
        elseSource.ConnectTo(declined);

        source.Send(1);
        source.Send(-1);
        source.Send("other");

        if (forwardOtherMessages)
        {
            Assert.Equal(new object[] { 1, "other" }, MessageFlowTestContracts.Drain(accepted));
            Assert.Equal(new object[] { -1 }, MessageFlowTestContracts.Drain(declined));
        }
        else
        {
            Assert.Equal(new object[] { 1 }, MessageFlowTestContracts.Drain(accepted));
            Assert.Equal(new object[] { -1, "other" }, MessageFlowTestContracts.Drain(declined));
        }
    }

    [Fact]
    public void DelayMessage_connects_a_delaying_forwarder()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var delayed = source.DelayMessage(1.Milliseconds(), blocking: true);
        Assert.IsType<DelayingForwarder>(delayed);
        var sink = new QueueReceiver<int>();
        delayed.ConnectTo(sink);

        source.Send(1);

        Assert.Equal(new[] { 1 }, MessageFlowTestContracts.Drain(sink));
    }

    [Fact]
    public void SuppressDuplicateMessages_connects_a_suppressor()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var sink = new QueueReceiver<int>();
        source.SuppressDuplicateMessages<int>(1.Minutes(), (a, b) => a % 10 == b % 10).ConnectTo(sink);

        source.Send(1);
        source.Send(11);
        source.Send(2);

        Assert.Equal(new[] { 1, 2 }, MessageFlowTestContracts.Drain(sink));
    }

    [Fact]
    public async Task TopicMessageWrapper_exposes_and_unwraps_message()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var wrapper = new TopicMessageWrapper<int>(5, "numbers");
        Assert.Equal(5, wrapper.TypedMessage);
        Assert.Equal(5, wrapper.Message);
        Assert.Equal("numbers", wrapper.Topic);

        var received = new List<int>();
        var aggregator = new Aggregator<IMessageWrapper>((msg, sender) =>
        {
            msg.UnwrapAndSend(sender);
            msg.UnwrapAndSendByRef(sender);
            msg.UnwrapAndSendAsync(sender).Wait();
        }, autoLock: false);
        aggregator.ProcessMessage<int>(i => received.Add(i));

        await aggregator.PostAsync<IMessageWrapper>(wrapper);
        aggregator.Post<IMessageWrapper>(wrapper);

        Assert.Equal(new[] { 5, 5, 5, 5, 5, 5 }, received);
    }

    [Fact]
    public void FilterByTopic_matches_exact_topic()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var sink = new QueueReceiver<object>();
        source.FilterByTopic("a.b").ConnectTo(sink);

        var match = new TopicMessageWrapper<int>(1, "a.b");
        source.Send(match);
        source.Send(new TopicMessageWrapper<int>(2, "a.c"));
        source.Send("not a topic message");

        Assert.Equal(new object[] { match }, MessageFlowTestContracts.Drain(sink));
    }

    [Fact]
    public void FilterByTopic_supports_wildcards_and_forwarding_other_messages()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var sink = new QueueReceiver<object>();
        source.FilterByTopic("sensor.*", forwardOtherMessages: true).ConnectTo(sink);

        var m1 = new TopicMessageWrapper<int>(1, "sensor.temp");
        var m2 = new TopicMessageWrapper<int>(2, "actor.motor");
        source.Send(m1);
        source.Send(m2);
        source.Send("plain");

        Assert.Equal(new object[] { m1, "plain" }, MessageFlowTestContracts.Drain(sink));
    }

    [Fact]
    public void FilterByTopic_with_unwrap_forwards_payloads()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var sink = new QueueReceiver<object>();
        source.FilterByTopic("t?", unwrap: true, forwardOtherMessages: true).ConnectTo(sink);

        source.Send(new TopicMessageWrapper<string>("payload", "t1"));
        source.Send(new TopicMessageWrapper<string>("dropped", "x1"));
        source.Send(42); // not a wrapper: forwarded unchanged by the unwrap stage

        Assert.Equal(new object[] { "payload", 42 }, MessageFlowTestContracts.Drain(sink));
    }

    [Fact]
    public async Task UnwrapMessage_unwraps_wrappers_and_passes_other_messages()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender();
        var sink = new QueueReceiver<object>();
        source.UnwrapMessage().ConnectTo(sink);

        source.Send(new TopicMessageWrapper<int>(1, "any"));
        await source.SendAsync(new TopicMessageWrapper<int>(2, "any"));
        source.Send("plain");

        Assert.Equal(new object[] { 1, 2, "plain" }, MessageFlowTestContracts.Drain(sink));
    }
}

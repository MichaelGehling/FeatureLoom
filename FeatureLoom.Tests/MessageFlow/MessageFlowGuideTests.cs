using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Compiles and runs the snippets of FeatureLoom.Core/MessageFlow/README.md.
/// <c>Console.WriteLine</c> of the snippets is replaced by collecting the lines, which are compared to the documented expected output.
/// </summary>
public class MessageFlowGuideTests
{
    private static void WaitFor(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(1);
        Assert.True(condition(), "Condition not reached within 5 s");
    }

    [Fact]
    public void QuickStart()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var sender = new Sender<string>();

        sender.ProcessMessage<string>(msg => output.Add($"Audit: {msg}"));
        sender.ProcessMessage<string>(msg => output.Add($"UI: {msg}"));

        sender.Send("System started");

        Assert.Equal(new[] { "Audit: System started", "UI: System started" }, output);
    }

    [Fact]
    public void FilterWithElseBranch()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var source = new Sender<object>();

        var accepted = source.FilterMessage<int>(x => x >= 0, out var rejected, forwardOtherMessages: false);
        accepted.ProcessMessage<int>(x => output.Add($"Accepted: {x}"));
        rejected.ProcessMessage<object>(x => output.Add($"Rejected: {x}"));

        source.Send(42);
        source.Send(-2);
        source.Send("not an int");

        Assert.Equal(new[] { "Accepted: 42", "Rejected: -2", "Rejected: not an int" }, output);
    }

    [Fact]
    public void ConvertMessage()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var source = new Sender<string>();

        source
            .ConvertMessage<string, int>(text => int.Parse(text))
            .ProcessMessage<int>(number => output.Add((number * 2).ToString()));

        source.Send("21");

        Assert.Equal(new[] { "42" }, output);
    }

    [Fact]
    public void SplitMessage()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var source = new Sender<string>();

        source
            .SplitMessage<string, string>(line => line.Split(','))
            .ProcessMessage<string>(part => output.Add(part.Trim()));

        source.Send("alpha,beta,gamma");

        Assert.Equal(new[] { "alpha", "beta", "gamma" }, output);
    }

    [Fact]
    public async Task RequestResponse()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var requester = new RequestSender<string, int>(timeout: TimeSpan.FromSeconds(2));

        requester.Respond<string, int>(text => text.Length);

        int length = await requester.SendRequestAsync("FeatureLoom");

        Assert.Equal(11, length);
    }

    [Fact]
    public void QueueBackpressure()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var queue = new QueueReceiver<int>(
            maxQueueSize: 1000,
            maxWaitOnFullQueue: TimeSpan.FromMilliseconds(50));

        var producer = new Sender<int>();
        producer.ConnectTo(queue);

        producer.Send(1);
        producer.Send(2);

        while (queue.TryReceive(out var item))
        {
            output.Add($"Consumed {item}");
        }

        Assert.Equal(new[] { "Consumed 1", "Consumed 2" }, output);
    }

    [Fact]
    public void LatestValueSemantics()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var latest = new LatestMessageReceiver<double>();
        var telemetry = new Sender<double>();

        telemetry.ConnectTo(latest);

        telemetry.Send(10.1);
        telemetry.Send(10.2);
        telemetry.Send(10.3);

        Assert.True(latest.TryReceive(out var current));
        Assert.Equal(10.3, current);
    }

    [Fact]
    public void DedupPlusDelay()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();
        var outputLock = new object();

        var source = new Sender<string>();

        source
            .SuppressDuplicateMessages<string>(TimeSpan.FromMilliseconds(500))
            .DelayMessage(TimeSpan.FromMilliseconds(100))
            .ProcessMessage<string>(msg => { lock (outputLock) output.Add($"Forwarded: {msg}"); });

        source.Send("A");
        source.Send("A");
        source.Send("B");

        WaitFor(() => { lock (outputLock) return output.Count >= 2; });
        Thread.Sleep(150); // a suppressed duplicate would arrive within the delay
        // Each message is delayed independently, so the order of A and B is not guaranteed.
        lock (outputLock) Assert.Equal(new[] { "Forwarded: A", "Forwarded: B" }, output.OrderBy(s => s));
    }

    [Fact]
    public void MessageStatisticsProbe()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var probe = new StatisticsMessageProbe<string, string>(
            name: "orders",
            filter: msg => msg.StartsWith("order:"),
            converter: msg => msg,
            messageBufferSize: 200,
            timeSliceSize: TimeSpan.FromSeconds(1),
            maxTimeSlices: 60);

        var source = new Sender<string>();
        source.ConnectTo(probe);

        source.Send("order:created");
        source.Send("health:ok");

        Assert.Equal(1, probe.Counter);
    }

    [Fact]
    public void HubBroadcast()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var hub = new Hub();

        var socketA = hub.CreateSocket();
        var socketB = hub.CreateSocket();
        var socketC = hub.CreateSocket();

        socketB.ProcessMessage<string>(msg => output.Add($"B received: {msg}"));
        socketC.ProcessMessage<string>(msg => output.Add($"C received: {msg}"));

        socketA.Post("hello from A");

        Assert.Equal(new[] { "B received: hello from A", "C received: hello from A" }, output);
    }

    [Fact]
    public void JunctionRuleBasedRouting()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var junction = new Junction(multiOption: false);

        junction.ConnectOption<int>(
            sink: new ProcessingEndpoint<int>(x => output.Add($"High-priority int: {x}")),
            checkMessage: x => x > 100,
            priority: 10);

        junction.ConnectOption<int>(
            sink: new ProcessingEndpoint<int>(x => output.Add($"Normal int: {x}")),
            checkMessage: x => x >= 0,
            priority: 1);

        junction.Else.ProcessMessage<object>(x => output.Add($"Else route: {x}"));

        junction.Post(150);
        junction.Post(20);
        junction.Post(-5);
        junction.Post("text");

        Assert.Equal(new[] { "High-priority int: 150", "Normal int: 20", "Else route: -5", "Else route: text" }, output);
    }

    [Fact]
    public void JunctionWithMultiOption()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var junction = new Junction(multiOption: true);

        junction.ConnectOption<int>(
            sink: new ProcessingEndpoint<int>(x => output.Add($"All non-negative ints: {x}")),
            checkMessage: x => x >= 0,
            priority: 1);

        junction.ConnectOption<int>(
            sink: new ProcessingEndpoint<int>(x => output.Add($"Even ints: {x}")),
            checkMessage: x => x % 2 == 0,
            priority: 5);

        junction.ConnectOption<int>(
            sink: new ProcessingEndpoint<int>(x => output.Add($"Large ints: {x}")),
            checkMessage: x => x > 100,
            priority: 10);

        junction.Post(120);
        junction.Post(3);

        Assert.Equal(new[] { "Large ints: 120", "Even ints: 120", "All non-negative ints: 120", "All non-negative ints: 3" }, output);
    }

    [Fact]
    public void NToMConnectability()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var producerA = new Sender<string>();
        var producerB = new Sender<string>();

        var sharedQueue = new QueueReceiver<string>(maxQueueSize: 1000);
        var auditSink = new ProcessingEndpoint<string>(msg => output.Add($"Audit: {msg}"));

        producerA.ConnectTo(sharedQueue);
        producerB.ConnectTo(sharedQueue);
        producerA.ConnectTo(auditSink);
        producerB.ConnectTo(auditSink);

        producerA.Send("A-1");
        producerB.Send("B-1");
        producerA.Send("A-2");

        while (sharedQueue.TryReceive(out var item))
        {
            output.Add($"Worker consumed: {item}");
        }

        Assert.Equal(new[] { "Audit: A-1", "Audit: B-1", "Audit: A-2", "Worker consumed: A-1", "Worker consumed: B-1", "Worker consumed: A-2" }, output);
    }

    [Fact]
    public void DeactivatableForwarderWithManualControl()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var source = new Sender<string>();
        var gate = new DeactivatableForwarder();

        source.ConnectTo(gate);
        gate.ProcessMessage<string>(msg => output.Add($"Passed: {msg}"));

        gate.Active = true;
        source.Send("one");

        gate.Active = false;
        source.Send("two");

        gate.Active = true;
        source.Send("three");

        Assert.Equal(new[] { "Passed: one", "Passed: three" }, output);
    }

    [Fact]
    public void DeactivatableForwarderWithAutoActivation()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var autoSource = new Sender<string>();

        string control = "";
        var controlTap = new ProcessingEndpoint<string>(msg => control = msg);
        autoSource.ConnectTo(controlTap);

        var autoGate = new DeactivatableForwarder(
            autoActivationCondition: wasActive => control switch
            {
                "enable" => true,
                "disable" => false,
                _ => wasActive
            });

        autoGate.Active = false; // forwarders start active
        autoSource.ConnectTo(autoGate);
        autoGate.ProcessMessage<string>(msg => output.Add($"Auto-passed: {msg}"));

        autoSource.Send("hello");
        autoSource.Send("enable");
        autoSource.Send("work");
        autoSource.Send("disable");
        autoSource.Send("later");

        Assert.Equal(new[] { "Auto-passed: enable", "Auto-passed: work" }, output);
    }

    [Fact]
    public async Task ConditionalTriggerIsAwaitable()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var trigger = new ConditionalTrigger<string, string>(
            triggerCondition: msg => msg == "start",
            resetCondition: msg => msg == "stop");

        trigger.Post("noise");
        Assert.False(trigger.IsTriggered());

        var waitForStart = trigger.WaitAsync(TimeSpan.FromMilliseconds(200));
        trigger.Post("start");
        Assert.True(trigger.IsTriggered());
        Assert.True(await waitForStart);

        trigger.Post("stop");
        Assert.False(trigger.IsTriggered());
    }

    [Fact]
    public async Task MessageCounterThresholdWaiting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new Sender<int>();
        var counter = new MessageCounter();

        source.ConnectTo(counter);

        var waitTask = counter.WaitForCountAsync(3);

        source.Send(1);
        source.Send(2);
        source.Send(3);

        var reached = await waitTask;
        Assert.Equal(3, reached);
    }

    [Fact]
    public void MessageWrappersAndUnwrapping()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var sender = new Sender();
        sender.ProcessMessage<int>(x => output.Add($"Unwrapped payload: {x}"));

        IMessageWrapper wrapped = new TopicMessageWrapper<int>(42, "numbers.answer");
        wrapped.UnwrapAndSend(sender);

        Assert.Equal(new[] { "Unwrapped payload: 42" }, output);
    }

    [Fact]
    public void TopicFilteringAndUnwrapping()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var source = new Sender<object>();

        source
            .FilterByTopic("orders.*", unwrap: true)
            .ProcessMessage<string>(msg => output.Add($"Topic payload: {msg}"));

        source.Send(new TopicMessageWrapper<string>("created", "orders.new"));
        source.Send(new TopicMessageWrapper<string>("ignored", "health.ok"));

        Assert.Equal(new[] { "Topic payload: created" }, output);
    }

    [Fact]
    public void BatchMessages()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();
        var outputLock = new object();

        var source = new Sender<int>();

        source
            .BatchMessages<int>(maxBatchSize: 3, maxCollectionTime: TimeSpan.FromMilliseconds(200))
            .ProcessMessage<int[]>(arr => { lock (outputLock) output.Add($"Batch size: {arr.Length}"); });

        source.Send(1);
        source.Send(2);
        source.Send(3);

        WaitFor(() => { lock (outputLock) return output.Count >= 1; });
        lock (outputLock) Assert.Equal(new[] { "Batch size: 3" }, output);
    }

    sealed class IntTicker : IMessageSource<int>
    {
        private readonly TypedSourceHelper<int> source = new TypedSourceHelper<int>();

        public Type SentMessageType => source.SentMessageType;
        public int CountConnectedSinks => source.CountConnectedSinks;
        public bool NoConnectedSinks => source.NoConnectedSinks;

        public void Tick(int value) => source.Forward(value);

        public void ConnectTo(IMessageSink sink, bool weakReference = false) => source.ConnectTo(sink, weakReference);
        public IMessageSource ConnectTo(IMessageFlowConnection sink, bool weakReference = false) => source.ConnectTo(sink, weakReference);
        public void DisconnectFrom(IMessageSink sink) => source.DisconnectFrom(sink);
        public void DisconnectAll() => source.DisconnectAll();
        public IMessageSink[] GetConnectedSinks() => source.GetConnectedSinks();
        public bool IsConnected(IMessageSink sink) => source.IsConnected(sink);
    }

    [Fact]
    public void CustomSourceWithTypedSourceHelper()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var ticker = new IntTicker();
        ticker.ProcessMessage<int>(x => output.Add($"Tick: {x}"));

        ticker.Tick(1);
        ticker.Tick(2);

        Assert.Equal(new[] { "Tick: 1", "Tick: 2" }, output);
    }

    [Fact]
    public void SourceValueHelperGuidance()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var sender = new Sender<int>();
        sender.ProcessMessage<int>(x => output.Add($"Fast path payload: {x}"));
        sender.Send(7);

        Assert.Equal(new[] { "Fast path payload: 7" }, output);
    }

    [Fact]
    public void WeakReferenceConnection()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var source = new Sender<string>();
        var sink = new ProcessingEndpoint<string>(msg => output.Add($"Weak sink got: {msg}"));

        source.ConnectTo(sink, weakReference: true);
        source.Send("hello");

        Assert.Equal(new[] { "Weak sink got: hello" }, output);
        GC.KeepAlive(sink);
    }

    [Fact]
    public void SenderExtensionsSendResponse()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var sender = new Sender();
        sender.ProcessMessage<IResponseMessage<string>>(r =>
            output.Add($"Response {r.RequestId}: {r.Content}"));

        sender.SendResponse("ok", requestId: 123);

        Assert.Equal(new[] { "Response 123: ok" }, output);
    }

    [Fact]
    public async Task ReceiverExtensionsTryReceiveAsync()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var receiver = new QueueReceiver<int>();

        _ = Task.Run(async () =>
        {
            await Task.Delay(50);
            receiver.Post(99);
        });

        // The guide uses 200 ms; a longer timeout keeps the test stable on loaded machines.
        var (ok, value) = await receiver.TryReceiveAsync(TimeSpan.FromSeconds(5));

        Assert.True(ok);
        Assert.Equal(99, value);
    }
}

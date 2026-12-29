using FeatureLoom.Diagnostics;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class AggregatorTests
    {
        [Fact]
        public void CanSendAggregationMessageAfterTimeout_Inactivity()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // State kept by the aggregator
            string firstName = null;
            string lastName = null;

            var sender = new Sender();
            var sink = new LatestMessageReceiver<string>();

            // Inactivity-based timeout (resets on each message)
            var aggregator = new Aggregator<(string key, string val)>(
                onMessage: (msg, s) =>
                {
                    if (msg.key == "firstName") firstName = msg.val;
                    else if (msg.key == "lastName") lastName = msg.val;

                    if (firstName != null && lastName != null)
                    {
                        s.Send($"{firstName} {lastName}");
                        firstName = null;
                        lastName = null;
                    }
                },
                onTimeout: s =>
                {
                    if (lastName != null)
                    {
                        s.Send($"Mr. or Mrs. {lastName}");
                        firstName = null;
                        lastName = null;
                    }
                },
                timeout: 100.Milliseconds(), resetTimeoutOnMessage: true);

            sender.ConnectTo(aggregator).ConnectTo(sink);

            // Only lastName arrives; timeout should emit courtesy title
            sender.Send(("lastName", "Doe"));
            Assert.False(sink.HasMessage);
            Assert.True(sink.WaitHandle.Wait(1.Seconds()));
            Assert.Equal("Mr. or Mrs. Doe", sink.LatestMessageOrDefault);

            // Next, both arrive; should emit full name immediately
            sender.Send(("lastName", "Doe"));
            sender.Send(("firstName", "Jane"));
            Assert.True(sink.HasMessage);
            Assert.Equal("Jane Doe", sink.LatestMessageOrDefault);

            // After clearing, no additional messages should appear without new input
            sink.Clear();
            Assert.False(sink.WaitHandle.Wait(200.Milliseconds()));
            Assert.Null(sink.LatestMessageOrDefault);
        }

        [Fact]
        public void CanAggregateComplementMessagesToASingleMessage()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string firstName = null;
            string lastName = null;

            var sender = new Sender();
            var sink = new LatestMessageReceiver<string>();

            var aggregator = new Aggregator<(string key, string val)>(
                onMessage: (msg, s) =>
                {
                    if (msg.key == "firstName") firstName = msg.val;
                    else if (msg.key == "lastName") lastName = msg.val;

                    if (firstName != null && lastName != null)
                    {
                        s.Send($"{firstName} {lastName}");
                        firstName = null;
                        lastName = null;
                    }
                });

            sender.ConnectTo(aggregator).ConnectTo(sink);

            sender.Send(("bla", "bla"));
            Assert.False(sink.HasMessage);
            sender.Send(("firstName", "Jim"));
            Assert.False(sink.HasMessage);
            sender.Send(("firstName", "John"));
            Assert.False(sink.HasMessage);
            sender.Send(("lastName", "Doe"));
            Assert.True(sink.HasMessage);
            Assert.Equal("John Doe", sink.LatestMessageOrDefault);

            sink.Clear();

            sender.Send(("firstName", "Jane"));
            Assert.False(sink.HasMessage);
            sender.Send(("lastName", "Doe"));
            Assert.True(sink.HasMessage);
            Assert.Equal("Jane Doe", sink.LatestMessageOrDefault);
        }

        [Fact]
        public void CanAggregateComplementMessagesToMultipleMessages()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string firstName = null;
            string lastName = null;

            var sender = new Sender();
            var sink = new QueueReceiver<string>();

            var aggregator = new Aggregator<(string key, string val)>(
                onMessage: (msg, s) =>
                {
                    if (msg.key == "firstName") firstName = msg.val;
                    else if (msg.key == "lastName") lastName = msg.val;

                    if (firstName != null && lastName != null)
                    {
                        s.Send($"{firstName} {lastName}");
                        s.Send($"{lastName}, {firstName}");
                        firstName = null;
                        lastName = null;
                    }
                });

            sender.ConnectTo(aggregator).ConnectTo(sink);

            sender.Send(("bla", "bla"));
            Assert.Equal(0, sink.Count);
            sender.Send(("firstName", "Jim"));
            Assert.Equal(0, sink.Count);
            sender.Send(("firstName", "John"));
            Assert.Equal(0, sink.Count);
            sender.Send(("lastName", "Doe"));

            // Expect two variants
            Assert.Equal(2, sink.Count);
            var results = sink.ReceiveAll().ToArray();
            Assert.Equal("John Doe", results[0]);
            Assert.Equal("Doe, John", results[1]);
        }

        [Fact]
        public void TimeoutCanBeFixedPeriod_WhenNotResetOnMessages()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int ticks = 0;
            var sink = new QueueReceiver<string>();

            var aggregator = new Aggregator<string>(
                onMessage: (msg, s) =>
                {
                    // messages do not affect timer when resetTimeoutOnMessage == false
                    s.Send($"seen:{msg}");
                },
                onTimeout: s =>
                {
                    ticks++;
                    s.Send("tick");
                },
                timeout: 100.Milliseconds(),
                resetTimeoutOnMessage: false);

            aggregator.ConnectTo(sink);

            // Start timer with a message
            aggregator.Post("start");

            // Send more messages, but timer should NOT reset
            aggregator.Post("a");
            aggregator.Post("b");

            // Allow time for ~2 ticks; poll with a generous deadline to tolerate a loaded machine.
            var deadline = AppTime.Now + 5.Seconds();
            while (System.Threading.Volatile.Read(ref ticks) < 2 && AppTime.Now < deadline) AppTime.Wait(20.Milliseconds());
            // The timeout schedule is only weakly referenced; keep the aggregator alive until here.
            GC.KeepAlive(aggregator);

            // We should have at least 2 ticks; assert tick messages are present
            var all = sink.ReceiveAll().ToArray();
            Assert.True(ticks >= 2, $"Expected at least 2 ticks, got {ticks}");
            Assert.Contains("tick", all);
        }

        [Fact]
        public async Task AsyncConstructor_HandlerIsAwaitedByPostAsync()
        {
            using var testContext = TestHelper.PrepareTestContext();

            bool entered = false;
            bool completed = false;
            var sink = new LatestMessageReceiver<int>();

            var aggregator = new Aggregator<int>(
                onMessageAsync: async (msg, s) =>
                {
                    entered = true;
                    await Task.Delay(30);
                    s.Send(msg + 1);
                    completed = true;
                });

            aggregator.ConnectTo(sink);

            var task = aggregator.PostAsync(41);
            Assert.True(entered, "Handler should be entered immediately.");
            await task;
            Assert.True(completed, "Handler should be completed when PostAsync finishes.");
            Assert.True(sink.HasMessage);
            Assert.Equal(42, sink.LatestMessageOrDefault);
        }

        [Fact]
        public void ConstructorsRejectNullHandlers()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentNullException>(() => new Aggregator<int>((Action<int, ISender>)null));
            Assert.Throws<ArgumentNullException>(() => new Aggregator<int>((Func<int, ISender, Task>)null));
        }

        [Fact]
        public void ConnectionManagementAndDispose()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>((msg, s) => s.Send(msg));
            Assert.Equal(typeof(int), aggregator.ConsumedMessageType);
            MessageFlowTestContracts.AssertConnectionManagement(aggregator);

            var sink = new QueueReceiver<int>();
            aggregator.ConnectTo(sink);
            aggregator.Dispose();
            Assert.True(aggregator.NoConnectedSinks);
            aggregator.Post(1);
            Assert.True(sink.IsEmpty);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ForwardsViaAllSendVariantsAndIgnoresOtherTypes(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>((msg, s) =>
            {
                if (msg == 1) s.Send(in msg);
                else if (msg == 2) s.Send(msg);
                else s.SendAsync(msg).Wait();
            });
            var sink = new QueueReceiver<object>();
            aggregator.ConnectTo(sink);

            await MessageFlowTestContracts.PostVariant(aggregator, 1, postVariant);
            await MessageFlowTestContracts.PostVariant(aggregator, "ignored", postVariant);
            await MessageFlowTestContracts.PostVariant(aggregator, 2, postVariant);
            await MessageFlowTestContracts.PostVariant(aggregator, 3, postVariant);

            Assert.Equal(new object[] { 1, 2, 3 }, MessageFlowTestContracts.Drain(sink));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void SynchronousReentrantPostIsRejectedWhenAutoLocked(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>((msg, s) => s.Send(msg + 1));
            aggregator.ProcessMessage<int>(msg =>
            {
                if (postVariant == 0) aggregator.Post(msg);
                else aggregator.Post(in msg);
            });

            Assert.Throws<InvalidOperationException>(() => aggregator.Post(1));
        }

        [Fact]
        public async Task AsyncReentrantPostIsRejectedWhenAutoLocked()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>((msg, s) => s.Send(msg + 1));
            Task reentrantTask = null;
            aggregator.ProcessMessage<int>(msg => { reentrantTask = aggregator.PostAsync(msg); });

            aggregator.Post(1);

            Assert.NotNull(reentrantTask);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reentrantTask);
        }

        [Fact]
        public void ReentrantPostIsAllowedWithoutAutoLock()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>((msg, s) => s.Send(msg + 1), autoLock: false);
            var received = new System.Collections.Generic.List<int>();
            aggregator.ProcessMessage<int>(msg =>
            {
                received.Add(msg);
                if (msg < 3) aggregator.Post(msg);
            });

            aggregator.Post(0);

            Assert.Equal(new[] { 1, 2, 3 }, received);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AsyncHandlerIsUsedForSyncAndAsyncPosts(bool autoLock)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>(async (msg, s) =>
            {
                await Task.Yield();
                await s.SendAsync(msg * 10);
            }, autoLock: autoLock);
            var sink = new QueueReceiver<int>();
            aggregator.ConnectTo(sink);

            aggregator.Post(1);
            int two = 2;
            aggregator.Post(in two);
            await aggregator.PostAsync(3);
            await aggregator.PostAsync("ignored");

            Assert.Equal(new[] { 10, 20, 30 }, MessageFlowTestContracts.Drain(sink));
        }

        [Fact]
        public async Task AsyncTimeoutHandlerIsInvoked()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var aggregator = new Aggregator<int>(
                onMessageAsync: (msg, s) => Task.CompletedTask,
                onTimeoutAsync: s => s.SendAsync("timeout"),
                timeout: 50.Milliseconds());
            var sink = new QueueReceiver<string>();
            aggregator.ConnectTo(sink);

            Assert.True(await sink.WaitAsync(5.Seconds()));
            Assert.True(sink.TryReceive(out string message));
            Assert.Equal("timeout", message);
            GC.KeepAlive(aggregator);
        }

    }
}
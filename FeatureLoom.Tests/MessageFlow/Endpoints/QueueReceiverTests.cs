using FeatureLoom.Diagnostics;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class QueueReceiverTests
    {
        [Theory]
        [InlineData(42)]
        [InlineData("test string")]
        public void CanReceiveObjectsAndValues<T>(T message)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender<T>();
            var receiver = new QueueReceiver<T>();
            sender.ConnectTo(receiver);
            sender.Send(message);
            Assert.True(receiver.TryReceive(out T receivedMessage));
            Assert.Equal(message, receivedMessage);
        }

        [Theory]
        [InlineData(0, 10, true)]
        [InlineData(5, 10, true)]
        [InlineData(10, 10, true)]
        [InlineData(20, 10, true)]
        [InlineData(0, 10, false)]
        [InlineData(5, 10, false)]
        [InlineData(10, 10, false)]
        [InlineData(20, 10, false)]
        public void CanLimitQueueSize(int numMessages, int limit, bool dropLatestMessageOnFullQueue)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var receiver = new QueueReceiver<int>(limit, default, dropLatestMessageOnFullQueue);
            sender.ConnectTo(receiver);
            var sendMessages = new List<int>();
            for (int i = 1; i <= numMessages; i++)
            {
                sender.Send(i);
                sendMessages.Add(i);
            }
            Assert.Equal(limit.ClampHigh(numMessages), receiver.Count);
            var receivedMessages = receiver.ReceiveAll();
            Assert.Equal(limit.ClampHigh(numMessages), receivedMessages.Count);

            int offset = dropLatestMessageOnFullQueue ? 0 : (numMessages - limit).ClampLow(0);

            for (int i = 0; i < limit.ClampHigh(numMessages); i++)
            {
                Assert.Equal(sendMessages[i + offset], receivedMessages.AsSpan()[i]);
            }
        }

        [Theory(Skip = "Timing-sensitive: asserts the full-queue block time within +-10 ms (sync) / +-30 ms (async); timer/scheduling overshoot of 13-15 ms was observed locally (failed 3 of 10 local runs). Deterministic coverage: FullQueueWaiting* tests.")]
        [InlineData(true)]
        [InlineData(false)]
        public void CanBlockOnFullQueue(bool sendAsync)
        {
            using var testContext = TestHelper.PrepareTestContext();

            TimeSpan blockTime = 100.Milliseconds();
            int limit = 5;
            var sender = new Sender();
            var receiver = new QueueReceiver<int>(limit, blockTime);
            sender.ConnectTo(receiver);
            Assert.True(receiver.IsEmpty);
            for (int i = 1; i <= limit; i++)
            {
                sender.Send(i);
            }
            Assert.True(receiver.IsFull);
            if (sendAsync)
            {
                TimeSpan tolerance = 30.Milliseconds();

                var timeKeeper = AppTime.TimeKeeper;
                var task = sender.SendAsync(42);
                Assert.False(task.IsCompleted);
                task.WaitFor();
                Assert.InRange(timeKeeper.Elapsed, blockTime - tolerance, blockTime + tolerance);
            }
            else
            {
                TimeSpan tolerance = 10.Milliseconds();

                var timeKeeper = AppTime.TimeKeeper;
                sender.Send(42);
                Assert.InRange(timeKeeper.Elapsed, blockTime - tolerance, blockTime + tolerance);
            }
        }

        [Fact]
        public void SignalsFilledQueue()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var receiver = new QueueReceiver<int>();
            sender.ConnectTo(receiver);
            Assert.True(receiver.IsEmpty);
            var waitHandle = receiver.WaitHandle;
            Assert.False(waitHandle.WaitingTask.IsCompleted);
            sender.Send(42);
            Assert.True(waitHandle.WaitingTask.IsCompleted);
        }

        [Fact]
        public void WaitHandleTracksRepeatedAvailabilityChanges()
        {
            var receiver = new QueueReceiver<int>();

            receiver.Post(1);
            Assert.True(receiver.WaitingTask.IsCompleted);

            Assert.True(receiver.TryReceive(out _));
            Assert.False(receiver.WaitingTask.IsCompleted);

            receiver.Post(2);
            Assert.True(receiver.WaitingTask.IsCompleted);
        }

        [Fact]
        public void DropLatestForwardsNewestMessageToAlternativeSource()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, TimeSpan.Zero, dropLatestMessageOnFullQueue: true);
            var altSink = new RecordingSink<int>();
            receiver.Else.ConnectTo(altSink);

            receiver.Post(1); // fills queue
            receiver.Post(2); // forwarded instead of enqueued

            Assert.True(receiver.TryPeek(out var queued));
            Assert.Equal(1, queued);

            var forwarded = altSink.Received.ToArray();
            Assert.Single(forwarded);
            Assert.Equal(2, forwarded[0]);
        }

        [Fact]
        public void DropOldestForwardsRemovedMessageToAlternativeSource()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(2, TimeSpan.Zero, dropLatestMessageOnFullQueue: false);
            var altSink = new RecordingSink<int>();
            receiver.Else.ConnectTo(altSink);

            receiver.Post(1);
            receiver.Post(2);
            receiver.Post(3); // drops 1

            Assert.Equal(2, receiver.Count);

            var forwarded = altSink.Received.ToArray();
            Assert.Single(forwarded);
            Assert.Equal(1, forwarded[0]);

            Assert.True(receiver.TryReceive(out var first));
            Assert.Equal(2, first);
            Assert.True(receiver.TryReceive(out var second));
            Assert.Equal(3, second);
        }

        [Fact]
        public async Task PostAsyncWaitsUntilSpaceIsAvailableWhenBlockingIsEnabled()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, 2.Seconds());
            receiver.Post(1);

            var postTask = receiver.PostAsync(2);
            Assert.False(postTask.IsCompleted);

            Assert.True(receiver.TryReceive(out var first));
            Assert.Equal(1, first);

            var completed = await Task.WhenAny(postTask, Task.Delay(1.Seconds()));
            Assert.Same(postTask, completed);
            await postTask;

            Assert.True(receiver.TryPeek(out var queued));
            Assert.Equal(2, queued);
        }

        [Fact]
        public async Task PostAsyncWaitsAgainAfterQueueRefills()
        {
            var receiver = new QueueReceiver<int>(1, 2.Seconds());
            receiver.Post(1);

            var secondPost = receiver.PostAsync(2);
            Assert.True(receiver.TryReceive(out var first));
            Assert.Equal(1, first);
            await secondPost;

            var thirdPost = receiver.PostAsync(3);
            Assert.False(thirdPost.IsCompleted);

            Assert.True(receiver.TryReceive(out var second));
            Assert.Equal(2, second);
            await thirdPost;
        }

        [Fact(Skip = "Non-deterministic: asserts an even (+-10 %) split of 1000 messages between two competing consumers, which thread start-up and scheduling do not guarantee (failed 6 of 10 local runs, also in isolation).")]
        public void MultipleThreadsCanReceiveConcurrently()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int numMessages = 1000;
            int numThreads = 2;
            int minReceived = numMessages / numThreads - numMessages / numThreads / 10;
            int maxReceived = numMessages / numThreads + numMessages / numThreads / 10;
            int[] threadCounters = new int[numThreads];
            Task[] tasks = new Task[numThreads];
            var sender = new Sender();
            var receiver = new QueueReceiver<int>();
            sender.ConnectTo(receiver);
            for (int i = 0; i < numMessages; i++)
            {
                sender.Send(i);
            }
            Assert.Equal(numMessages, receiver.Count);
            for (int i = 0; i < numThreads; i++)
            {
                int threadIndex = i;
                tasks[threadIndex] = Task.Run((Action)(() =>
                {
                    while (receiver.TryReceive(out int msg))
                    {
                        threadCounters[threadIndex] = threadCounters[threadIndex] + 1;
                        //Thread.Sleep(20);
                    }
                    Assert.Equal(0, (int)receiver.Count);
                }));
            }

            Task.WhenAll(tasks).WaitFor(false);

            for (int i = 0; i < numThreads; i++)
            {
                Assert.InRange(threadCounters[i], minReceived, maxReceived);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void DropLatest_AlternativeSinkCanAccessReceiverWithoutDeadlock(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, TimeSpan.Zero, dropLatestMessageOnFullQueue: true);
            var received = new List<int>();
            // The alternative sink re-enters the receiver, which deadlocked while the queue lock was held during forwarding.
            receiver.Else.ConnectTo(new CallbackSink<int>(_ =>
            {
                if (receiver.TryReceive(out int item)) received.Add(item);
            }));
            receiver.Post(1);

            var postTask = Task.Run(() =>
            {
                int message = 2;
                if (postVariant == 0) receiver.Post(message);
                else if (postVariant == 1) receiver.Post(in message);
                else receiver.PostAsync(message).Wait();
            });

            Assert.True(postTask.Wait(5.Seconds()), "Posting to the full queue deadlocked.");
            Assert.Equal(new[] { 1 }, received);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWithoutWaiting_DropLatest_ForwardsNewMessageToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, default, dropLatestMessageOnFullQueue: true);
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);

            await MessageFlowTestContracts.PostVariant(receiver, 1, postVariant);
            await MessageFlowTestContracts.PostVariant(receiver, 2, postVariant);

            Assert.Equal(new[] { 1 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Equal(new object[] { 2 }, MessageFlowTestContracts.Drain(alt));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWithoutWaiting_DropOldest_ForwardsEvictedMessageToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(2, default, dropLatestMessageOnFullQueue: false);
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);

            for (int i = 1; i <= 4; i++) await MessageFlowTestContracts.PostVariant(receiver, i, postVariant);

            Assert.Equal(new[] { 3, 4 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Equal(new object[] { 1, 2 }, MessageFlowTestContracts.Drain(alt));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWithoutElse_DropsMessagesSilently(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var dropLatest = new QueueReceiver<int>(1, default, dropLatestMessageOnFullQueue: true);
            var dropOldest = new QueueReceiver<int>(1, default, dropLatestMessageOnFullQueue: false);

            for (int i = 1; i <= 3; i++)
            {
                await MessageFlowTestContracts.PostVariant(dropLatest, i, postVariant);
                await MessageFlowTestContracts.PostVariant(dropOldest, i, postVariant);
            }

            Assert.Equal(new[] { 1 }, MessageFlowTestContracts.Drain(dropLatest));
            Assert.Equal(new[] { 3 }, MessageFlowTestContracts.Drain(dropOldest));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWaitingTimesOut_DropLatest_ForwardsNewMessageToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, 20.Milliseconds(), dropLatestMessageOnFullQueue: true);
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);
            receiver.Post(1);

            var postTask = Task.Run(() => MessageFlowTestContracts.PostVariant(receiver, 2, postVariant));
            Assert.Same(postTask, await Task.WhenAny(postTask, Task.Delay(5.Seconds())));
            await postTask;

            Assert.Equal(new[] { 1 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Equal(new object[] { 2 }, MessageFlowTestContracts.Drain(alt));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWaitingTimesOut_DropOldest_EnqueuesAndForwardsOldestToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, 20.Milliseconds(), dropLatestMessageOnFullQueue: false);
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);
            receiver.Post(1);

            var postTask = Task.Run(() => MessageFlowTestContracts.PostVariant(receiver, 2, postVariant));
            Assert.Same(postTask, await Task.WhenAny(postTask, Task.Delay(5.Seconds())));
            await postTask;

            Assert.Equal(new[] { 2 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Equal(new object[] { 1 }, MessageFlowTestContracts.Drain(alt));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWaiting_EnqueuesWhenSpaceBecomesAvailable(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, 10.Seconds());
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);
            receiver.Post(1);

            var postTask = Task.Run(() => MessageFlowTestContracts.PostVariant(receiver, 2, postVariant));
            await Task.Delay(50);
            Assert.False(postTask.IsCompleted);

            Assert.True(receiver.TryReceive(out int first));
            Assert.Equal(1, first);
            Assert.Same(postTask, await Task.WhenAny(postTask, Task.Delay(5.Seconds())));
            await postTask;

            Assert.Equal(new[] { 2 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Empty(MessageFlowTestContracts.Drain(alt));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task WrongTypedMessagesAreForwardedToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>();
            await MessageFlowTestContracts.PostVariant(receiver, "dropped", postVariant);

            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);
            await MessageFlowTestContracts.PostVariant(receiver, "forwarded", postVariant);

            Assert.True(receiver.IsEmpty);
            Assert.Equal(new object[] { "forwarded" }, MessageFlowTestContracts.Drain(alt));
        }

        [Fact]
        public void ReceiveManyAndPeekManyRespectMaxItemsAndBuffer()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>();
            Assert.Equal(typeof(int), receiver.ConsumedMessageType);
            Assert.Empty(receiver.ReceiveMany(10));
            Assert.Empty(receiver.PeekMany(10));
            Assert.False(receiver.TryPeek(out _));
            Assert.False(receiver.TryReceive(out _));

            for (int i = 1; i <= 5; i++) receiver.Post(i);
            var buffer = new SlicedBuffer<int>(4);

            Assert.Empty(receiver.PeekMany(0, buffer));
            Assert.Empty(receiver.ReceiveMany(-1, buffer));
            Assert.Equal(new[] { 1, 2 }, receiver.PeekMany(2, buffer).ToArray());
            Assert.Equal(5, receiver.Count);
            Assert.Equal(new[] { 1, 2, 3 }, receiver.ReceiveMany(3, buffer).ToArray());
            Assert.Equal(new[] { 4, 5 }, receiver.PeekMany(10).ToArray());
            Assert.Equal(new[] { 4, 5 }, receiver.ReceiveMany(10).ToArray());
            Assert.True(receiver.IsEmpty);
        }

        [Fact]
        public async Task WaitOverloadsReflectQueueState()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>();
            await MessageFlowTestContracts.AssertNotSignaledAsync(receiver);

            Assert.True(receiver.TryConvertToWaitHandle(out var nativeHandle));
            Assert.False(nativeHandle.WaitOne(0));

            receiver.Post(1);
            await MessageFlowTestContracts.AssertSignaledAsync(receiver);
            Assert.True(nativeHandle.WaitOne(1000));

            Assert.True(receiver.TryReceive(out _));
            Assert.True(receiver.WouldWait());
        }

        [Fact]
        public async Task WaitReturnsTrueWhenMessageArrivesDuringWait()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>();
            var waitTask = receiver.WaitAsync(5.Seconds());
            var blockingWait = Task.Run(() => receiver.Wait(5.Seconds()));
            await Task.Delay(20);
            receiver.Post(1);

            Assert.True(await waitTask);
            Assert.True(await blockingWait);
        }

        [Fact]
        public void NotifierPublishesAvailabilityChanges()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>();
            var notifications = new QueueReceiver<bool>();
            receiver.Notifier.ConnectTo(notifications);

            receiver.Post(1);
            Assert.True(receiver.TryReceive(out _));

            Assert.Equal(new[] { true, false }, MessageFlowTestContracts.Drain(notifications));
        }

        [Fact]
        public void GetQueuedMessagesAndClear()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(2);
            receiver.Post(1);
            receiver.Post(2);
            Assert.True(receiver.IsFull);

            Assert.Equal(new object[] { 1, 2 }, receiver.GetQueuedMesssages());
            Assert.Equal(2, receiver.Count);

            receiver.Clear();
            Assert.True(receiver.IsEmpty);
            Assert.False(receiver.IsFull);
            Assert.Empty(receiver.GetQueuedMesssages());
            Assert.False(receiver.WaitingTask.IsCompleted);
        }

        [Fact]
        public async Task ClearUnblocksWaitingWriter()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new QueueReceiver<int>(1, 10.Seconds());
            receiver.Post(1);
            var postTask = receiver.PostAsync(2);
            Assert.False(postTask.IsCompleted);

            receiver.Clear();
            Assert.Same(postTask, await Task.WhenAny(postTask, Task.Delay(5.Seconds())));
            Assert.Equal(new[] { 2 }, MessageFlowTestContracts.Drain(receiver));
        }

        private sealed class CallbackSink<T> : IMessageSink
        {
            private readonly Action<T> callback;

            public CallbackSink(Action<T> callback) => this.callback = callback;

            public void Post<M>(in M message)
            {
                if (message is T typed) callback(typed);
            }

            public void Post<M>(M message)
            {
                if (message is T typed) callback(typed);
            }

            public Task PostAsync<M>(M message)
            {
                Post(message);
                return Task.CompletedTask;
            }
        }

        private sealed class RecordingSink<T> : IMessageSink
        {
            private readonly List<T> received = new List<T>();

            public IReadOnlyList<T> Received
            {
                get
                {
                    lock (received) return received.ToArray();
                }
            }

            public void Post<M>(in M message)
            {
                if (message is T typed) lock (received) received.Add(typed);
            }

            public void Post<M>(M message)
            {
                if (message is T typed) lock (received) received.Add(typed);
            }

            public Task PostAsync<M>(M message)
            {
                Post(message);
                return Task.CompletedTask;
            }
        }
    }
}
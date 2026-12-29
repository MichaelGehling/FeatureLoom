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
    public class PriorityQueueReceiverTests
    {
        [Theory]
        [InlineData(42)]
        [InlineData("test string")]
        public void CanReceiveObjectsAndValues<T>(T message)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender<T>();
            var receiver = new PriorityQueueReceiver<T>(Comparer<T>.Default);
            sender.ConnectTo(receiver);
            sender.Send(message);
            Assert.True(receiver.TryReceive(out T receivedMessage));
            Assert.Equal(message, receivedMessage);
        }

        [Theory]
        [InlineData(0, 10)]
        [InlineData(5, 10)]
        [InlineData(10, 10)]
        [InlineData(20, 10)]
        public void CanLimitQueueSize(int numMessages, int limit)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Create((a, b) => a == b ? 0 : a < b ? -1 : 1), limit, default);
            sender.ConnectTo(receiver);
            var sendMessages = new List<int>();
            for (int i = 1; i <= numMessages; i++)
            {
                int number = RandomGenerator.Int32();
                sender.Send(number);
                sendMessages.Add(number);
            }
            Assert.Equal(limit.ClampHigh(numMessages), receiver.Count);
            var receivedMessages = receiver.ReceiveAll();
            Assert.Equal(limit.ClampHigh(numMessages), receivedMessages.Count);

            int offset = (numMessages - limit).ClampLow(0);

            sendMessages.Sort();
            for (int i = 0; i < receivedMessages.Count; i++)
            {
                Assert.Equal(sendMessages[sendMessages.Count - 1 - i], receivedMessages.AsSpan()[i]);
            }
        }

        [Theory(Skip = "Timing-sensitive: asserts the full-queue block time within +-15 ms (sync) / +-100 ms (async). Passed 10/10 locally, but the identical QueueReceiver test shows 13-15 ms overshoot, so the margin is too thin for CI. Deterministic coverage: FullQueueWaiting* tests.")]
        [InlineData(true)]
        [InlineData(false)]
        public void CanBlockOnFullQueue(bool sendAsync)
        {
            using var testContext = TestHelper.PrepareTestContext();

            TimeSpan blockTime = 100.Milliseconds();
            int limit = 5;
            var sender = new Sender();
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, limit, blockTime);
            sender.ConnectTo(receiver);
            Assert.True(receiver.IsEmpty);
            for (int i = 1; i <= limit; i++)
            {
                sender.Send(i);
            }
            Assert.True(receiver.IsFull);
            if (sendAsync)
            {
                TimeSpan tolerance = 100.Milliseconds();

                var timeKeeper = AppTime.TimeKeeper;
                var task = sender.SendAsync(42);
                Assert.False(task.IsCompleted);
                task.WaitFor();
                Assert.InRange(timeKeeper.Elapsed, blockTime - tolerance, blockTime + tolerance);
            }
            else
            {
                TimeSpan tolerance = 15.Milliseconds();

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
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default);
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
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default);

            receiver.Post(1);
            Assert.True(receiver.WaitingTask.IsCompleted);

            Assert.True(receiver.TryReceive(out _));
            Assert.False(receiver.WaitingTask.IsCompleted);

            receiver.Post(2);
            Assert.True(receiver.WaitingTask.IsCompleted);
        }

        [Fact]
        public void PeekManyReturnsPriorityOrderWithoutDequeuing()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default);
            sender.ConnectTo(receiver);

            sender.Send(1);
            sender.Send(5);
            sender.Send(3);

            var peeked = receiver.PeekMany(2);
            Assert.Equal(3, receiver.Count);
            Assert.Equal(5, peeked.Array[peeked.Offset + 0]);
            Assert.Equal(3, peeked.Array[peeked.Offset + 1]);
        }

        [Fact]
        public void PostAsyncWaitsUntilSpaceIsAvailable()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int limit = 2;
            var sender = new Sender();
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, limit, 1.Seconds());
            sender.ConnectTo(receiver);

            sender.Send(1);
            sender.Send(2);
            Assert.True(receiver.IsFull);

            var sendTask = sender.SendAsync(99);
            Assert.False(sendTask.IsCompleted);

            Assert.True(receiver.TryReceive(out _));
            sendTask.WaitFor();
            Assert.True(sendTask.IsCompletedSuccessfully);

            var remaining = receiver.ReceiveAll();
            Assert.Equal(limit, remaining.Count);
            Assert.Equal(99, remaining.AsSpan()[0]);
        }

        [Fact]
        public async Task PostAsyncWaitsAgainAfterQueueRefills()
        {
            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, 1, 2.Seconds());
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

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWithoutWaiting_EvictsLowestPriorityToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, 2);
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);

            await MessageFlowTestContracts.PostVariant(receiver, 5, postVariant);
            await MessageFlowTestContracts.PostVariant(receiver, 3, postVariant);
            await MessageFlowTestContracts.PostVariant(receiver, 4, postVariant); // evicts 3
            await MessageFlowTestContracts.PostVariant(receiver, 1, postVariant); // evicts itself (lowest)

            Assert.Equal(new[] { 5, 4 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Equal(new object[] { 3, 1 }, MessageFlowTestContracts.Drain(alt));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWithoutElse_KeepsHighestPriorities(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, 2);
            foreach (var i in new[] { 2, 9, 1, 7 }) await MessageFlowTestContracts.PostVariant(receiver, i, postVariant);

            Assert.Equal(new[] { 9, 7 }, MessageFlowTestContracts.Drain(receiver));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task FullQueueWaitingTimesOut_EnqueuesAndEvictsLowestPriorityToElse(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, 1, 20.Milliseconds());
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

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, 1, 10.Seconds());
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

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default);
            await MessageFlowTestContracts.PostVariant(receiver, "dropped", postVariant);

            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);
            await MessageFlowTestContracts.PostVariant(receiver, "forwarded", postVariant);

            Assert.True(receiver.IsEmpty);
            Assert.Equal(new object[] { "forwarded" }, MessageFlowTestContracts.Drain(alt));
        }

        [Fact]
        public void ReceiveManyAndPeekManyRespectMaxItemsAndPriorityOrder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default);
            Assert.Equal(typeof(int), receiver.ConsumedMessageType);
            Assert.Empty(receiver.ReceiveMany(10));
            Assert.Empty(receiver.PeekMany(10));
            Assert.False(receiver.TryPeek(out _));
            Assert.False(receiver.TryReceive(out _));

            foreach (var i in new[] { 3, 1, 5, 2, 4 }) receiver.Post(i);
            var buffer = new SlicedBuffer<int>(4);

            Assert.Empty(receiver.PeekMany(0, buffer));
            Assert.Empty(receiver.ReceiveMany(-1, buffer));
            Assert.True(receiver.TryPeek(out int top));
            Assert.Equal(5, top);
            Assert.Equal(new[] { 5, 4 }, receiver.PeekMany(2, buffer).ToArray());
            Assert.Equal(5, receiver.Count);
            Assert.Equal(new[] { 5, 4, 3 }, receiver.ReceiveMany(3, buffer).ToArray());
            Assert.Equal(new[] { 2, 1 }, receiver.PeekMany(10).ToArray());
            Assert.Equal(new[] { 2, 1 }, receiver.ReceiveMany(10).ToArray());
            Assert.True(receiver.IsEmpty);
        }

        [Fact]
        public async Task WaitOverloadsReflectQueueState()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default);
            await MessageFlowTestContracts.AssertNotSignaledAsync(receiver);
            Assert.True(receiver.TryConvertToWaitHandle(out var nativeHandle));
            Assert.False(nativeHandle.WaitOne(0));

            receiver.Post(1);
            await MessageFlowTestContracts.AssertSignaledAsync(receiver);
            Assert.True(nativeHandle.WaitOne(1000));

            var notifications = new QueueReceiver<bool>();
            receiver.Notifier.ConnectTo(notifications);
            Assert.True(receiver.TryReceive(out _));
            Assert.Equal(new[] { false }, MessageFlowTestContracts.Drain(notifications));
            Assert.Same(receiver.WaitHandle.WaitingTask, receiver.WaitingTask);
        }

        [Fact]
        public async Task GetQueuedMessagesAndClear()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new PriorityQueueReceiver<int>(Comparer<int>.Default, 2, 10.Seconds());
            receiver.Post(1);
            receiver.Post(2);
            Assert.True(receiver.IsFull);
            var queued = receiver.GetQueuedMesssages();
            Assert.Equal(2, queued.Length);
            Assert.Contains((object)1, queued);
            Assert.Contains((object)2, queued);

            var postTask = receiver.PostAsync(3);
            Assert.False(postTask.IsCompleted);

            receiver.Clear();
            Assert.Same(postTask, await Task.WhenAny(postTask, Task.Delay(5.Seconds())));
            Assert.Equal(new[] { 3 }, MessageFlowTestContracts.Drain(receiver));
            Assert.Empty(receiver.GetQueuedMesssages());
            Assert.False(receiver.IsFull);
        }
    }
}
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class ProcessingEndpointTests
    {
        [Fact]
        public void CanProcessMessage()
        {
            using var testContext = TestHelper.PrepareTestContext();

            bool processed = false;
            var sender = new Sender();
            var processor = new ProcessingEndpoint<bool>(msg => processed = msg);
            sender.ConnectTo(processor);
            sender.Send(true);
            Assert.True(processed);
        }

        [Fact]
        public void CanProcessMessageAsync()
        {
            using var testContext = TestHelper.PrepareTestContext();

            bool processed = false;
            var sender = new Sender();
            var processor = new ProcessingEndpoint<bool>(async msg =>
            {
                await Task.Yield();
                processed = msg;
            });
            sender.ConnectTo(processor);
            sender.Send(true);
            Assert.True(processed);
        }

        [Fact]
        public void SyncCheckedFalseRoutesMessageToElse()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var endpoint = new ProcessingEndpoint<int>(_ => false);
            var sink = new RecordingSink();
            endpoint.Else.ConnectTo(sink);

            endpoint.Post(17);

            Assert.Equal(new object[] { 17 }, sink.Snapshot());
        }

        [Fact]
        public async Task AsyncCheckedFalseRoutesMessageToElseAsync()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var endpoint = new ProcessingEndpoint<int>(_ => tcs.Task);
            var sink = new RecordingSink();
            endpoint.Else.ConnectTo(sink);

            var postTask = endpoint.PostAsync(42);
            Assert.False(postTask.IsCompleted);

            tcs.SetResult(false);
            await postTask;

            Assert.Equal(new object[] { 42 }, sink.Snapshot());
        }

        [Fact]
        public async Task AsyncCheckedRejectWithoutElseCompletes()
        {
            using var testContext = TestHelper.PrepareTestContext();

            bool invoked = false;
            var endpoint = new ProcessingEndpoint<int>(value =>
            {
                invoked = true;
                return Task.FromResult(false);
            });

            await endpoint.PostAsync(7);

            Assert.True(invoked);
        }

        [Fact]
        public async Task AsyncActionPostAsyncReturnsUnderlyingTask()
        {
            using var testContext = TestHelper.PrepareTestContext();

            bool invoked = false;
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var endpoint = new ProcessingEndpoint<int>(value =>
            {
                invoked = true;
                return tcs.Task;
            });

            var postTask = endpoint.PostAsync(5);

            Assert.Same(tcs.Task, postTask);
            Assert.True(invoked);

            Assert.False(postTask.IsCompleted);
            tcs.SetResult(null);
            await postTask;
        }

        [Fact]
        public void NonMatchingMessageTypesAreForwardedToElse()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var endpoint = new ProcessingEndpoint<int>(_ => true);
            var sink = new RecordingSink();
            endpoint.Else.ConnectTo(sink);

            string text = "foreign";
            endpoint.Post(text);
            double other = 3.14;
            endpoint.Post(in other);

            Assert.Equal(new object[] { text, other }, sink.Snapshot());
        }

        private sealed class RecordingSink : IMessageSink
        {
            private readonly List<object> messages = new List<object>();

            public object[] Snapshot()
            {
                lock (messages)
                {
                    return messages.ToArray();
                }
            }

            public void Post<M>(in M message)
            {
                lock (messages)
                {
                    messages.Add(message);
                }
            }

            public void Post<M>(M message)
            {
                lock (messages)
                {
                    messages.Add(message);
                }
            }

            public Task PostAsync<M>(M message)
            {
                Post(message);
                return Task.CompletedTask;
            }
        }

        [Fact]
        public void PostingAnAsyncActionFromASingleThreadContextDoesNotDeadlock()
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var context = new SingleThreadSynchronizationContext();

            bool processed = false;
            var processor = new ProcessingEndpoint<bool>(async msg =>
            {
                // ConfigureAwait(true) forces the continuation back onto the captured context,
                // which is exactly the situation that deadlocks a naive sync-over-async Post.
                await Task.Delay(20).ConfigureAwait(true);
                processed = msg;
            });

            var finished = new ManualResetEventSlim(false);
            context.Post(_ =>
            {
                processor.Post(true);
                finished.Set();
            }, null);

            Assert.True(finished.Wait(10.Seconds()));
            Assert.True(processed);
        }

        /// <summary>
        /// Creates an endpoint of the given kind (0 = Action, 1 = Func&lt;Task&gt;, 2 = Func&lt;bool&gt;, 3 = Func&lt;Task&lt;bool&gt;&gt;)
        /// that records processed ints and accepts only even numbers in the checked variants.
        /// </summary>
        private static ProcessingEndpoint<int> CreateEndpoint(int kind, List<int> processed)
        {
            switch (kind)
            {
                case 0: return new ProcessingEndpoint<int>((Action<int>)(m => { lock (processed) processed.Add(m); }));
                case 1: return new ProcessingEndpoint<int>(async m => { await Task.Yield(); lock (processed) processed.Add(m); });
                case 2: return new ProcessingEndpoint<int>(m => { lock (processed) processed.Add(m); return m % 2 == 0; });
                default: return new ProcessingEndpoint<int>(async m => { await Task.Yield(); lock (processed) processed.Add(m); return m % 2 == 0; });
            }
        }

        public static TheoryData<int, int> KindsAndVariants()
        {
            var data = new TheoryData<int, int>();
            for (int kind = 0; kind < 4; kind++)
                for (int variant = 0; variant < 3; variant++)
                    data.Add(kind, variant);
            return data;
        }

        [Theory]
        [MemberData(nameof(KindsAndVariants))]
        public async Task AllKindsProcessAndRouteRejectedOrWrongTypedMessagesToElse(int kind, int variant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var processed = new List<int>();
            var endpoint = CreateEndpoint(kind, processed);
            var rejected = new QueueReceiver<object>();
            endpoint.Else.ConnectTo(rejected);
            Assert.Equal(typeof(int), endpoint.ConsumedMessageType);

            await MessageFlowTestContracts.PostVariant(endpoint, 2, variant);
            await MessageFlowTestContracts.PostVariant(endpoint, 3, variant);
            await MessageFlowTestContracts.PostVariant(endpoint, "text", variant);

            Assert.Equal(new[] { 2, 3 }, processed);
            bool isChecked = kind >= 2;
            var expectedElse = isChecked ? new object[] { 3, "text" } : new object[] { "text" };
            Assert.Equal(expectedElse, MessageFlowTestContracts.Drain(rejected));
        }

        [Theory]
        [MemberData(nameof(KindsAndVariants))]
        public async Task AllKindsDropRejectedOrWrongTypedMessagesWithoutElse(int kind, int variant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var processed = new List<int>();
            var endpoint = CreateEndpoint(kind, processed);
            if (variant == 2) _ = endpoint.Else; // Else exists but has no connected sinks.

            await MessageFlowTestContracts.PostVariant(endpoint, 3, variant);
            await MessageFlowTestContracts.PostVariant(endpoint, "text", variant);
            await MessageFlowTestContracts.PostVariant(endpoint, 4, variant);

            Assert.Equal(new[] { 3, 4 }, processed);
        }
    }
}
using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class RequestSenderTests
    {
        [Fact]
        public async Task Async_forward_is_awaited_before_response_is_returned()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, string>();
            var responder = new AsyncResponder(requester);
            requester.ConnectTo(responder);

            var sendTask = requester.SendRequestAsync(7);

            Assert.False(sendTask.IsCompleted); // awaiting responder.PostAsync

            responder.CompletePending(); // finishes PostAsync

            var result = await sendTask;
            Assert.Equal("R7", result);
        }

        [Fact]
        public async Task Times_out_when_no_response_arrives()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, int>(timeout: 50.Milliseconds());

            var task = requester.SendRequestAsync(1);

            var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => task);
            Assert.IsType<TaskCanceledException>(ex);
        }

        [Fact]
        public async Task Times_out_even_if_sender_is_unreferenced_and_GC_runs()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // The sender is only reachable through its own pending request, so a forced GC must not collect the timeout handling.
            var task = SendWithUnreferencedSender();
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20);
            }

            var completed = await Task.WhenAny(task, Task.Delay(5.Seconds()));
            Assert.Same(task, completed);
            await Assert.ThrowsAsync<TaskCanceledException>(() => task);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static Task<int> SendWithUnreferencedSender() => new RequestSender<int, int>(timeout: 200.Milliseconds()).SendRequestAsync(1);

        [Fact]
        public async Task Sender_becomes_collectable_after_pending_requests_timed_out()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var weakSender = await SendAndAwaitTimeout();
            for (int i = 0; i < 3 && weakSender.IsAlive; i++)
            {
                await Task.Delay(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(weakSender.IsAlive);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<WeakReference> SendAndAwaitTimeout()
        {
            var sender = new RequestSender<int, int>(timeout: 30.Milliseconds());
            await Assert.ThrowsAsync<TaskCanceledException>(() => sender.SendRequestAsync(1));
            return new WeakReference(sender);
        }

        [Fact]
        public async Task Staggered_requests_time_out_individually()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, int>(timeout: 150.Milliseconds());
            var first = requester.SendRequestAsync(1);
            await Task.Delay(100);
            var second = requester.SendRequestAsync(2);

            await Assert.ThrowsAsync<TaskCanceledException>(() => first);
            Assert.False(second.IsCompleted);
            await Assert.ThrowsAsync<TaskCanceledException>(() => second);

            // A new request after the loop ended must restart the timeout handling.
            await Assert.ThrowsAsync<TaskCanceledException>(() => requester.SendRequestAsync(3));
        }

        [Fact]
        public async Task Correlates_multiple_inflight_requests_out_of_order()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, string>();
            var receiver = new QueueReceiver<IRequestMessage<int>>();
            var responseSender = new Sender<IResponseMessage<string>>();

            requester.ConnectTo(receiver);
            responseSender.ConnectTo(requester);

            var t1 = requester.SendRequestAsync(1);
            var t2 = requester.SendRequestAsync(2);

            Assert.True(receiver.TryReceive(out var first));
            Assert.True(receiver.TryReceive(out var second));

            // Respond out of order
            responseSender.SendResponse("B", second.RequestId);

            Assert.Equal("B", await t2);
            Assert.False(t1.IsCompleted);

            responseSender.SendResponse("A", first.RequestId);

            Assert.Equal("A", await t1);
        }

        private sealed class AsyncResponder : IMessageSink
        {
            private readonly RequestSender<int, string> requester;
            private readonly TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private long pendingRequestId;

            public AsyncResponder(RequestSender<int, string> requester)
            {
                this.requester = requester;
            }

            public void Post<M>(in M message)
            {
                Post(message);
            }

            public void Post<M>(M message)
            {
                if (message is IRequestMessage<int> req)
                {
                    pendingRequestId = req.RequestId;
                    requester.Post(new ResponseMessage<string>($"R{req.Content}", req.RequestId));
                }
            }

            public Task PostAsync<M>(M message)
            {
                Post(message);
                return completion.Task;
            }

            public void CompletePending()
            {
                completion.TrySetResult(true);
            }
        }

        /// <summary>
        /// Minimal replier answering int requests with "R{content}" via the posting variant used for the request.
        /// </summary>
        private sealed class EchoReplier : IReplier
        {
            private readonly Sender sender = new Sender();
            public int CountConnectedSinks => sender.CountConnectedSinks;
            public bool NoConnectedSinks => sender.NoConnectedSinks;
            public void ConnectTo(IMessageSink sink, bool weakReference = false) => sender.ConnectTo(sink, weakReference);
            public IMessageSource ConnectTo(IMessageFlowConnection sink, bool weakReference = false) => sender.ConnectTo(sink, weakReference);
            public void DisconnectAll() => sender.DisconnectAll();
            public void DisconnectFrom(IMessageSink sink) => sender.DisconnectFrom(sink);
            public IMessageSink[] GetConnectedSinks() => sender.GetConnectedSinks();
            public bool IsConnected(IMessageSink sink) => sender.IsConnected(sink);

            public void Post<M>(in M message)
            {
                if (message is IRequestMessage<int> req)
                {
                    var response = Respond(req);
                    sender.Send(in response);
                }
            }

            public void Post<M>(M message)
            {
                if (message is IRequestMessage<int> req) sender.Send(Respond(req));
            }

            public Task PostAsync<M>(M message)
            {
                if (message is IRequestMessage<int> req) return sender.SendAsync(Respond(req));
                return Task.CompletedTask;
            }

            private static IResponseMessage<string> Respond(IRequestMessage<int> req) => new ResponseMessage<string>($"R{req.Content}", req.RequestId);
        }

        [Fact]
        public void ConnectionManagementAndTypes()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, string>();
            Assert.Equal(typeof(IRequestMessage<int>), requester.SentMessageType);
            Assert.Equal(typeof(IResponseMessage<string>), requester.ConsumedMessageType);
            MessageFlowTestContracts.AssertConnectionManagement(requester);
        }

        [Fact]
        public async Task ConnectToAndBackRoundTripsSyncAndAsyncRequests()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, string>(TimeSpan.FromSeconds(10));
            var replier = new EchoReplier();
            requester.ConnectToAndBack(replier);

            Assert.True(requester.IsConnected(replier));
            Assert.True(replier.IsConnected(requester));
            Assert.Equal("R1", requester.SendRequest(1));
            Assert.Equal("R2", await requester.SendRequestAsync(2));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ResponsesAreCorrelatedForAllPostVariantsAndOthersAreIgnored(int variant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var requester = new RequestSender<int, string>(TimeSpan.FromSeconds(10));
            var requests = new QueueReceiver<IRequestMessage<int>>();
            requester.ConnectTo(requests);

            // Responses without any pending request are ignored.
            await MessageFlowTestContracts.PostVariant<IResponseMessage<string>>(requester, new ResponseMessage<string>("none", 1), variant);

            var t1 = requester.SendRequestAsync(1);
            var t2 = requester.SendRequestAsync(2);
            Assert.True(requests.TryReceive(out var r1));
            Assert.True(requests.TryReceive(out var r2));

            // Unknown request ids and other message types are ignored while several requests are pending.
            await MessageFlowTestContracts.PostVariant<IResponseMessage<string>>(requester, new ResponseMessage<string>("unknown", r1.RequestId ^ r2.RequestId ^ 1), variant);
            await MessageFlowTestContracts.PostVariant(requester, "not a response", variant);
            Assert.False(t1.IsCompleted);
            Assert.False(t2.IsCompleted);

            await MessageFlowTestContracts.PostVariant<IResponseMessage<string>>(requester, new ResponseMessage<string>("A", r1.RequestId), variant);
            Assert.Equal("A", await t1);

            // Single pending request with a non-matching id is ignored as well.
            await MessageFlowTestContracts.PostVariant<IResponseMessage<string>>(requester, new ResponseMessage<string>("unknown", r1.RequestId), variant);
            Assert.False(t2.IsCompleted);

            await MessageFlowTestContracts.PostVariant<IResponseMessage<string>>(requester, new ResponseMessage<string>("B", r2.RequestId), variant);
            Assert.Equal("B", await t2);
        }
    }
}
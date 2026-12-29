using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class BufferingForwarderTests
    {
        [Theory]
        [InlineData(42)]
        [InlineData("test string")]
        public void CanForwardObjectsAndValues<T>(T message)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender<T>();
            var forwarder = new BufferingForwarder<object>(10);
            var sink = new LatestMessageReceiver<T>();
            sender.ConnectTo(forwarder).ConnectTo(sink);
            sender.Send(message);
            Assert.True(sink.HasMessage);
            Assert.Equal(message, sink.LatestMessageOrDefault);
        }

        [Fact]
        public void BuffersForwardedDataAndSendsItOnConnection()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender<int>();
            var forwarder = new BufferingForwarder<int>(10);
            var sink = new QueueReceiver<int>();
            sender.ConnectTo(forwarder);
            sender.Send(1);
            sender.Send(2);
            sender.Send(3);
            forwarder.ConnectTo(sink);
            Assert.Equal(3, sink.Count);
            sender.Send(4);
            Assert.Equal(4, sink.Count);
            Assert.Contains(1, sink.PeekAll());
            Assert.Contains(2, sink.PeekAll());
            Assert.Contains(3, sink.PeekAll());
            Assert.Contains(4, sink.PeekAll());

            var sink2 = new QueueReceiver<int>();
            forwarder.ConnectTo(sink2);
            Assert.Equal(4, sink2.Count);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void RejectsInvalidBufferSize(int bufferSize)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentOutOfRangeException>(() => new BufferingForwarder<int>(bufferSize));
            Assert.Throws<ArgumentOutOfRangeException>(() => new BufferingForwarder(bufferSize));
        }

        [Fact]
        public void ConnectionManagementAndTypes()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var forwarder = new BufferingForwarder<int>(3);
            Assert.Equal(typeof(int), forwarder.SentMessageType);
            Assert.Equal(typeof(int), forwarder.ConsumedMessageType);
            MessageFlowTestContracts.AssertConnectionManagement(forwarder);
            MessageFlowTestContracts.AssertConnectionManagement(new BufferingForwarder(3));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task BuffersOnlyLatestTypedMessagesButForwardsAll(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var forwarder = new BufferingForwarder<int>(2);
            var live = new QueueReceiver<object>();
            forwarder.ConnectTo(live);

            await MessageFlowTestContracts.PostVariant(forwarder, 1, postVariant);
            await MessageFlowTestContracts.PostVariant(forwarder, "not buffered", postVariant);
            await MessageFlowTestContracts.PostVariant(forwarder, 2, postVariant);
            await MessageFlowTestContracts.PostVariant(forwarder, 3, postVariant);

            Assert.Equal(new object[] { 1, "not buffered", 2, 3 }, MessageFlowTestContracts.Drain(live));
            Assert.Equal(new[] { 2, 3 }, forwarder.GetAllBufferEntries());

            // Replay on connection via the IMessageFlowConnection overload, returning the connected element.
            var late = new Forwarder<int>();
            var lateSink = new QueueReceiver<int>();
            late.ConnectTo(lateSink);
            Assert.Same(late, forwarder.ConnectTo(late));
            Assert.Equal(new[] { 2, 3 }, MessageFlowTestContracts.Drain(lateSink));
        }

        [Fact]
        public void AddRangeToBufferDoesNotForwardButIsReplayed()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var forwarder = new BufferingForwarder<int>(5);
            var live = new QueueReceiver<int>();
            forwarder.ConnectTo(live);

            forwarder.AddRangeToBuffer(new List<int> { 1, 2, 3 });

            Assert.True(live.IsEmpty);
            Assert.Equal(new[] { 1, 2, 3 }, forwarder.GetAllBufferEntries());

            var late = new QueueReceiver<int>();
            forwarder.ConnectTo(late);
            Assert.Equal(new[] { 1, 2, 3 }, MessageFlowTestContracts.Drain(late));
        }

        [Fact]
        public void NonGenericForwarderBuffersAnyMessage()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var forwarder = new BufferingForwarder(2);
            forwarder.Post(1);
            forwarder.Post("two");

            var late = new QueueReceiver<object>();
            forwarder.ConnectTo(late);
            Assert.Equal(new object[] { 1, "two" }, MessageFlowTestContracts.Drain(late));
        }
    }
}
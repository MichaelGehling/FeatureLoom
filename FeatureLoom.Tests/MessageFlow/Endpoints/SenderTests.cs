using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class SenderTests
    {
        [Theory]
        [InlineData(42)]
        [InlineData("test string")]
        public void CanSendObjectsAndValues<T>(T message)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender<T>();
            var sink = new LatestMessageReceiver<T>();
            sender.ConnectTo(sink);
            sender.Send(message);
            Assert.True(sink.HasMessage);
            Assert.Equal(message, sink.LatestMessageOrDefault);
        }

        [Fact]
        public void CanConnectToMultipleSinks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var sinkInt1 = new LatestMessageReceiver<int>();
            var sinkInt2 = new LatestMessageReceiver<int>();
            var sinkString = new LatestMessageReceiver<string>();
            sender.ConnectTo(sinkInt1);
            sender.ConnectTo(sinkInt2);
            sender.ConnectTo(sinkString);

            Assert.Equal(3, sender.CountConnectedSinks);

            sender.Send(42);
            sender.Send("test string");

            Assert.True(sinkInt1.HasMessage);
            Assert.Equal(42, sinkInt1.LatestMessageOrDefault);
            Assert.True(sinkInt2.HasMessage);
            Assert.Equal(42, sinkInt2.LatestMessageOrDefault);
            Assert.True(sinkString.HasMessage);
            Assert.Equal("test string", sinkString.LatestMessageOrDefault);
        }

        [Fact]
        public void CanDisconnectSinks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var sinkInt1 = new LatestMessageReceiver<int>();
            var sinkInt2 = new LatestMessageReceiver<int>();
            sender.ConnectTo(sinkInt1);
            sender.ConnectTo(sinkInt2);
            Assert.Equal(2, sender.CountConnectedSinks);
            sender.DisconnectFrom(sinkInt2);
            Assert.Equal(1, sender.CountConnectedSinks);

            sender.Send(42);

            Assert.True(sinkInt1.HasMessage);
            Assert.Equal(42, sinkInt1.LatestMessageOrDefault);
            Assert.False(sinkInt2.HasMessage);
            Assert.NotEqual(42, sinkInt2.LatestMessageOrDefault);
        }

        [Fact]
        public void ProvidesConnectedSinks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender();
            var sinkInt1 = new LatestMessageReceiver<int>();
            var sinkInt2 = new LatestMessageReceiver<int>();
            sender.ConnectTo(sinkInt1);
            sender.ConnectTo(sinkInt2);
            Assert.Contains(sinkInt1, sender.GetConnectedSinks());
            Assert.Contains(sinkInt2, sender.GetConnectedSinks());
        }

        [Fact]
        public void ConnectionManagement()
        {
            using var testContext = TestHelper.PrepareTestContext();

            MessageFlowTestContracts.AssertConnectionManagement(new Sender());
            var typed = new Sender<int>();
            Assert.Equal(typeof(int), typed.SentMessageType);
            MessageFlowTestContracts.AssertConnectionManagement(typed);
        }

        [Fact]
        public async Task AllSendVariantsDeliverInOrder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var untyped = new Sender();
            var typed = new Sender<int>();
            var untypedSink = new QueueReceiver<object>();
            var typedSink = new QueueReceiver<int>();
            untyped.ConnectTo(untypedSink);
            typed.ConnectTo(typedSink);

            int value = 1;
            untyped.Send(in value);
            untyped.Send("two");
            await untyped.SendAsync(3);
            typed.Send(in value);
            typed.Send(2);
            await typed.SendAsync(3);

            Assert.Equal(new object[] { 1, "two", 3 }, MessageFlowTestContracts.Drain(untypedSink));
            Assert.Equal(new[] { 1, 2, 3 }, MessageFlowTestContracts.Drain(typedSink));
        }
    }
}
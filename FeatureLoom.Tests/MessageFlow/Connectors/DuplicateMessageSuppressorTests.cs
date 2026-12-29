using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class DuplicateMessageSuppressorTests
    {
        [Theory]
        [InlineData(42)]
        [InlineData("test string")]
        public void CanForwardObjectsAndValues<T>(T message)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sender = new Sender<T>();
            var suppressor = new DuplicateMessageSuppressor<T>(100.Milliseconds());
            var sink = new LatestMessageReceiver<T>();
            sender.ConnectTo(suppressor).ConnectTo(sink);
            sender.Send(message);
            Assert.True(sink.HasMessage);
            Assert.Equal(message, sink.LatestMessageOrDefault);
        }

        [Fact]
        public void SuppressesIdenticalMessagesWithinTimeFrame()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var suppressionTime = 100.Milliseconds();
            var sender = new Sender();
            var suppressor = new DuplicateMessageSuppressor<int>(suppressionTime, null, true);
            var counter = new MessageCounter();
            sender.ConnectTo(suppressor).ConnectTo(counter);

            sender.Send(42);
            Assert.Equal(1, counter.Counter);
            sender.Send(42);
            Assert.Equal(1, counter.Counter);
            sender.Send(99);
            Assert.Equal(2, counter.Counter);
            sender.Send(42);
            Assert.Equal(2, counter.Counter);
            sender.Send(99);
            Assert.Equal(2, counter.Counter);

            Thread.Sleep(suppressionTime);

            sender.Send(42);
            Assert.Equal(3, counter.Counter);
            sender.Send(99);
            Assert.Equal(4, counter.Counter);
        }

        [Fact]
        public void SupportsCustomIdentityCheck()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var suppressionTime = 100.Milliseconds();
            var sender = new Sender();
            var suppressor = new DuplicateMessageSuppressor<int>(suppressionTime, (a, b) =>
                {
                    return Math.Abs(a - b) <= 1;
                });
            var counter = new MessageCounter();
            sender.ConnectTo(suppressor).ConnectTo(counter);

            sender.Send(42);
            Assert.Equal(1, counter.Counter);
            sender.Send(42);
            Assert.Equal(1, counter.Counter);
            sender.Send(43);
            Assert.Equal(1, counter.Counter);
            sender.Send(41);
            Assert.Equal(1, counter.Counter);
            sender.Send(99);
            Assert.Equal(2, counter.Counter);
        }

        [Fact]
        public void ConstructorRejectsInvalidArgumentsAndConnectionManagementWorks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentOutOfRangeException>(() => new DuplicateMessageSuppressor<int>(TimeSpan.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DuplicateMessageSuppressor<int>(TimeSpan.FromSeconds(-1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DuplicateMessageSuppressor<int>(TimeSpan.FromSeconds(1), cleanupPeriode: TimeSpan.FromSeconds(-1)));
            MessageFlowTestContracts.AssertConnectionManagement(new DuplicateMessageSuppressor<int>(TimeSpan.FromSeconds(1)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task SuppressesDuplicatesAndForwardsOtherTypesForAllPostVariants(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var suppressor = new DuplicateMessageSuppressor<int>(TimeSpan.FromMinutes(1));
            var sink = new QueueReceiver<object>();
            suppressor.ConnectTo(sink);

            await MessageFlowTestContracts.PostVariant(suppressor, 1, postVariant);
            await MessageFlowTestContracts.PostVariant(suppressor, 1, postVariant);
            await MessageFlowTestContracts.PostVariant(suppressor, 2, postVariant);
            await MessageFlowTestContracts.PostVariant(suppressor, "other", postVariant);
            await MessageFlowTestContracts.PostVariant(suppressor, "other", postVariant);

            Assert.Equal(new object[] { 1, 2, "other", "other" }, MessageFlowTestContracts.Drain(sink));
        }

        [Fact]
        public void AddSuppressorSuppressesFutureMessages()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var suppressor = new DuplicateMessageSuppressor<int>(TimeSpan.FromMinutes(1));
            var sink = new QueueReceiver<int>();
            suppressor.ConnectTo(sink);

            suppressor.AddSuppressor(5);
            suppressor.Post(5);
            suppressor.Post(6);

            Assert.Equal(new[] { 6 }, MessageFlowTestContracts.Drain(sink));
        }

        [Fact]
        public void PreciseTimeSuppressionExpires()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var suppressor = new DuplicateMessageSuppressor<int>(TimeSpan.FromMilliseconds(20), preciseTime: true);
            var sink = new QueueReceiver<int>();
            suppressor.ConnectTo(sink);

            suppressor.Post(1);
            Thread.Sleep(100);
            suppressor.Post(1);

            Assert.Equal(new[] { 1, 1 }, MessageFlowTestContracts.Drain(sink));
        }
    }
}
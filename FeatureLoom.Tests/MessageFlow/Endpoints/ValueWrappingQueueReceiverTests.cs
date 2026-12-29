using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class ValueWrappingQueueReceiverTests
    {
        [Fact]
        public void ConstructorRejectsNullQueue()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentNullException>(() => new ValueWrappingQueueReceiver(null));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ValueTypesAreWrappedAndReferenceTypesPassThrough(int postVariant)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new ValueWrappingQueueReceiver();
            await MessageFlowTestContracts.PostVariant(receiver, 42, postVariant);
            await MessageFlowTestContracts.PostVariant(receiver, "text", postVariant);

            Assert.Equal(2, receiver.Count);
            Assert.True(receiver.TryReceive(out object first));
            var wrapper = Assert.IsType<ValueWrapper<int>>(first);
            Assert.True(wrapper.IsValid);
            Assert.Equal(typeof(int), ((IValueWrapper)wrapper).WrappedType);
            Assert.Equal(42, wrapper.UnwrapAndDispose());

            Assert.True(receiver.TryReceive(out object second));
            Assert.Equal("text", second);
            Assert.True(receiver.IsEmpty);
        }

        [Fact]
        public void WrapsExistingQueueAndDelegatesState()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var inner = new QueueReceiver<object>(2);
            var receiver = new ValueWrappingQueueReceiver(inner);
            Assert.Equal(typeof(object), receiver.ConsumedMessageType);
            Assert.Same(inner.WaitHandle, receiver.WaitHandle);
            Assert.Same(inner.Else, receiver.Else);

            receiver.Post("a");
            receiver.Post("b");
            Assert.Equal(2, inner.Count);
            Assert.True(receiver.IsFull);
            Assert.False(receiver.IsEmpty);

            Assert.True(receiver.TryPeek(out object peeked));
            Assert.Equal("a", peeked);
            Assert.Equal(new object[] { "a", "b" }, receiver.PeekMany(10).ToArray());
            Assert.Equal(new object[] { "a" }, receiver.ReceiveMany(1).ToArray());
            Assert.Equal(new object[] { "b" }, receiver.ReceiveMany(10).ToArray());
            Assert.True(receiver.IsEmpty);
        }

        [Fact]
        public void OverflowIsForwardedToElseWrapped()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new ValueWrappingQueueReceiver(1, default, dropLatestMessageOnFullQueue: true);
            var alt = new QueueReceiver<object>();
            receiver.Else.ConnectTo(alt);

            receiver.Post(1);
            receiver.Post(2);

            Assert.True(alt.TryReceive(out object dropped));
            Assert.Equal(2, Assert.IsType<ValueWrapper<int>>(dropped).UnwrapAndDispose());
            Assert.True(receiver.TryReceive(out object kept));
            Assert.Equal(1, Assert.IsType<ValueWrapper<int>>(kept).UnwrapAndDispose());
        }

        [Fact]
        public async Task WaitOverloadsAreDelegated()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new ValueWrappingQueueReceiver();
            await MessageFlowTestContracts.AssertNotSignaledAsync(receiver);
            Assert.True(receiver.TryConvertToWaitHandle(out var nativeHandle));
            Assert.False(nativeHandle.WaitOne(0));

            var notifications = new QueueReceiver<bool>();
            receiver.Notifier.ConnectTo(notifications);

            receiver.Post("x");
            await MessageFlowTestContracts.AssertSignaledAsync(receiver);
            Assert.True(nativeHandle.WaitOne(1000));
            Assert.Equal(new[] { true }, MessageFlowTestContracts.Drain(notifications));
        }

        [Fact]
        public async Task WaitAsyncCompletesWhenMessageArrives()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var receiver = new ValueWrappingQueueReceiver();
            var waitTask = receiver.WaitAsync(5.Seconds());
            Assert.False(waitTask.IsCompleted);
            await receiver.PostAsync(7);
            Assert.True(await waitTask);
        }
    }
}

using FeatureLoom.MessageFlow;
using FeatureLoom.Diagnostics;
using FeatureLoom.Time;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using FeatureLoom.Helpers;

namespace FeatureLoom.Synchronization
{
    public class SharedDataTests
    {
        [Fact]
        public void PreventsConcurrentWriteAccess()
        {
            using var testContext = TestHelper.PrepareTestContext();

            SharedData<int> sharedData = new SharedData<int>(42);
            Task task;
            using (var data = sharedData.GetWriteAccess())
            {
                data.SetValue(1);

                task = Task.Run(() =>
                {
                    using (var data2 = sharedData.GetWriteAccess())
                    {
                        data2.SetValue(2);
                    }
                });
                Thread.Sleep(10.Milliseconds());
                Assert.Equal(1, data.Value);
            }
            task.WaitFor();
            using (var data = sharedData.GetReadAccess())
            {
                Assert.Equal(2, data.Value);
            }
        }

        [Fact]
        public void AllowsConcurrentReadAccess()
        {
            using var testContext = TestHelper.PrepareTestContext();

            SharedData<int> sharedData = new SharedData<int>(42);
            Task task;
            using (var data = sharedData.GetReadAccess())
            {
                int value = 0;

                task = Task.Run(() =>
                {
                    using (var data2 = sharedData.GetReadAccess())
                    {
                        value = data2.Value;
                    }
                });
                Assert.True(task.Wait(100));
                Assert.Equal(data.Value, value);
            }
        }

        [Fact]
        public void NotifiesAfterWriteAccessIfNotSuppressed()
        {
            using var testContext = TestHelper.PrepareTestContext();

            SharedData<int> sharedData = new SharedData<int>(42);
            LatestMessageReceiver<SharedDataUpdateNotification> receiver = new LatestMessageReceiver<SharedDataUpdateNotification>();
            sharedData.UpdateNotifications.ConnectTo(receiver);

            using (var access = sharedData.GetWriteAccess(111))
            {
                access.SetValue(43);
            }
            Assert.True(receiver.TryReceive(out SharedDataUpdateNotification note));
            Assert.Equal(111, note.originatorId);
            Assert.Equal(sharedData, note.sharedData);

            using (var access = sharedData.GetWriteAccess(111))
            {
                access.SetValue(44);
                access.SuppressPublishUpdate();
            }
            Assert.False(receiver.TryReceive(out SharedDataUpdateNotification note2));
        }

        [Fact]
        public void WithWriteAccess_SuppressPublishUpdateInsideAction_SendsNoNotification()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sharedData = new SharedData<int>(1);
            var receiver = new LatestMessageReceiver<SharedDataUpdateNotification>();
            sharedData.UpdateNotifications.ConnectTo(receiver);

            sharedData.WithWriteAccess(access =>
            {
                access.SetValue(2);
                access.SuppressPublishUpdate();
            });

            Assert.False(receiver.HasMessage);
            sharedData.WithReadAccess(access => Assert.Equal(2, access.Value));

            sharedData.WithWriteAccess(access => access.SetValue(3), 7);
            Assert.True(receiver.TryReceive(out var note));
            Assert.Equal(7, note.originatorId);
        }

        [Fact]
        public void SuppressPublishUpdate_OnlyAffectsTheCurrentWriteAccess()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sharedData = new SharedData<int>(1);
            var receiver = new LatestMessageReceiver<SharedDataUpdateNotification>();
            sharedData.UpdateNotifications.ConnectTo(receiver);

            using (var access = sharedData.GetWriteAccess()) access.SuppressPublishUpdate();
            Assert.False(receiver.HasMessage);

            using (var access = sharedData.GetWriteAccess()) access.SetValue(2);
            Assert.True(receiver.TryReceive(out var note));
            Assert.Equal(-1, note.originatorId);
        }

        [Fact]
        public void WithWriteAccess_ActionThrows_ReleasesLockAndNotifies()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sharedData = new SharedData<int>(1);
            var receiver = new LatestMessageReceiver<SharedDataUpdateNotification>();
            sharedData.UpdateNotifications.ConnectTo(receiver);

            Assert.Throws<System.InvalidOperationException>(() => sharedData.WithWriteAccess(access =>
            {
                access.SetValue(2);
                throw new System.InvalidOperationException();
            }));

            Assert.True(receiver.HasMessage);
            var task = Task.Run(() => sharedData.WithWriteAccess(access => access.SetValue(3)));
            Assert.True(task.Wait(5000));
            using (var access = sharedData.GetReadAccess()) Assert.Equal(3, access.Value);
        }

        [Fact]
        public void Handles_DoubleDisposeAndDefaultDispose_AreNoOps()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sharedData = new SharedData<int>(1);
            var receiver = new LatestMessageReceiver<SharedDataUpdateNotification>();
            sharedData.UpdateNotifications.ConnectTo(receiver);

            var writer = sharedData.GetWriteAccess();
            writer.Dispose();
            Assert.True(receiver.TryReceive(out _));
            writer.Dispose();
            Assert.False(receiver.HasMessage);

            var reader = sharedData.GetReadAccess();
            reader.Dispose();
            reader.Dispose();

            default(SharedData<int>.WriteHandle).Dispose();
            default(SharedData<int>.ReadHandle).Dispose();
            Assert.False(receiver.HasMessage);

            // The lock must be free again: a write access from another thread completes.
            var task = Task.Run(() => sharedData.WithWriteAccess(access => access.SetValue(2)));
            Assert.True(task.Wait(5000));
        }

        [Fact]
        public void ValueType_ReturnsRuntimeTypeOrDeclaredTypeForNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            ISharedData sharedData = new SharedData<object>("text");
            Assert.Equal(typeof(string), sharedData.ValueType);

            var nullData = new SharedData<object>(null);
            Assert.Equal(typeof(object), nullData.ValueType);
        }

        [Fact]
        public void ConcurrentFirstSubscribers_AllReceiveUpdates()
        {
            using var testContext = TestHelper.PrepareTestContext();

            for (int round = 0; round < 100; round++)
            {
                var sharedData = new SharedData<int>(0);
                var receivers = new LatestMessageReceiver<SharedDataUpdateNotification>[4];
                var threads = new Thread[receivers.Length];
                using var barrier = new Barrier(threads.Length);
                for (int i = 0; i < threads.Length; i++)
                {
                    int index = i;
                    receivers[i] = new LatestMessageReceiver<SharedDataUpdateNotification>();
                    threads[i] = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        sharedData.UpdateNotifications.ConnectTo(receivers[index]);
                    });
                    threads[i].Start();
                }
                foreach (var thread in threads) thread.Join();

                sharedData.WithWriteAccess(access => access.SetValue(1));

                Assert.All(receivers, receiver => Assert.True(receiver.HasMessage));
            }
        }
    }
}
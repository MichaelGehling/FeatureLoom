using FeatureLoom.DependencyInversion;
using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization
{
    public class DistributedDataTests
    {
        [Fact]
        public void ChangedDataWillBePublishedToConnectedDistributedData()
        {
            using var testContext = TestHelper.PrepareTestContext();
            DistributedData<int> distributedData1 = new DistributedData<int>("myData");
            DistributedData<int> distributedData2 = new DistributedData<int>("myData");
            Connect(distributedData1, distributedData2);

            Assert.Equal(default, Read(distributedData1));
            Assert.Equal(default, Read(distributedData2));

            Write(distributedData1, 42);

            Assert.Equal(42, Read(distributedData2));
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void UpdateFromTheSameClockTickAsTheReceiversCreation_IsAccepted()
        {
            using var testContext = TestHelper.PrepareTestContext();
            Service<IAppTime>.CreateLocalServiceInstance(new ManualAppTime(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            var data1 = new DistributedData<int>("myData");
            var data2 = new DistributedData<int>("myData");
            Connect(data1, data2);

            Write(data1, 42);

            Assert.Equal(42, Read(data2));
        }

        [Fact]
        public void WritesWithinTheSameClockTick_Converge()
        {
            using var testContext = TestHelper.PrepareTestContext();
            Service<IAppTime>.CreateLocalServiceInstance(new ManualAppTime(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            var data1 = new DistributedData<int>("myData");
            var data2 = new DistributedData<int>("myData");
            Connect(data1, data2);

            Write(data1, 1);
            Write(data2, 2);
            Write(data1, 3);

            Assert.Equal(3, Read(data1));
            Assert.Equal(3, Read(data2));
            Assert.True(data1.Timestamp > new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Assert.Equal(data1.Timestamp, data2.Timestamp);
        }

        [Fact]
        public void LocalWriteWithoutConnectedSinks_RejectsOlderRemoteUpdates()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var t0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var time = new ManualAppTime(t0);
            Service<IAppTime>.CreateLocalServiceInstance(time);
            var data = new DistributedData<int>("myData");

            time.Now = t0.AddSeconds(2);
            Write(data, 5);
            data.UpdateReceiver.Post(new DistributedDataUpdate("7", "myData", t0.AddSeconds(1)));

            Assert.Equal(5, Read(data));
            Assert.Equal(t0.AddSeconds(2), data.Timestamp);
        }

        [Fact]
        public void NewerRemoteUpdate_IsApplied_AndNotifiesLocalSubscribers()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var t0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Service<IAppTime>.CreateLocalServiceInstance(new ManualAppTime(t0));
            var data = new DistributedData<int>("myData");
            var notifications = new LatestMessageReceiver<SharedDataUpdateNotification>();
            data.Data.UpdateNotifications.ConnectTo(notifications);

            data.UpdateReceiver.Post(new DistributedDataUpdate("7", "myData", t0.AddSeconds(1)));

            Assert.Equal(7, Read(data));
            Assert.Equal(t0.AddSeconds(1), data.Timestamp);
            Assert.True(notifications.HasMessage);
        }

        [Fact]
        public void RejectedOrForeignUpdates_DoNotChangeDataOrNotify()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var t0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Service<IAppTime>.CreateLocalServiceInstance(new ManualAppTime(t0));
            var data = new DistributedData<int>("myData");
            var notifications = new LatestMessageReceiver<SharedDataUpdateNotification>();
            data.Data.UpdateNotifications.ConnectTo(notifications);

            data.UpdateReceiver.Post(new DistributedDataUpdate("7", "myData", t0.AddSeconds(-1)));
            data.UpdateReceiver.Post(new DistributedDataUpdate("8", "otherData", t0.AddSeconds(1)));

            Assert.Equal(0, Read(data));
            Assert.False(notifications.HasMessage);
        }

        [Fact]
        public void InvalidSerializedData_IsLoggedAndIgnored()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var t0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Service<IAppTime>.CreateLocalServiceInstance(new ManualAppTime(t0));
            var data = new DistributedData<int>("myData");
            var notifications = new LatestMessageReceiver<SharedDataUpdateNotification>();
            data.Data.UpdateNotifications.ConnectTo(notifications);

            data.UpdateReceiver.Post(new DistributedDataUpdate("not json", "myData", t0.AddSeconds(1)));

            Assert.Equal(0, Read(data));
            Assert.Equal(t0, data.Timestamp);
            Assert.False(notifications.HasMessage);
            Assert.True(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ExistingSharedData_IsDistributed()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var shared = new SharedData<string>("initial");
            var data1 = new DistributedData<string>(shared, "text");
            var data2 = new DistributedData<string>("text");
            var updates = new LatestMessageReceiver<DistributedDataUpdate>();
            data1.UpdateSender.ConnectTo(updates);
            data1.UpdateSender.ConnectTo(data2.UpdateReceiver);

            Assert.Same(shared, data1.Data);
            Assert.Equal("text", data1.Uri);
            Assert.Equal("initial", Read(data1));

            shared.WithWriteAccess(access => access.SetValue("changed"));

            Assert.Equal("changed", Read(data2));
            Assert.True(updates.TryReceive(out var update));
            Assert.Equal("text", update.uri);
            Assert.Equal(data1.Timestamp, update.timestamp);
            Assert.Contains("changed", update.serializedData);
        }

        [Fact]
        public void ConcurrentWritesOnConnectedInstances_Converge()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var data1 = new DistributedData<int>("myData");
            var data2 = new DistributedData<int>("myData");
            Connect(data1, data2);

            var t1 = Task.Run(() => { for (int i = 0; i < 200; i++) Write(data1, i); });
            var t2 = Task.Run(() => { for (int i = 1000; i < 1200; i++) Write(data2, i); });
            Assert.True(Task.WaitAll(new[] { t1, t2 }, 10000));
            Write(data1, -1);

            Assert.Equal(-1, Read(data1));
            Assert.Equal(-1, Read(data2));
        }

        private static void Connect<T>(DistributedData<T> a, DistributedData<T> b)
        {
            a.UpdateSender.ConnectTo(b.UpdateReceiver);
            b.UpdateSender.ConnectTo(a.UpdateReceiver);
        }

        private static void Write<T>(DistributedData<T> data, T value)
        {
            using (var access = data.Data.GetWriteAccess()) access.SetValue(value);
        }

        private static T Read<T>(DistributedData<T> data)
        {
            using (var access = data.Data.GetReadAccess()) return access.Value;
        }

        private sealed class ManualAppTime : IAppTime
        {
            public ManualAppTime(DateTime now) => Now = now;

            public DateTime UnixTimeBase => new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public TimeSpan Elapsed => TimeSpan.Zero;
            public TimeKeeper TimeKeeper => new TimeKeeper(Elapsed);
            public TimeSpan CoarsePrecision => TimeSpan.Zero;
            public DateTime Now { get; set; }
            public DateTime CoarseNow => Now;
            public bool Wait(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken) => !cancellationToken.IsCancellationRequested;
            public Task<bool> WaitAsync(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken) => Task.FromResult(!cancellationToken.IsCancellationRequested);
        }
    }
}
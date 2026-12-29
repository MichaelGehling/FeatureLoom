using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class StatisticsMessageProbeTests
    {
        [Fact]
        public void Post_ByValueAndByRef_WithFilterAndConverter_BuffersMessages()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, string>(
                "probe",
                filter: value => value % 2 == 0,
                converter: value => $"v{value}",
                messageBufferSize: 10);

            probe.Post(1);
            int byRef = 2;
            probe.Post<int>(in byRef);
            probe.Post(3);
            probe.Post(4);

            Assert.Equal(2, probe.Counter);

            long pos = 0;
            var buffered = probe.GetBufferedMessages(ref pos);

            Assert.Equal(2, buffered.Length);
            Assert.Equal(new[] { "v2", "v4" }, buffered.Select(entry => entry.message).ToArray());
            Assert.All(buffered, entry => Assert.NotEqual(default, entry.timestamp));
        }

        [Fact]
        public void TimestampBufferUsed_WhenNoConverterProvided()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, int>("probe", messageBufferSize: 5);

            probe.Post(10);
            probe.Post(20);

            long msgPos = 0;
            var messages = probe.GetBufferedMessages(ref msgPos);
            Assert.Empty(messages);
            Assert.Equal(0, msgPos);

            long tsPos = 0;
            var timestamps = probe.GetBufferedTimestamps(ref tsPos);
            Assert.Equal(2, timestamps.Length);
            Assert.All(timestamps, timestamp => Assert.NotEqual(default, timestamp));
        }

        [Fact]
        public void Post_IgnoresMismatchedType()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, int>("probe", messageBufferSize: 5);

            probe.Post("not-an-int");
            probe.Post(7);

            Assert.Equal(1, probe.Counter);

            long tsPos = 0;
            var timestamps = probe.GetBufferedTimestamps(ref tsPos);
            Assert.Single(timestamps);
        }

        [Fact]
        public void TimeSliceCounters_Buffered_WhenSliceElapsed()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, int>(
                "probe",
                messageBufferSize: 0,
                timeSliceSize: TimeSpan.FromMilliseconds(10),
                maxTimeSlices: 5);

            probe.Post(1);

            AppTime.Wait(TimeSpan.FromMilliseconds(20));

            probe.Post(2);

            long pos = 0;
            var slices = probe.GetBufferedTimeSlices(ref pos);

            Assert.Single(slices);
            Assert.Equal(1, slices[0].counter);
            Assert.Equal(1, probe.CurrentTimeSlize.counter);
        }

        [Fact]
        public void WaitHandle_Signals_OnPost()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, int>("probe", messageBufferSize: 1);

            var waitHandle = probe.WaitHandle;
            Task waitingTask = waitHandle.WaitingTask;
            Assert.False(waitingTask.IsCompleted);


            probe.Post(1);

            Assert.True(waitingTask.IsCompleted);
        }

        [Fact]
        public void TimestampsAreDerivedFromMessageBufferWhenConverterIsUsed()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, string>("probe", converter: i => i.ToString(), messageBufferSize: 4);
            probe.Post(1);
            probe.Post(2);

            long messagePos = 0;
            var messages = probe.GetBufferedMessages(ref messagePos);
            long timestampPos = 0;
            var timestamps = probe.GetBufferedTimestamps(ref timestampPos);

            Assert.Equal(new[] { "1", "2" }, messages.Select(m => m.message).ToArray());
            Assert.Equal(messages.Select(m => m.timestamp).ToArray(), timestamps);
            Assert.Equal(messagePos, timestampPos);
        }

        [Fact]
        public async Task ProbeWithoutBuffersCountsAndSignalsWaiters()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, int>("probe", filter: i => i > 0);
            long pos = 5;
            Assert.Empty(probe.GetBufferedMessages(ref pos));
            Assert.Equal(0, pos);
            pos = 5;
            Assert.Empty(probe.GetBufferedTimestamps(ref pos));
            Assert.Equal(0, pos);
            pos = 5;
            Assert.Empty(probe.GetBufferedTimeSlices(ref pos));
            Assert.Equal(0, pos);

            var waitingTask = probe.WaitHandle.WaitingTask;
            Assert.False(waitingTask.IsCompleted);
            int rejected = -1;
            probe.Post(in rejected);
            Assert.False(waitingTask.IsCompleted);

            int accepted = 1;
            probe.Post(in accepted);
            await probe.PostAsync(2);
            await probe.PostAsync("other type");

            Assert.True(waitingTask.IsCompleted);
            Assert.Equal(2, probe.Counter);
        }

        [Fact]
        public void PostByRefUpdatesTimeSlices()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var probe = new StatisticsMessageProbe<int, int>("probe", timeSliceSize: TimeSpan.FromMilliseconds(10), maxTimeSlices: 5);
            int message = 1;
            probe.Post(in message);
            AppTime.Wait(TimeSpan.FromMilliseconds(20));
            probe.Post(in message);
            probe.Post(in message);

            long pos = 0;
            var slices = probe.GetBufferedTimeSlices(ref pos);
            Assert.NotEmpty(slices);
            Assert.Equal(1, slices[0].counter);
            Assert.Equal(3, slices.Sum(s => s.counter) + probe.CurrentTimeSlize.counter);
            Assert.Equal(3, probe.Counter);
        }
    }
}
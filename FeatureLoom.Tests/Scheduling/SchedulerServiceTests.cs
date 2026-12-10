using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Scheduling
{
    public class SchedulerServiceTests
    {
        private class CountingSchedule : ISchedule
        {
            public int triggerCount;
            public readonly ManualResetEventSlim triggered = new ManualResetEventSlim();

            public string Name => "CountingSchedule";

            public ScheduleStatus Trigger(DateTime now)
            {
                Interlocked.Increment(ref triggerCount);
                triggered.Set();
                return ScheduleStatus.WaitFor(1.Milliseconds());
            }
        }

        [Fact]
        public void AddedScheduleIsTriggered()
        {
            var scheduler = new SchedulerService();
            var schedule = new CountingSchedule();
            scheduler.AddSchedule(schedule);
            Assert.True(schedule.triggered.Wait(5.Seconds()));
            scheduler.ClearAllSchedulesAndStop().Wait();
        }

        [Fact]
        public async Task ScheduleAddedAfterClearAllSchedulesAndStop_IsTriggered_AndClearedScheduleIsNot()
        {
            var scheduler = new SchedulerService();
            var clearedSchedule = new CountingSchedule();
            scheduler.AddSchedule(clearedSchedule);
            Assert.True(clearedSchedule.triggered.Wait(5.Seconds()));

            Assert.True(scheduler.ClearAllSchedulesAndStop().Wait(5.Seconds()));
            int countAfterStop = Volatile.Read(ref clearedSchedule.triggerCount);

            var newSchedule = new CountingSchedule();
            scheduler.AddSchedule(newSchedule);
            Assert.True(newSchedule.triggered.Wait(5.Seconds()));

            await Task.Delay(50);
            Assert.Equal(countAfterStop, Volatile.Read(ref clearedSchedule.triggerCount));

            await scheduler.ClearAllSchedulesAndStop();
            GC.KeepAlive(clearedSchedule);
            GC.KeepAlive(newSchedule);
        }

        [Fact]
        public void ClearAllSchedulesAndStop_CompletesWhenCalledFromTrigger()
        {
            var scheduler = new SchedulerService();
            Task stopTask = null;
            var stopped = new ManualResetEventSlim();
            var schedule = new ActionSchedule("stopper", now =>
            {
                stopTask = scheduler.ClearAllSchedulesAndStop();
                stopped.Set();
                return ScheduleStatus.Terminated;
            });
            scheduler.AddSchedule(schedule);
            Assert.True(stopped.Wait(5.Seconds()));
            Assert.True(stopTask.Wait(5.Seconds()));
            GC.KeepAlive(schedule);
        }
    }
}

using FeatureLoom.Helpers;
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

        [Fact]
        public async Task ThrowingSchedule_IsTerminatedAndLogged_OtherSchedulesKeepRunning()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var scheduler = new SchedulerService();
            int throwCount = 0;
            var throwing = new ActionSchedule("throwing", now =>
            {
                Interlocked.Increment(ref throwCount);
                throw new InvalidOperationException("trigger failed");
            });
            scheduler.AddSchedule(throwing);
            await AppTime.WaitAsync(50.Milliseconds());

            var counting = new CountingSchedule();
            scheduler.AddSchedule(counting);
            Assert.True(counting.triggered.Wait(5.Seconds()));

            Assert.Equal(1, Volatile.Read(ref throwCount));
            Assert.True(TestHelper.HasAnyLogError());

            await scheduler.ClearAllSchedulesAndStop();
            GC.KeepAlive(throwing);
            GC.KeepAlive(counting);
        }

        [Fact]
        public void ManyInterruptsAndAdds_NewSchedulesAreAlwaysTriggeredPromptly()
        {
            var scheduler = new SchedulerService();
            var longWaiting = new ActionSchedule("longWaiting", now => ScheduleStatus.WaitFor(1.Hours()));
            scheduler.AddSchedule(longWaiting);

            for (int i = 0; i < 200; i++)
            {
                scheduler.InterruptWaiting();
                var schedule = new CountingSchedule();
                scheduler.AddSchedule(schedule);
                scheduler.InterruptWaiting();
                Assert.True(schedule.triggered.Wait(5.Seconds()), $"Schedule {i} was not triggered.");
                GC.KeepAlive(schedule);
            }

            scheduler.ClearAllSchedulesAndStop().Wait(5.Seconds());
            GC.KeepAlive(longWaiting);
        }

        [Fact]
        public void ScheduleStatus_MaxDelayBelowMinDelay_NeverStartsBeforeMinDelay()
        {
            var before = AppTime.Now;
            var status = new ScheduleStatus(100.Milliseconds(), 10.Milliseconds());

            Assert.True(status.ExecutionTimeFrame.utcStartTime >= before + 100.Milliseconds());
            Assert.Equal(TimeSpan.Zero, status.ExecutionTimeFrame.Duration);
        }

        [Fact]
        public void ScheduleStatus_FactoriesDefineTheExecutionTimeFrame()
        {
            var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            Assert.True(ScheduleStatus.Terminated.IsTerminated);
            Assert.True(default(ScheduleStatus).IsTerminated);

            var until = ScheduleStatus.WaitUntil(t);
            Assert.False(until.IsTerminated);
            Assert.Equal(t, until.ExecutionTimeFrame.utcStartTime);
            Assert.Equal(15.Milliseconds(), until.ExecutionTimeFrame.Duration);

            var exactlyUntil = ScheduleStatus.WaitExactlyUntil(t);
            Assert.Equal(t, exactlyUntil.ExecutionTimeFrame.utcStartTime);
            Assert.Equal(TimeSpan.Zero, exactlyUntil.ExecutionTimeFrame.Duration);

            var before = AppTime.Now;
            var waitFor = ScheduleStatus.WaitFor(1.Seconds());
            var exactlyFor = ScheduleStatus.WaitExactlyFor(1.Seconds());
            var tolerance = AppTime.CoarsePrecision + 16.Milliseconds();
            Assert.InRange(waitFor.ExecutionTimeFrame.utcStartTime, before + 1.Seconds() - tolerance, AppTime.Now + 1.Seconds() + tolerance);
            Assert.Equal(15.Milliseconds(), waitFor.ExecutionTimeFrame.Duration);
            Assert.Equal(TimeSpan.Zero, exactlyFor.ExecutionTimeFrame.Duration);

            ScheduleStatus fromFrame = new TimeFrame(t, 1.Seconds());
            Assert.Equal(t + 1.Seconds(), fromFrame.ExecutionTimeFrame.utcEndTime);

            var between = new ScheduleStatus(t + 1.Seconds(), t);
            Assert.Equal(t, between.ExecutionTimeFrame.utcStartTime);
        }
    }
}

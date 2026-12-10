using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Scheduling
{

    /// <summary>
    /// Calls the Trigger() method of all registered ISchedule objects in a loop.
    /// After each ISchedule was triggered the scheduler waits for some time. 
    /// The waiting time will most likely not exceed any of the maxDelay values returned by the trigger() calls,
    /// but the time may be a lot shorter.
    /// The Scheduler's loop runs in an own thread which is used to trigger all ISchedule objects. 
    /// </summary>
    public class SchedulerService
    {
        private MicroLock myLock = new MicroLock();
        private List<ISchedule> newSchedules = new List<ISchedule>();
        private bool newScheduleAvailable = false;

        // The currently registered scheduler thread. A scheduler thread ends as soon as it is not the registered one anymore.
        // Each scheduler thread uses its own lists of active schedules, so an ending thread can never interfere with a newly started one.
        private Thread schedulerThread = null;
        private ManualResetEventSlim mre = new ManualResetEventSlim(true);
        private CancellationTokenSource cts = new CancellationTokenSource();

        private TimeSpan minimumDelay = 0.01.Milliseconds();
        private TimeSpan maximumDelay = 60.Seconds();

        // If true, schedules are held strongly until they return Terminated. Only for internal owners
        // (e.g. FeatureLock) whose schedules must not be collected while waiters depend on them.
        private readonly bool keepSchedulesAlive;

        public SchedulerService() : this(false) { }

        internal SchedulerService(bool keepSchedulesAlive)
        {
            this.keepSchedulesAlive = keepSchedulesAlive;
        }

        public void AddSchedule(ISchedule schedule)
        {
            using (myLock.Lock())
            {
                newScheduleAvailable = true;
                newSchedules.Add(schedule);
                if (schedulerThread == null)
                {
                    mre.Set();
                    var thread = new Thread(RunScheduling);
                    thread.Name = "Scheduler";
                    thread.IsBackground = true;
                    thread.Priority = ThreadPriority.Highest;
                    Volatile.Write(ref schedulerThread, thread);
                    thread.Start();
                }
                else
                {
                    cts.Cancel();
                    mre.Set();
                }
            }
        }

        private void RunScheduling()
        {
            var currentThread = Thread.CurrentThread;
            var activeSchedules = new List<ScheduleContainer>();
            var triggeredSchedules = new List<ScheduleContainer>();

            while (Volatile.Read(ref schedulerThread) == currentThread)
            {                                
                DateTime triggerStart = AppTime.Now;

                CheckForNewSchedules(currentThread, activeSchedules);
                TimeFrame triggerTimeFrame = TriggerActiveSchedules(activeSchedules, triggeredSchedules, triggerStart);
                SwapHelper.Swap(ref activeSchedules, ref triggeredSchedules);
                triggeredSchedules.Clear();

                if (cts.IsCancellationRequested && !newScheduleAvailable) cts = new CancellationTokenSource();
                if (activeSchedules.Count > 0)
                {
                    DateTime triggerEnd = AppTime.Now;
                    TimeSpan minDelay = triggerTimeFrame.TimeUntilStart(triggerEnd);
                    TimeSpan maxDelay = triggerTimeFrame.Remaining(triggerEnd);
                    AppTime.Wait(minDelay, maxDelay, cts.Token);
                }
                else
                {
                    WaitForSchedulesOrStop(currentThread);
                }
            }
        }

        public void InterruptWaiting()
        {
            cts.Cancel();
        }

        public Task ClearAllSchedulesAndStop()
        {
            Thread thread;
            using (myLock.Lock())
            {
                thread = schedulerThread;
                Volatile.Write(ref schedulerThread, null);
                newSchedules.Clear();
                newScheduleAvailable = false;
                cts.Cancel();
                mre.Set();
            }
            // Joining must not happen under the lock, because the scheduler thread may need it to finish. 
            if (thread == null || thread == Thread.CurrentThread) return Task.CompletedTask;
            return Task.Run(() => thread.Join());
        }


        private TimeFrame TriggerActiveSchedules(List<ScheduleContainer> activeSchedules, List<ScheduleContainer> triggeredSchedules, DateTime now)
        {
            TimeFrame triggerTimeFrame = new TimeFrame(now + maximumDelay, now + maximumDelay);
            foreach (var schedule in activeSchedules)
            {
                if (!schedule.TryGetSchedule(out var sv)) continue;

                if (schedule.scheduleStatus.ExecutionTimeFrame.Started(now))
                {
                    schedule.scheduleStatus = sv.Trigger(now);                     
                    if (schedule.scheduleStatus.IsTerminated) continue;
                }

                triggeredSchedules.Add(schedule);
                triggerTimeFrame = new TimeFrame(triggerTimeFrame.utcStartTime.TheEarlierOne(schedule.scheduleStatus.ExecutionTimeFrame.utcStartTime), 
                                                 triggerTimeFrame.utcEndTime.TheEarlierOne(schedule.scheduleStatus.ExecutionTimeFrame.utcEndTime));
            }
            triggerTimeFrame = new TimeFrame(triggerTimeFrame.utcStartTime.TheLaterOne(now + minimumDelay), triggerTimeFrame.utcEndTime);
            return triggerTimeFrame;
        }

        private void CheckForNewSchedules(Thread currentThread, List<ScheduleContainer> activeSchedules)
        {
            if (newScheduleAvailable)
            {
                using (myLock.Lock())
                {
                    // An ending scheduler thread must not take the new schedules away from its successor
                    if (schedulerThread != currentThread) return;

                    foreach (var newSchedule in newSchedules)
                    {
                        if (!activeSchedules.Any(weak => weak.TryGetSchedule(out var schedule) && schedule == newSchedule))
                        {
                            activeSchedules.Add(new ScheduleContainer(newSchedule, keepSchedulesAlive));
                        }
                    }
                    newSchedules.Clear();
                    newScheduleAvailable = false;
                }
            }
        }

        // Only called when the current thread has no active schedules.
        private void WaitForSchedulesOrStop(Thread currentThread)
        {
            var lockHandle = myLock.Lock();
            if (schedulerThread == currentThread && newSchedules.Count == 0)
            {
                mre.Reset();
                lockHandle.Exit();
                bool wokeUp = mre.Wait(10.Seconds());
                if (!wokeUp)
                {
                    using (myLock.Lock())
                    {
                        // Unregistering under the lock ends this thread, and a following AddSchedule will start a new one.
                        if (schedulerThread == currentThread && newSchedules.Count == 0) Volatile.Write(ref schedulerThread, null);
                    }
                }
            }
            else lockHandle.Exit();
        }

        private class ScheduleContainer
        {
            WeakReference<ISchedule> scheduleRef;
            ISchedule strongRef;
            string name;
            public ScheduleStatus scheduleStatus;
            public string Name => name;


            public ScheduleContainer(ISchedule schedule, bool keepAlive)
            {
                if (keepAlive) this.strongRef = schedule;
                else this.scheduleRef = new WeakReference<ISchedule>(schedule);
                this.name = schedule.Name;
            }            

            public bool TryGetSchedule(out ISchedule schedule)
            {
                if (strongRef != null)
                {
                    schedule = strongRef;
                    return true;
                }
                if (scheduleRef.TryGetTarget(out schedule))
                {
                    this.name = schedule.Name;
                    return true;
                }
                return false;
            }

        }


    }
}
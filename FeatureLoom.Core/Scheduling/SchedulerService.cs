using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Logging;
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
    /// Triggers registered <see cref="ISchedule"/> objects on one dedicated background thread, each time its
    /// <see cref="ScheduleStatus.ExecutionTimeFrame"/> has started.
    /// </summary>
    /// <remarks>
    /// After each round the scheduler waits until the earliest start of all execution time frames, but not beyond their earliest end
    /// (see <see cref="AppTime.Wait(TimeSpan, TimeSpan, CancellationToken)"/>). New schedules are triggered immediately.
    /// <para>The scheduler holds schedules only weakly: a schedule that is no longer referenced elsewhere is dropped when it is garbage collected.
    /// A schedule ends when its trigger returns <see cref="ScheduleStatus.Terminated"/> or throws (the exception is logged).</para>
    /// <para>All triggers run on the scheduler thread (high priority), so they must be short and must not block.
    /// The thread ends after 10 seconds without schedules and is restarted by the next <see cref="AddSchedule(ISchedule)"/>.</para>
    /// <para>The shared instance is <c>Service&lt;SchedulerService&gt;.Instance</c>; see also <see cref="SchedulingExtensions"/>.</para>
    /// </remarks>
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

        /// <summary>Creates a scheduler. Its thread starts with the first added schedule.</summary>
        public SchedulerService() : this(false) { }

        internal SchedulerService(bool keepSchedulesAlive)
        {
            this.keepSchedulesAlive = keepSchedulesAlive;
        }

        /// <summary>Adds a schedule (held weakly) and wakes the scheduler, so the schedule is triggered immediately. Adding the same schedule again has no effect.</summary>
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
                    Volatile.Read(ref cts).Cancel();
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
                // Replace a cancelled token before the schedules are checked: an interruption that cancelled the old token
                // happened before the checks below and is seen by them, a later one cancels the new token and ends the wait.
                // (Replacing it after the checks could lose such an interruption and delay due schedules up to the maximum delay.)
                if (Volatile.Read(ref cts).IsCancellationRequested) Interlocked.Exchange(ref cts, new CancellationTokenSource());

                DateTime triggerStart = AppTime.Now;

                CheckForNewSchedules(currentThread, activeSchedules);
                TimeFrame triggerTimeFrame = TriggerActiveSchedules(activeSchedules, triggeredSchedules, triggerStart);
                SwapHelper.Swap(ref activeSchedules, ref triggeredSchedules);
                triggeredSchedules.Clear();

                if (activeSchedules.Count > 0)
                {
                    DateTime triggerEnd = AppTime.Now;
                    TimeSpan minDelay = triggerTimeFrame.TimeUntilStart(triggerEnd);
                    TimeSpan maxDelay = triggerTimeFrame.Remaining(triggerEnd);
                    AppTime.Wait(minDelay, maxDelay, Volatile.Read(ref cts).Token);
                }
                else
                {
                    WaitForSchedulesOrStop(currentThread);
                }
            }
        }

        /// <summary>Ends the current wait of the scheduler, so all schedules are checked again, e.g. after a state change that may have made a schedule due earlier.</summary>
        public void InterruptWaiting()
        {
            Volatile.Read(ref cts).Cancel();
        }

        /// <summary>Removes all schedules and stops the scheduler thread. Adding a schedule afterwards starts a new thread.</summary>
        /// <returns>A task that completes when the scheduler thread has ended (completed immediately if called from a trigger).</returns>
        public Task ClearAllSchedulesAndStop()
        {
            Thread thread;
            using (myLock.Lock())
            {
                thread = schedulerThread;
                Volatile.Write(ref schedulerThread, null);
                newSchedules.Clear();
                newScheduleAvailable = false;
                Volatile.Read(ref cts).Cancel();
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
                    try
                    {
                        schedule.scheduleStatus = sv.Trigger(now);
                    }
                    catch (Exception e)
                    {
                        // An unhandled exception would end the scheduler thread and the process, so only the failing schedule is ended.
                        OptLog.ERROR()?.Build($"Schedule '{schedule.Name}' failed and was terminated.", e);
                        continue;
                    }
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
using FeatureLoom.Time;
using System;

namespace FeatureLoom.Scheduling
{
    /// <summary>
    /// A job that is triggered by a <see cref="SchedulerService"/>. Each trigger returns when the schedule wants to be triggered next.
    /// </summary>
    public interface ISchedule
    {
        /// <summary>Executes the scheduled work. Called on the scheduler thread, so it must be short and must not block.</summary>
        /// <param name="now">The current UTC time (one sample for all schedules of a scheduler round).</param>
        /// <returns>The time frame of the next trigger, or <see cref="ScheduleStatus.Terminated"/> to end the schedule.</returns>
        ScheduleStatus Trigger(DateTime now);

        /// <summary>A name for diagnostics, e.g. in log messages.</summary>
        string Name { get; }
    }
}
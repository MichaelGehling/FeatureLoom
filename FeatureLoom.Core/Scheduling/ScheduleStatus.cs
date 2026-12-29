using FeatureLoom.Extensions;
using FeatureLoom.Time;
using System;

namespace FeatureLoom.Scheduling
{
    /// <summary>
    /// The result of <see cref="ISchedule.Trigger(DateTime)"/>: either <see cref="Terminated"/> (the schedule ends) or the time frame
    /// in which the schedule wants to be triggered next.
    /// </summary>
    /// <remarks>
    /// The scheduler triggers the schedule as soon as possible after the start of the frame and tries not to exceed its end.
    /// A frame with zero duration (the "Exactly" variants) requests a precise trigger time, which costs CPU time for spinning.
    /// The default value equals <see cref="Terminated"/>.
    /// </remarks>
    public readonly struct ScheduleStatus
    {
        /// <summary>Ends the schedule.</summary>
        public static readonly ScheduleStatus Terminated = new ScheduleStatus();
        
        private readonly TimeFrame timeFrame;

        /// <summary>Requests the next trigger within <paramref name="timeFrame"/>. An invalid time frame terminates the schedule.</summary>
        public ScheduleStatus(TimeFrame timeFrame)
        {
            this.timeFrame = timeFrame;
        }

        /// <summary>Requests the next trigger between <paramref name="minDelay"/> and <paramref name="maxDelay"/> from now.
        /// A <paramref name="maxDelay"/> below <paramref name="minDelay"/> is treated as <paramref name="minDelay"/>.</summary>
        public ScheduleStatus(TimeSpan minDelay, TimeSpan maxDelay)
        {
            // A negative duration would move the start before minDelay.
            this.timeFrame = new TimeFrame(minDelay, maxDelay > minDelay ? maxDelay - minDelay : TimeSpan.Zero);
        }

        /// <summary>Requests the next trigger between the two times (UTC); the earlier one is used as the start.</summary>
        public ScheduleStatus(DateTime earliestTriggerTime, DateTime latestTriggerTime)
        {
            this.timeFrame = new TimeFrame(earliestTriggerTime, latestTriggerTime);
        }

        /// <summary>True if the schedule ends.</summary>
        public bool IsTerminated => timeFrame.IsInvalid;

        /// <summary>The time frame for the next trigger (invalid if terminated).</summary>
        public TimeFrame ExecutionTimeFrame => timeFrame;

        /// <summary>Converts a time frame into a status that requests the next trigger within it.</summary>
        public static implicit operator ScheduleStatus(TimeFrame timeFrame) => new ScheduleStatus(timeFrame);

        /// <summary>Requests the next trigger after <paramref name="minDelay"/> with a tolerance of 15 ms (allows sleeping instead of spinning).</summary>
        public static ScheduleStatus WaitFor(TimeSpan minDelay) => new ScheduleStatus(minDelay, minDelay + 15.Milliseconds());

        /// <summary>Requests the next trigger exactly after <paramref name="minDelay"/> (costs CPU time for spinning).</summary>
        public static ScheduleStatus WaitExactlyFor(TimeSpan minDelay) => new ScheduleStatus(minDelay, minDelay);

        /// <summary>Requests the next trigger at <paramref name="minDate"/> (UTC) with a tolerance of 15 ms.</summary>
        public static ScheduleStatus WaitUntil(DateTime minDate) => new ScheduleStatus(minDate, minDate + 15.Milliseconds());

        /// <summary>Requests the next trigger exactly at <paramref name="minDate"/> (UTC; costs CPU time for spinning).</summary>
        public static ScheduleStatus WaitExactlyUntil(DateTime minDate) => new ScheduleStatus(minDate, minDate);
    }
}
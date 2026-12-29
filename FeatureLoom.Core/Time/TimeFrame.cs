using FeatureLoom.Extensions;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Time
{
    /// <summary>
    /// A UTC time interval [start, end) with helpers to check and wait for its start and end, e.g. for timeouts and deadlines.
    /// </summary>
    /// <remarks>
    /// The default value (<see cref="Invalid"/>) marks "no time frame". Constructors with a negative duration create a frame that ends at the given time.
    /// Results are clamped to the <see cref="DateTime"/> range instead of overflowing.
    /// <para>The overloads without a time argument read the clock: frames of at least one second use <see cref="AppTime.CoarseNow"/>,
    /// shorter ones <see cref="AppTime.Now"/>. Pass a time sample explicitly to check several conditions against the same time.</para>
    /// </remarks>
    public struct TimeFrame
    {
        /// <summary>The start of the frame (UTC, inclusive).</summary>
        public readonly DateTime utcStartTime;
        /// <summary>The end of the frame (UTC, exclusive).</summary>
        public readonly DateTime utcEndTime;
        private DateTime lastTimeSample;

        /// <summary>The invalid time frame (default value).</summary>
        public static TimeFrame Invalid => new TimeFrame();

        /// <summary>The last time read from the clock by this instance, or the current time if none was read yet.</summary>
        public DateTime LastTimeSample => lastTimeSample == default ? GetTime() : lastTimeSample;

        private DateTime GetTime()
        {
            lastTimeSample = Duration >= 1.Seconds() ? AppTime.CoarseNow : AppTime.Now;
            return lastTimeSample;
        }

        private DateTime GetTime(TimeSpan duration)
        {
            lastTimeSample = duration >= 1.Seconds() ? AppTime.CoarseNow : AppTime.Now;
            return lastTimeSample;
        }

        /// <summary>A frame that starts now and lasts <paramref name="duration"/> (or ends now if <paramref name="duration"/> is negative).</summary>
        public TimeFrame(TimeSpan duration)
        {
            this.utcStartTime = default;
            this.utcEndTime = default;
            lastTimeSample = default;

            if (duration >= TimeSpan.Zero)
            {
                this.utcStartTime = GetTime(duration);
                this.utcEndTime = AddClamped(utcStartTime, duration);
            }
            else
            {
                this.utcEndTime = GetTime(duration);
                this.utcStartTime = AddClamped(utcEndTime, duration);
            }
        }

        /// <summary>A frame between two times (converted to UTC); the earlier one becomes the start.</summary>
        public TimeFrame(DateTime startTime, DateTime endTime)
        {
            this.utcStartTime = default;
            this.utcEndTime = default;
            lastTimeSample = default;

            startTime = startTime.ToUniversalTime();
            endTime = endTime.ToUniversalTime();            
            this.utcStartTime = endTime > startTime ? startTime : endTime;
            this.utcEndTime = endTime > startTime ? endTime : startTime;
        }

        /// <summary>A frame that starts at <paramref name="startTime"/> (converted to UTC) and lasts <paramref name="duration"/> (or ends there if <paramref name="duration"/> is negative).</summary>
        public TimeFrame(DateTime startTime, TimeSpan duration)
        {
            this.utcStartTime = default;
            this.utcEndTime = default;
            lastTimeSample = default;

            if (duration >= TimeSpan.Zero)
            {
                this.utcStartTime = startTime.ToUniversalTime();
                this.utcEndTime = AddClamped(utcStartTime, duration);
            }
            else
            {
                this.utcEndTime = startTime.ToUniversalTime();
                this.utcStartTime = AddClamped(utcEndTime, duration);
            }
        }

        /// <summary>A frame that starts after <paramref name="delay"/> from now and lasts <paramref name="duration"/> (or ends then if <paramref name="duration"/> is negative).</summary>
        public TimeFrame(TimeSpan delay, TimeSpan duration)
        {
            this.utcStartTime = default;
            this.utcEndTime = default;
            lastTimeSample = default;

            if (duration >= TimeSpan.Zero)
            {
                this.utcStartTime = AddClamped(GetTime(duration), delay);
                this.utcEndTime = AddClamped(utcStartTime, duration);
            }
            else
            {
                this.utcEndTime = AddClamped(GetTime(duration), delay);
                this.utcStartTime = AddClamped(utcEndTime, duration);
            }
        }

        // Adds without overflowing. The lower bound is one tick above DateTime.MinValue, because default marks an invalid time frame.
        private static DateTime AddClamped(DateTime time, TimeSpan offset)
        {
            long maxOffset = DateTime.MaxValue.Ticks - time.Ticks;
            long minOffset = DateTime.MinValue.Ticks + 1 - time.Ticks;
            long ticks = offset.Ticks;
            if (ticks > maxOffset) ticks = maxOffset;
            else if (ticks < minOffset) ticks = minOffset;
            return new DateTime(time.Ticks + ticks, time.Kind);
        }

        /// <summary>True for the default value (no start or no end).</summary>
        public bool IsInvalid => utcStartTime == default || utcEndTime == default;
        /// <summary>True if start and end are set.</summary>
        public bool IsValid => !IsInvalid;

        /// <summary>True if the end is reached now.</summary>
        public bool Elapsed() => Elapsed(GetTime());

        /// <summary>True if the end is reached at <paramref name="now"/>.</summary>
        public bool Elapsed(DateTime now) => now >= utcEndTime;

        /// <summary>True if the start is reached now.</summary>
        public bool Started() => Started(GetTime());

        /// <summary>True if the start is reached at <paramref name="now"/>.</summary>
        public bool Started(DateTime now) => now >= utcStartTime;

        /// <summary>The time until the end (negative if elapsed; zero for an invalid frame).</summary>
        public TimeSpan Remaining() => Remaining(GetTime());

        /// <summary>The time from <paramref name="now"/> until the end (negative if elapsed; zero for an invalid frame).</summary>
        public TimeSpan Remaining(DateTime now) => IsInvalid ? TimeSpan.Zero : utcEndTime - now;

        /// <summary>The time until the start (negative if started; zero for an invalid frame).</summary>
        public TimeSpan TimeUntilStart() => TimeUntilStart(GetTime());

        /// <summary>The time from <paramref name="now"/> until the start (negative if started; zero for an invalid frame).</summary>
        public TimeSpan TimeUntilStart(DateTime now) => IsInvalid ? TimeSpan.Zero : utcStartTime - now;

        /// <summary>The time since the start (negative if not started; zero for an invalid frame).</summary>
        public TimeSpan TimeSinceStart() => TimeSinceStart(GetTime());

        /// <summary>The time from the start until <paramref name="now"/> (negative if not started; zero for an invalid frame).</summary>
        public TimeSpan TimeSinceStart(DateTime now) => IsInvalid ? TimeSpan.Zero : now - utcStartTime;

        /// <summary>The length of the frame.</summary>
        public TimeSpan Duration => IsZero ? TimeSpan.Zero : utcEndTime - utcStartTime;
        /// <summary>True if start and end are equal (also for the invalid frame).</summary>
        public bool IsZero => utcEndTime == utcStartTime;

        /// <summary>True if this frame lies completely within <paramref name="otherTimeFrame"/>.</summary>
        public bool IsWithin(TimeFrame otherTimeFrame) => IsInvalid ? false : utcStartTime >= otherTimeFrame.utcStartTime && utcEndTime <= otherTimeFrame.utcEndTime;

        /// <summary>True if <paramref name="otherTimeFrame"/> lies completely within this frame.</summary>
        public bool Contains(TimeFrame otherTimeFrame) => IsInvalid ? false : utcStartTime <= otherTimeFrame.utcStartTime && utcEndTime >= otherTimeFrame.utcEndTime;

        /// <summary>True if the frames share any time. Frames that only touch (one ends where the other starts) don't overlap.</summary>
        public bool Overlaps(TimeFrame otherTimeFrame) => IsInvalid ? false :
            (utcStartTime >= otherTimeFrame.utcStartTime && utcStartTime < otherTimeFrame.utcEndTime) ||
            (utcEndTime <= otherTimeFrame.utcEndTime && utcEndTime > otherTimeFrame.utcStartTime) ||
            (utcStartTime < otherTimeFrame.utcStartTime && utcEndTime > otherTimeFrame.utcEndTime);

        /// <summary>Waits asynchronously until the start. <paramref name="precisely"/> spins for short remaining times (costs CPU time).</summary>
        public Task WaitForStartAsync(bool precisely = false)
        {
            var waitTime = TimeUntilStart().ClampLow(TimeSpan.Zero);
            if (precisely) return AppTime.WaitPreciselyAsync(waitTime);
            else return AppTime.WaitAsync(waitTime);
        }

        /// <summary>Waits asynchronously until the start, measured from <paramref name="now"/>.</summary>
        public Task WaitForStartAsync(DateTime now, bool precisely = false)
        {
            var waitTime = TimeUntilStart(now).ClampLow(TimeSpan.Zero);
            if (precisely) return AppTime.WaitPreciselyAsync(waitTime);
            else return AppTime.WaitAsync(waitTime);
        }

        /// <summary>Waits asynchronously until the end. <paramref name="precisely"/> spins for short remaining times (costs CPU time).</summary>
        public Task WaitForEndAsync(bool precisely = false)
        {
            var waitTime = Remaining().ClampLow(TimeSpan.Zero);
            if (precisely) return AppTime.WaitPreciselyAsync(waitTime);
            else return AppTime.WaitAsync(waitTime);
        }

    /// <summary>Waits asynchronously until the end, measured from <paramref name="now"/>.</summary>
    public Task WaitForEndAsync(DateTime now, bool precisely = false)
        {
            var waitTime = Remaining(now).ClampLow(TimeSpan.Zero);
            if (precisely) return AppTime.WaitPreciselyAsync(waitTime);
            else return AppTime.WaitAsync(waitTime);
        }

        /// <summary>Blocks until the start. <paramref name="precisely"/> spins for short remaining times (costs CPU time).</summary>
        public void WaitForStart(bool precisely = false)
        {
            var waitTime = TimeUntilStart().ClampLow(TimeSpan.Zero);
            if (precisely) AppTime.WaitPrecisely(waitTime);
            else AppTime.Wait(waitTime);
        }
        
        /// <summary>Blocks until the start, measured from <paramref name="now"/>.</summary>
        public void WaitForStart(DateTime now, bool precisely = false)
        {
            var waitTime = TimeUntilStart(now).ClampLow(TimeSpan.Zero);
            if (precisely) AppTime.WaitPrecisely(waitTime);
            else AppTime.Wait(waitTime);
        }

        /// <summary>Blocks until the end. <paramref name="precisely"/> spins for short remaining times (costs CPU time).</summary>
        public void WaitForEnd(bool precisely = false)
        {
            var waitTime = Remaining().ClampLow(TimeSpan.Zero);
            if (precisely) AppTime.WaitPrecisely(waitTime);
            else AppTime.Wait(waitTime);
        }

        /// <summary>Blocks until the end, measured from <paramref name="now"/>.</summary>
        public void WaitForEnd(DateTime now, bool precisely = false)
        {
            var waitTime = Remaining(now).ClampLow(TimeSpan.Zero);
            if (precisely) AppTime.WaitPrecisely(waitTime);
            else AppTime.Wait(waitTime);
        }
    }
}
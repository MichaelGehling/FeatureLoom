using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Time
{
    /// <summary>
    /// Fluent time literals (e.g. <c>5.Seconds()</c>, <c>1.5.Hours()</c>), <see cref="TimeSpan"/> arithmetic and wait helpers.
    /// </summary>
    /// <remarks>
    /// The literals don't check for overflow. Fractional values are truncated to whole ticks.
    /// </remarks>
    public static class TimeSpanExtensions
    {
        /// <summary>A time span of <paramref name="years"/> years of 365 days (no leap years).</summary>
        public static TimeSpan Years(this int years)
        {
            return TimeSpan.FromTicks((long)years * 10_000 * 1000 * 60 * 60 * 24 * 365);
        }

        /// <summary>A time span of <paramref name="years"/> years of 365 days (no leap years).</summary>
        public static TimeSpan Years(this long years)
        {
            return TimeSpan.FromTicks(years * 10_000 * 1000 * 60 * 60 * 24 * 365);
        }

        /// <summary>A time span of <paramref name="years"/> years of 365 days (no leap years).</summary>
        public static TimeSpan Years(this double years)
        {
            return TimeSpan.FromTicks((long)(years * 10_000 * 1000 * 60 * 60 * 24 * 365));
        }

        /// <summary>A time span of <paramref name="days"/> days.</summary>
        public static TimeSpan Days(this int days)
        {
            return TimeSpan.FromTicks((long)days * 10_000 * 1000 * 60 * 60 * 24);
        }

        /// <summary>A time span of <paramref name="days"/> days.</summary>
        public static TimeSpan Days(this long days)
        {
            return TimeSpan.FromTicks(days * 10_000 * 1000 * 60 * 60 * 24);
        }

        /// <summary>A time span of <paramref name="days"/> days.</summary>
        public static TimeSpan Days(this double days)
        {
            return TimeSpan.FromTicks((long)(days * 10_000 * 1000 * 60 * 60 * 24));
        }

        /// <summary>A time span of <paramref name="hours"/> hours.</summary>
        public static TimeSpan Hours(this int hours)
        {            
            return TimeSpan.FromTicks((long)hours * 10_000 * 1000 * 60 * 60);
        }

        /// <summary>A time span of <paramref name="hours"/> hours.</summary>
        public static TimeSpan Hours(this long hours)
        {
            return TimeSpan.FromTicks(hours * 10_000 * 1000 * 60 * 60);
        }

        /// <summary>A time span of <paramref name="minutes"/> minutes.</summary>
        public static TimeSpan Minutes(this int minutes)
        {            
            return TimeSpan.FromTicks((long)minutes * 10_000 * 1000 * 60);
        }

        /// <summary>A time span of <paramref name="minutes"/> minutes.</summary>
        public static TimeSpan Minutes(this long minutes)
        {
            return TimeSpan.FromTicks(minutes * 10_000 * 1000 * 60);
        }

        /// <summary>A time span of <paramref name="seconds"/> seconds.</summary>
        public static TimeSpan Seconds(this int seconds)
        {            
            return TimeSpan.FromTicks((long)seconds * 10_000 * 1000);
        }

        /// <summary>A time span of <paramref name="seconds"/> seconds.</summary>
        public static TimeSpan Seconds(this long seconds)
        {
            return TimeSpan.FromTicks(seconds * 10_000 * 1000);
        }

        /// <summary>A time span of <paramref name="milliseconds"/> milliseconds.</summary>
        public static TimeSpan Milliseconds(this int milliseconds)
        {
            return TimeSpan.FromTicks((long)milliseconds * 10_000);
        }

        /// <summary>A time span of <paramref name="milliseconds"/> milliseconds.</summary>
        public static TimeSpan Milliseconds(this long milliseconds)
        {
            return TimeSpan.FromTicks(milliseconds * 10_000);
        }

        /// <summary>A time span of <paramref name="ticks"/> ticks (100 ns each).</summary>
        public static TimeSpan Ticks(this long ticks)
        {
            return TimeSpan.FromTicks(ticks);
        }

        /// <summary>A time span of <paramref name="hours"/> hours.</summary>
        public static TimeSpan Hours(this double hours)
        {
            return TimeSpan.FromTicks((long)(hours * 10_000 * 1000 * 60 * 60));
        }

        /// <summary>A time span of <paramref name="minutes"/> minutes.</summary>
        public static TimeSpan Minutes(this double minutes)
        {
            return TimeSpan.FromTicks((long)(minutes * 10_000 * 1000 * 60));
        }

        /// <summary>A time span of <paramref name="seconds"/> seconds.</summary>
        public static TimeSpan Seconds(this double seconds)
        {
            return TimeSpan.FromTicks((long)(seconds * 10_000 * 1000));
        }

        /// <summary>A time span of <paramref name="milliseconds"/> milliseconds.</summary>
        public static TimeSpan Milliseconds(this double milliseconds)
        {
            return TimeSpan.FromTicks((long)(milliseconds * 10_000));
        }

        /// <summary>Multiplies <paramref name="timespan"/> by <paramref name="factor"/>.</summary>
        public static TimeSpan Multiply(this TimeSpan timespan, int factor)
        {
            return TimeSpan.FromTicks(timespan.Ticks * factor);
        }

        /// <summary>Multiplies <paramref name="timespan"/> by <paramref name="factor"/>, truncated to whole ticks.</summary>
        public static TimeSpan Multiply(this TimeSpan timespan, double factor)
        {
            return TimeSpan.FromTicks((long)(timespan.Ticks * factor));
        }

        /// <summary>True if <paramref name="time"/> differs from <paramref name="compTime"/> by less than <paramref name="tolerance"/> (exclusive).</summary>
        public static bool Matches(this TimeSpan time, TimeSpan compTime, TimeSpan tolerance)
        {
            return (time - compTime).Duration() < tolerance;
        }

        /// <summary>Divides <paramref name="time"/> by <paramref name="divisor"/>, truncated to whole ticks.</summary>
        /// <exception cref="DivideByZeroException"><paramref name="divisor"/> is 0.</exception>
        public static TimeSpan Divide(this TimeSpan time, int divisor)
        {
            return new TimeSpan(time.Ticks / divisor);
        }

        /// <summary>Divides <paramref name="time"/> by <paramref name="divisor"/>, truncated to whole ticks.</summary>
        public static TimeSpan Divide(this TimeSpan time, double divisor)
        {
            return new TimeSpan((long)(time.Ticks / divisor));            
        }

        /// <summary>Blocks the current thread for <paramref name="waitTime"/> as precisely as possible (see <see cref="AppTime.WaitPrecisely(TimeSpan)"/>).</summary>
        public static void Wait(this TimeSpan waitTime) => AppTime.Wait(waitTime, waitTime);

        /// <summary>Blocks the current thread for <paramref name="waitTime"/> as precisely as possible.</summary>
        /// <returns>True if the full time was waited, false if the wait was cancelled.</returns>
        public static bool Wait(this TimeSpan waitTime, CancellationToken ct) => AppTime.Wait(waitTime, waitTime, ct);

        /// <summary>Blocks the current thread for at least <paramref name="waitTime"/> and, as far as possible, at most <paramref name="waitTime"/> + <paramref name="tolerance"/>.</summary>
        public static void Wait(this TimeSpan waitTime, TimeSpan tolerance) => AppTime.Wait(waitTime, waitTime + tolerance);

        /// <summary>Blocks the current thread for at least <paramref name="waitTime"/> and, as far as possible, at most <paramref name="waitTime"/> + <paramref name="tolerance"/>.</summary>
        /// <returns>True if the full time was waited, false if the wait was cancelled.</returns>
        public static bool Wait(this TimeSpan waitTime, TimeSpan tolerance, CancellationToken ct) => AppTime.Wait(waitTime, waitTime + tolerance, ct);

        /// <summary>Waits asynchronously for <paramref name="waitTime"/> as precisely as possible (see <see cref="AppTime.WaitPreciselyAsync(TimeSpan)"/>).</summary>
        public static Task WaitAsync(this TimeSpan waitTime) => AppTime.WaitAsync(waitTime, waitTime);

        /// <summary>Waits asynchronously for <paramref name="waitTime"/> as precisely as possible.</summary>
        /// <returns>True if the full time was waited, false if the wait was cancelled.</returns>
        public static Task<bool> WaitAsync(this TimeSpan waitTime, CancellationToken ct) => AppTime.WaitAsync(waitTime, waitTime, ct);

        /// <summary>Waits asynchronously for at least <paramref name="waitTime"/> and, as far as possible, at most <paramref name="waitTime"/> + <paramref name="tolerance"/>.</summary>
        public static Task WaitAsync(this TimeSpan waitTime, TimeSpan tolerance) => AppTime.WaitAsync(waitTime, waitTime + tolerance);

        /// <summary>Waits asynchronously for at least <paramref name="waitTime"/> and, as far as possible, at most <paramref name="waitTime"/> + <paramref name="tolerance"/>.</summary>
        /// <returns>True if the full time was waited, false if the wait was cancelled.</returns>
        public static Task<bool> WaitAsync(this TimeSpan waitTime, TimeSpan tolerance, CancellationToken ct) => AppTime.WaitAsync(waitTime, waitTime + tolerance, ct);

    }
}
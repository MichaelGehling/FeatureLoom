using FeatureLoom.Extensions;
using System;
using System.Collections.Generic;
using System.Text;

namespace FeatureLoom.Time
{
    /// <summary>Unix time conversions and comparisons for <see cref="DateTime"/>.</summary>
    public static class DateTimeExtensions
    {
        /// <summary>
        /// Converts the given time into milliseconds since the Unix epoch (1970-01-01 UTC).
        /// A <see cref="DateTimeKind.Local"/> time is converted to UTC first; <see cref="DateTimeKind.Unspecified"/> is treated as UTC.
        /// </summary>
        /// <param name="dateTime">The time to convert.</param>
        /// <param name="clampZero">If true, times before the epoch return 0 instead of a negative value.</param>
        public static long ToUnixTimeInMilliseconds(this DateTime dateTime, bool clampZero = false)
        {
            long result = (ToUniversalTicks(dateTime) - AppTime.UnixTimeBase.Ticks) / TimeSpan.TicksPerMillisecond;
            if (clampZero) result = result.ClampLow(0);
            return result;
        }

        /// <summary>
        /// Converts the given time into seconds (including fractions) since the Unix epoch (1970-01-01 UTC).
        /// A <see cref="DateTimeKind.Local"/> time is converted to UTC first; <see cref="DateTimeKind.Unspecified"/> is treated as UTC.
        /// </summary>
        /// <param name="dateTime">The time to convert.</param>
        /// <param name="clampZero">If true, times before the epoch return 0 instead of a negative value.</param>
        public static double ToUnixTimeInSeconds(this DateTime dateTime, bool clampZero = false)
        {
            double result = ((double)(ToUniversalTicks(dateTime) - AppTime.UnixTimeBase.Ticks)) / TimeSpan.TicksPerSecond;
            if (clampZero && result < 0) result = 0;
            return result;
        }

        private static long ToUniversalTicks(DateTime dateTime) => dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime().Ticks : dateTime.Ticks;

        /// <summary>Returns the earlier of both times (compares ticks, ignores <see cref="DateTime.Kind"/>).</summary>
        public static DateTime TheEarlierOne(this DateTime self, DateTime other) => self < other ? self : other;
        /// <summary>Returns the later of both times (compares ticks, ignores <see cref="DateTime.Kind"/>).</summary>
        public static DateTime TheLaterOne(this DateTime self, DateTime other) => self > other ? self : other;

    }
}

using FeatureLoom.DependencyInversion;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Time
{
    /// <summary>
    /// Central access point for the application time: current UTC time, a cheap coarse time, a monotonic elapsed time and
    /// wait helpers that are more precise than <see cref="Thread.Sleep(TimeSpan)"/> and <see cref="Task.Delay(TimeSpan)"/>.
    /// </summary>
    /// <remarks>
    /// All members delegate to the <see cref="IAppTime"/> service (<see cref="Service{T}"/>), by default an <see cref="AppTimeService"/>.
    /// Replacing the service (e.g. with a local service instance in tests) changes the time source for all users of <see cref="AppTime"/>.
    /// <para>The wait methods take a minimum and a maximum timeout: the minimum is always waited, the maximum is the tolerated end.
    /// A small tolerance lets the thread sleep, a tolerance below the timer resolution (~15 ms) needs spinning, which costs CPU time.
    /// Methods without a maximum use twice the timeout as maximum; the "Precisely" variants use the timeout itself.</para>
    /// </remarks>
    public static class AppTime
    {
        static IAppTime GetService => Service<IAppTime>.Get();

        /// <summary>The Unix epoch (1970-01-01 00:00:00 UTC).</summary>
        public static DateTime UnixTimeBase => GetService.UnixTimeBase;

        /// <summary>Monotonic time since the time service was started. Not affected by changes of the system clock.</summary>
        public static TimeSpan Elapsed => GetService.Elapsed;

        /// <summary>A new <see cref="Time.TimeKeeper"/> that measures from now on.</summary>
        public static TimeKeeper TimeKeeper => GetService.TimeKeeper;

        /// <summary>The approximate maximum deviation of <see cref="CoarseNow"/> from the actual UTC time.</summary>
        public static TimeSpan CoarsePrecision => GetService.CoarsePrecision;

        /// <summary>The current UTC time (<see cref="DateTime.UtcNow"/>). Also resynchronizes <see cref="CoarseNow"/>.</summary>
        public static DateTime Now => GetService.Now;

        /// <summary>
        /// A very cheap approximation of the current UTC time (a fraction of the cost of <see cref="DateTime.UtcNow"/>) that deviates
        /// by about <see cref="CoarsePrecision"/> (depending on the system timer resolution). Resynchronized at least every second and by every call of <see cref="Now"/>.
        /// </summary>
        public static DateTime CoarseNow => GetService.CoarseNow;

        /// <summary>Blocks the current thread for at least <paramref name="minTimeout"/> and, as far as possible, at most <paramref name="maxTimeout"/>.</summary>
        public static void Wait(TimeSpan minTimeout, TimeSpan maxTimeout)
        {
            GetService.Wait(minTimeout, maxTimeout);
        }

        /// <summary>Blocks the current thread for at least <paramref name="timeout"/> and, as far as possible, at most twice as long.</summary>
        public static void Wait(TimeSpan timeout)
        {
            GetService.Wait(timeout);
        }

        /// <summary>Blocks the current thread for <paramref name="timeout"/> as precisely as possible. Short timeouts are spun, which costs CPU time.</summary>
        public static void WaitPrecisely(TimeSpan timeout)
        {
            GetService.WaitPrecisely(timeout);
        }

        /// <summary>Like <see cref="Wait(TimeSpan)"/>, but can be cancelled.</summary>
        /// <returns>True if the full timeout was waited, false if the wait was cancelled.</returns>
        public static bool Wait(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return GetService.Wait(timeout, cancellationToken);
        }

        /// <summary>Like <see cref="WaitPrecisely(TimeSpan)"/>, but can be cancelled.</summary>
        /// <returns>True if the full timeout was waited, false if the wait was cancelled.</returns>
        public static bool WaitPrecisely(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return GetService.WaitPrecisely(timeout, cancellationToken);
        }

        /// <summary>Like <see cref="Wait(TimeSpan, TimeSpan)"/>, but can be cancelled.</summary>
        /// <returns>True if the full timeout was waited, false if the wait was cancelled.</returns>
        public static bool Wait(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken)
        {
            return GetService.Wait(minTimeout, maxTimeout, cancellationToken);
        }

        /// <summary>Waits asynchronously for at least <paramref name="minTimeout"/> and, as far as possible, at most <paramref name="maxTimeout"/>.</summary>
        public static Task WaitAsync(TimeSpan minTimeout, TimeSpan maxTimeout)
        {
            return GetService.WaitAsync(minTimeout, maxTimeout);
        }

        /// <summary>Waits asynchronously for at least <paramref name="timeout"/> and, as far as possible, at most twice as long.</summary>
        public static Task WaitAsync(TimeSpan timeout)
        {
            return GetService.WaitAsync(timeout);
        }

        /// <summary>Waits asynchronously for <paramref name="timeout"/> as precisely as possible. Short timeouts are spun, which costs CPU time.</summary>
        public static Task WaitPreciselyAsync(TimeSpan timeout)
        {
            return GetService.WaitPreciselyAsync(timeout);
        }

        /// <summary>Like <see cref="WaitAsync(TimeSpan)"/>, but can be cancelled.</summary>
        /// <returns>True if the full timeout was waited, false if the wait was cancelled.</returns>
        public static Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return GetService.WaitAsync(timeout, cancellationToken);
        }

        /// <summary>Like <see cref="WaitPreciselyAsync(TimeSpan)"/>, but can be cancelled.</summary>
        /// <returns>True if the full timeout was waited, false if the wait was cancelled.</returns>
        public static Task<bool> WaitPreciselyAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return GetService.WaitPreciselyAsync(timeout, cancellationToken);
        }

        /// <summary>Like <see cref="WaitAsync(TimeSpan, TimeSpan)"/>, but can be cancelled.</summary>
        /// <returns>True if the full timeout was waited, false if the wait was cancelled.</returns>
        public static Task<bool> WaitAsync(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken)
        {
            return GetService.WaitAsync(minTimeout, maxTimeout, cancellationToken);
        }
    }
}
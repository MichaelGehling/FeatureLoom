using FeatureLoom.Extensions;
using FeatureLoom.Synchronization;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;

namespace FeatureLoom.Time
{

    /// <summary>
    /// Convenience overloads for <see cref="IAppTime"/>. Without a maximum timeout twice the timeout is used, the "Precisely" variants use the timeout itself.
    /// The overloads with a cancellation token return true if the full timeout was waited and false if the wait was cancelled.
    /// </summary>
    public static class AppTimeExtensions
    {
        /// <summary>Blocks the current thread for at least <paramref name="minTimeout"/> and, as far as possible, at most <paramref name="maxTimeout"/>.</summary>
        public static void Wait(this IAppTime appTime, TimeSpan minTimeout, TimeSpan maxTimeout)
        {
            appTime.Wait(minTimeout, maxTimeout, CancellationToken.None);
        }

        /// <summary>Blocks the current thread for at least <paramref name="timeout"/> and, as far as possible, at most twice as long.</summary>
        public static void Wait(this IAppTime appTime, TimeSpan timeout)
        {
            appTime.Wait(timeout, timeout.Multiply(2), CancellationToken.None);
        }

        /// <summary>Blocks the current thread for <paramref name="timeout"/> as precisely as possible.</summary>
        public static void WaitPrecisely(this IAppTime appTime, TimeSpan timeout)
        {
            appTime.Wait(timeout, timeout, CancellationToken.None);
        }

        /// <summary>Blocks the current thread for at least <paramref name="timeout"/> and, as far as possible, at most twice as long.</summary>
        public static bool Wait(this IAppTime appTime, TimeSpan timeout, CancellationToken cancellationToken)
        {
            return appTime.Wait(timeout, timeout.Multiply(2), cancellationToken);
        }

        /// <summary>Blocks the current thread for <paramref name="timeout"/> as precisely as possible.</summary>
        public static bool WaitPrecisely(this IAppTime appTime, TimeSpan timeout, CancellationToken cancellationToken)
        {
            return appTime.Wait(timeout, timeout, cancellationToken);
        }

        /// <summary>Waits asynchronously for at least <paramref name="minTimeout"/> and, as far as possible, at most <paramref name="maxTimeout"/>.</summary>
        public static Task WaitAsync(this IAppTime appTime, TimeSpan minTimeout, TimeSpan maxTimeout)
        {
            return appTime.WaitAsync(minTimeout, maxTimeout, CancellationToken.None);
        }

        /// <summary>Waits asynchronously for at least <paramref name="timeout"/> and, as far as possible, at most twice as long.</summary>
        public static Task WaitAsync(this IAppTime appTime, TimeSpan timeout)
        {
            return appTime.WaitAsync(timeout, timeout.Multiply(2), CancellationToken.None);
        }

        /// <summary>Waits asynchronously for <paramref name="timeout"/> as precisely as possible.</summary>
        public static Task WaitPreciselyAsync(this IAppTime appTime, TimeSpan timeout)
        {
            return appTime.WaitAsync(timeout, timeout, CancellationToken.None);
        }

        /// <summary>Waits asynchronously for at least <paramref name="timeout"/> and, as far as possible, at most twice as long.</summary>
        public static Task<bool> WaitAsync(this IAppTime appTime, TimeSpan timeout, CancellationToken cancellationToken)
        {
            return appTime.WaitAsync(timeout, timeout.Multiply(2), cancellationToken);
        }

        /// <summary>Waits asynchronously for <paramref name="timeout"/> as precisely as possible.</summary>
        public static Task<bool> WaitPreciselyAsync(this IAppTime appTime, TimeSpan timeout, CancellationToken cancellationToken)
        {
            return appTime.WaitAsync(timeout, timeout, cancellationToken);
        }

        /// <summary>The current local time.</summary>
        public static DateTime LocalNow(this IAppTime appTime)
        {
            return appTime.Now.ToLocalTime();
        }

        /// <summary>The coarse current time (see <see cref="IAppTime.CoarseNow"/>) as local time.</summary>
        public static DateTime LocalCoarseNow(this IAppTime appTime)
        {
            return appTime.CoarseNow.ToLocalTime();
        }               
    }

    /// <summary>
    /// The default <see cref="IAppTime"/> implementation based on the system clock.
    /// </summary>
    /// <remarks>
    /// <see cref="Elapsed"/> is process-wide: all instances share one monotonic clock, so a <see cref="Time.TimeKeeper"/>
    /// (which always measures with <see cref="AppTime.Elapsed"/>) is consistent with every instance.
    /// <para>Blocking waits sleep as long as the tolerance allows and spin with lowered thread priority for the rest;
    /// async waits use <see cref="Task.Delay(TimeSpan, CancellationToken)"/> and <see cref="Task.Yield"/> correspondingly.</para>
    /// </remarks>
    public class AppTimeService : IAppTime
    {
        // Process-wide, so all instances and all TimeKeepers measure on the same timeline.
        private static readonly Stopwatch stopWatch = Stopwatch.StartNew();
        private DateTime coarseTimeBase;
        private int coarseMillisecondCountBase;
        private TimeSpan lowerSleepLimit = 15.Milliseconds();
        private TimeSpan lowerAsyncSleepLimit = 15.Milliseconds();
        private static readonly DateTime unixTimeBase = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Creates a time service.</summary>
        public AppTimeService()
        {
            ResetCoarseNow(DateTime.UtcNow);
        }

        /// <inheritdoc/>
        public DateTime UnixTimeBase => unixTimeBase;

        /// <inheritdoc/>
        public TimeSpan Elapsed => stopWatch.Elapsed;

        /// <inheritdoc/>
        public TimeKeeper TimeKeeper => new TimeKeeper(Elapsed);

        /// <inheritdoc/>
        public TimeSpan CoarsePrecision => 20.Milliseconds();

        /// <inheritdoc/>
        public DateTime Now
        {
            get
            {
                var now = DateTime.UtcNow;
                ResetCoarseNow(now);
                return now;
            }
        }

        /// <inheritdoc/>
        public DateTime CoarseNow
        {
            get
            {
                var newCoarseMillisecondCount = Environment.TickCount;
                var diff = newCoarseMillisecondCount - coarseMillisecondCountBase;

                if (diff < 0 || diff > 1000) return ResetCoarseNow(DateTime.UtcNow);    // Reset after one second or to handle wrap-around
                if (diff <= 20) return coarseTimeBase;     // Difference is in margin of error, so return previous value                

                return coarseTimeBase + diff.Milliseconds();
            }
        }

        private DateTime ResetCoarseNow(DateTime now)
        {
            coarseTimeBase = now;
            coarseMillisecondCountBase = Environment.TickCount;
            return coarseTimeBase;
        }

        /// <inheritdoc/>
        public bool Wait(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            if (minTimeout.Ticks <= 1) return true;

            var timer = TimeKeeper;

            if (maxTimeout >= lowerSleepLimit) cancellationToken.WaitHandle.WaitOne(minTimeout.ClampHigh(maxTimeout - lowerSleepLimit).ClampLow(1.Milliseconds()));            

            if (timer.Elapsed > minTimeout || cancellationToken.IsCancellationRequested) return !cancellationToken.IsCancellationRequested;

            var lowPrioLimit = maxTimeout - 0.1.Milliseconds();
            if (timer.LastElapsed < lowPrioLimit)
            {
                var oldPriority = Thread.CurrentThread.Priority;
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.Lowest;
                    while (timer.Elapsed < lowPrioLimit)
                    {
                        if (timer.LastElapsed >= minTimeout) return true;
                        if (cancellationToken.IsCancellationRequested) return false;
                        Thread.Sleep(0);
                    }
                }
                finally
                {
                    Thread.CurrentThread.Priority = oldPriority;
                }                
            }

            while (timer.Elapsed < minTimeout && !cancellationToken.IsCancellationRequested) Thread.Sleep(0);
            return !cancellationToken.IsCancellationRequested;
        }


        
        /// <inheritdoc/>
        public async Task<bool> WaitAsync(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            if (minTimeout.Ticks <= 1) return true;            

            var timer = TimeKeeper;

            if (maxTimeout >= lowerAsyncSleepLimit)
            {                
                // if we may wait longer than lowerAsyncSleepLimit (the precision limit of Task.Delay),
                // we use Task.Delay to wait asynchronously and can return directly, because it is guaranteed that
                // we wait at least minTimeout
                try
                {
                    await Task.Delay(minTimeout.ClampHigh(maxTimeout-lowerAsyncSleepLimit).ClampLow(1.Milliseconds()), cancellationToken).ConfiguredAwait();                    
                    
                }
                catch (TaskCanceledException)
                {
                    return false;
                }
            }

            // Fine-grained waiting loop using Task.Yield: yields the current thread's execution to allow other tasks to run                                
            var yieldLimit = maxTimeout - 0.1.Milliseconds();
            while (timer.Elapsed < yieldLimit)
            {
                if (timer.LastElapsed >= minTimeout) return true;
                if (cancellationToken.IsCancellationRequested) return false;
                await Task.Yield();
            }

            // More fine-grained waiting loop using Thread.Sleep(0): will not yield the thread to other tasks,
            // but yields computation time to other threads (blocking the own thread).
            while (timer.Elapsed < minTimeout && !cancellationToken.IsCancellationRequested)
            {
                Thread.Sleep(0);
            }

            return !cancellationToken.IsCancellationRequested;
        }
    }
}
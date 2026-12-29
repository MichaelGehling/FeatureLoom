using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Time
{
    /// <summary>
    /// The time source behind <see cref="AppTime"/>. Replace the service (<c>Service&lt;IAppTime&gt;</c>) to change the time source,
    /// e.g. in tests. Convenience overloads: <see cref="AppTimeExtensions"/>.
    /// </summary>
    public interface IAppTime
    {
        /// <summary>The Unix epoch (1970-01-01 00:00:00 UTC).</summary>
        DateTime UnixTimeBase { get; }

        /// <summary>Monotonic time since the time source was started. Not affected by changes of the system clock.</summary>
        TimeSpan Elapsed { get; }

        /// <summary>A new <see cref="Time.TimeKeeper"/> that measures from now on.</summary>
        TimeKeeper TimeKeeper { get; }

        /// <summary>The approximate maximum deviation of <see cref="CoarseNow"/> from the actual UTC time.</summary>
        TimeSpan CoarsePrecision { get; }

        /// <summary>The current UTC time.</summary>
        DateTime Now { get; }

        /// <summary>
        /// A very cheap approximation of the current UTC time (a fraction of the cost of <see cref="DateTime.UtcNow"/>) that deviates
        /// by about <see cref="CoarsePrecision"/> (depending on the system timer resolution). Resynchronized at least every second and by every call of <see cref="Now"/>.
        /// </summary>
        DateTime CoarseNow { get; }

        /// <summary>Blocks the current thread for at least <paramref name="minTimeout"/> and, as far as possible, at most <paramref name="maxTimeout"/>.</summary>
        /// <returns>True if the full timeout was waited (also for a zero timeout), false if the wait was cancelled.</returns>
        bool Wait(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken);

        /// <summary>Waits asynchronously for at least <paramref name="minTimeout"/> and, as far as possible, at most <paramref name="maxTimeout"/>.</summary>
        /// <returns>True if the full timeout was waited (also for a zero timeout), false if the wait was cancelled.</returns>
        Task<bool> WaitAsync(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken);
    }
}
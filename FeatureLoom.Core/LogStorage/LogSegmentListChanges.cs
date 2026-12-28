using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Process-wide change counters per log folder. Writers increment the counter when they change the set of segments,
/// so readers in the same process can detect new segments without checking the file system on every query.
/// Writers also signal written entries, so waiting readers (<see cref="LogReader.WaitForEntriesAsync"/>) wake up immediately.
/// </summary>
/// <remarks>
/// Paths are normalized (full path, no trailing separator) and compared case-insensitively. Two different folders that
/// only differ in casing share a counter, which only causes an unnecessary segment list refresh.
/// Counters are never removed; each costs only a few bytes per folder that was ever opened.
/// </remarks>
internal static class LogSegmentListChanges
{
    private static readonly ConcurrentDictionary<string, Counter> counters = new ConcurrentDictionary<string, Counter>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the shared change counter of <paramref name="directory"/>.</summary>
    public static Counter Get(string directory)
    {
        string key = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (counters.TryGetValue(key, out var counter)) return counter;
        return counters.GetOrAdd(key, _ => new Counter());
    }

    /// <summary>Change counter of one log folder.</summary>
    internal sealed class Counter
    {
        private long version;

        /// <summary>Current version; changes whenever a segment was created or removed in this process.</summary>
        public long Version => Volatile.Read(ref version);

        /// <summary>Signals that the set of segments changed. Call after the change is visible in the file system.</summary>
        public void NotifyChanged() => Interlocked.Increment(ref version);

        private long replacedVersion;

        /// <summary>Changes whenever index files were replaced by rebuilt ones, so open handles of readers are outdated.</summary>
        public long ReplacedVersion => Volatile.Read(ref replacedVersion);

        /// <summary>Signals that index files were replaced by rebuilt ones. Call after the change is visible in the file system.</summary>
        public void NotifyReplaced()
        {
            Interlocked.Increment(ref replacedVersion);
            NotifyChanged();
        }

        private long writeVersion;
        // Completed and removed by the next write; null while nobody waits, so writes without waiters don't allocate.
        private TaskCompletionSource<bool> writeSignal;

        /// <summary>Current write version; changes whenever a writer of this process flushed entries.</summary>
        public long WriteVersion => Volatile.Read(ref writeVersion);

        /// <summary>Signals written entries. Call after they are visible in the file system.</summary>
        public void NotifyWritten()
        {
            // Increment (full fence) before reading the signal; a waiter registers a signal (full fence) or reads an existing one
            // (only ever removed when completed) before checking the version, so either the waiter sees the new version or its signal is completed.
            Interlocked.Increment(ref writeVersion);
            if (Volatile.Read(ref writeSignal) != null) Interlocked.Exchange(ref writeSignal, null)?.TrySetResult(true);
        }

        /// <summary>
        /// Waits until <see cref="WriteVersion"/> differs from <paramref name="knownVersion"/>, the timeout elapsed or cancellation was requested.
        /// Returns whether the version changed. May also return early without a change.
        /// </summary>
        public async Task<bool> WaitForWriteAsync(long knownVersion, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var signal = Volatile.Read(ref writeSignal);
            if (signal == null)
            {
                var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                signal = Interlocked.CompareExchange(ref writeSignal, created, null) ?? created;
            }
            if (WriteVersion != knownVersion) return true;
            if (!await signal.Task.TryWaitAsync(timeout, cancellationToken).ConfiguredAwait())
            {
#if !NET8_0_OR_GREATER
                // Before .NET 8, a timed-out wait leaves its continuation on the signal. Completing a signal that nobody else replaced
                // releases them, so idle polling doesn't accumulate continuations (other waiters just re-check early).
                if (Interlocked.CompareExchange(ref writeSignal, null, signal) == signal) signal.TrySetResult(false);
#endif
            }
            return WriteVersion != knownVersion;
        }
    }
}

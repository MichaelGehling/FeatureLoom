using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Process-wide change counters per log folder. Writers increment the counter when they change the set of segments,
/// so readers in the same process can detect new segments without checking the file system on every query.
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
    }
}

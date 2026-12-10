using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace FeatureLoom.LogStorage;

// Source filters on Handle fields: values are resolved to handles once per query via the lookup table (handles.tbl).
public sealed partial class LogReader
{
    private LogHandleTableCache handleTableCache;

    private LogHandleTableCache GetHandleTableCache()
    {
        var cache = Volatile.Read(ref handleTableCache);
        if (cache != null) return cache;
        cache = new LogHandleTableCache(Path.Combine(Directory, LogHandleTableFile.FileName));
        var existing = Interlocked.CompareExchange(ref handleTableCache, cache, null);
        if (existing == null) return cache;
        cache.Dispose();
        return existing;
    }

    private void DisposeHandleTable() => Interlocked.Exchange(ref handleTableCache, null)?.Dispose();

    private static bool HasSourceFilters(LogQuery query)
    {
        var filters = query.FieldFilters;
        if (filters == null) return false;
        for (int i = 0; i < filters.Count; i++)
        {
            if (filters[i].Source != null || filters[i].SourcePredicate != null) return true;
        }
        return false;
    }

    /// <summary>
    /// Handle sets of the source filters of one query, resolved lazily when the first segment storing the field as Handle is reached.
    /// Used by one scan (single thread).
    /// </summary>
    private sealed class HandleResolver
    {
        private static readonly ulong[] NoHandles = new ulong[0];
        private static readonly ulong[] NullHandle = new ulong[] { 0 };
        private readonly LogReader reader;
        private readonly IReadOnlyList<LogFieldFilter> filters;
        private readonly ulong[][] sets;

        public HandleResolver(LogReader reader, LogQuery query)
        {
            this.reader = reader;
            filters = query.FieldFilters;
            sets = new ulong[filters.Count][];
        }

        /// <summary>Handles (ascending) of all known values matching filter <paramref name="filterIndex"/>, incl. 0 for null/empty.</summary>
        public ulong[] GetHandles(int filterIndex, string fieldName)
        {
            return sets[filterIndex] ??= Resolve(filters[filterIndex], fieldName);
        }

        private ulong[] Resolve(LogFieldFilter filter, string fieldName)
        {
            if (filter.Source != null)
            {
                if (filter.Source.Length == 0) return NullHandle;
                return reader.GetHandleTableCache().TryGetHandle(fieldName, filter.Source, out ulong handle) ? new[] { handle } : NoHandles;
            }

            var predicate = filter.SourcePredicate;
            var entries = reader.GetHandleTableCache().GetEntries(fieldName, out int count);
            var result = new List<ulong>();
            if (predicate(string.Empty)) result.Add(0);
            for (int i = 0; i < count; i++)
            {
                if (predicate(entries[i].Value)) result.Add(entries[i].Handle);
            }
            return result.ToArray();
        }
    }
}

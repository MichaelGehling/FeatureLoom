using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.LogStorage;

// Batch queries with a continuation position.
public sealed partial class LogReader
{
    internal const int DefaultBatchSize = 1000;

    internal static int GetBatchSize(LogQuery query)
    {
        int size = query?.Limit ?? DefaultBatchSize;
        // An empty batch would never make progress.
        if (size <= 0) throw new ArgumentException($"{nameof(LogQuery.Limit)} must be positive for batches.", nameof(query));
        return size;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// To follow the log, wait with <see cref="WaitForEntriesAsync"/> for the continuation after a batch without <see cref="LogBatch{T}.HasMore"/>,
    /// then read the next batch.
    /// </remarks>
    public Task<LogBatch<T>> ReadBatchAsync<T>(LogQuery query = null, LogEntryId? continuation = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int batchSize = GetBatchSize(query);
        var batchQuery = query?.Clone() ?? new LogQuery();
        batchQuery.Limit = batchSize;

        LogEntryId start = batchQuery.FromId ?? default;
        if (!batchQuery.Reverse && continuation > start) batchQuery.FromId = start = continuation.Value;

        // Fixed before scanning: everything below it exists, so a batch that isn't full covers the whole range. Entries appended
        // during the scan are left to the next batch.
        LogEntryId end = GetEndId();
        if (batchQuery.ToId < end) end = batchQuery.ToId.Value;
        if (batchQuery.Reverse && continuation < end) end = continuation.Value;
        batchQuery.ToId = end;

        var entries = new List<LogEntry<T>>();
        if (start < end)
        {
            foreach (var entry in Query<T>(batchQuery, cancellationToken)) entries.Add(entry);
        }

        LogEntryId next;
        if (batchQuery.Reverse) next = entries.Count == batchSize ? entries[entries.Count - 1].Info.Id : start;
        else if (entries.Count == batchSize) next = new LogEntryId(entries[entries.Count - 1].Info.Id.Value + 1);
        else next = end > start ? end : start;
        bool hasMore = batchQuery.Reverse ? next > start : next < end;
        return Task.FromResult(new LogBatch<T>(entries, next, hasMore));
    }
}

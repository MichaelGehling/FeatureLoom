using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.LogStorage;

// Statistics over matching entries: field value distribution and time histogram.
public sealed partial class LogReader
{
    /// <summary>
    /// Counts the matching entries per value of a field (value distribution). The result also lists the distinct values.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Raw/Ascending/Descending fields only need the index. <see cref="LogFieldKind.Handle"/> fields do too, except for values that
    /// didn't get a handle (overflow), which are read from the record header.</item>
    /// <item><see cref="LogFieldKind.Hash"/> fields are counted by their source value, so hash collisions don't matter, but every
    /// matching record has to be read. Prefer Handle fields where this is needed often.</item>
    /// <item>Segments written with a schema without the field are skipped. Records that would have to be read but can't be
    /// (corrupt, or zeroed after a delete) are not counted.</item>
    /// <item>Memory use grows with the number of distinct values.</item>
    /// </list>
    /// </remarks>
    /// <param name="fieldIndex">Index of the field in <see cref="Schema"/>.</param>
    /// <param name="query">Filter criteria; null for all entries. <see cref="LogQuery.Limit"/> bounds the number of counted entries, not of values.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Values with their counts, most frequent first; equal counts are ordered by value (ordinal for sources).</returns>
    /// <exception cref="ArgumentOutOfRangeException">The schema has no field with this index.</exception>
    /// <exception cref="InvalidOperationException">A segment stores the field with a kind that can't be combined with the current one (source values vs. raw values).</exception>
    public Task<IReadOnlyList<LogFieldCount>> CountByFieldAsync(int fieldIndex, LogQuery query = null, CancellationToken cancellationToken = default)
    {
        if (fieldIndex < 0 || fieldIndex >= Schema.Fields.Count) throw new ArgumentOutOfRangeException(nameof(fieldIndex));
        var field = Schema.Fields[fieldIndex];
        var result = HasSource(field.Kind) ? CountSources(field.Name, query, cancellationToken) : CountValues(field.Name, query, cancellationToken);
        result.Sort((a, b) =>
        {
            int order = b.Count.CompareTo(a.Count);
            if (order == 0) order = a.Value.CompareTo(b.Value);
            return order != 0 ? order : string.CompareOrdinal(a.Source, b.Source);
        });
        return Task.FromResult<IReadOnlyList<LogFieldCount>>(result);
    }

    /// <summary>Counts the matching entries per time bucket (histogram), using the index only.</summary>
    /// <remarks>
    /// Buckets start at multiples of <paramref name="bucketSize"/> since 0001-01-01 UTC: hours and days start at the full hour and at
    /// midnight UTC, weeks (7 days) on Monday.
    /// </remarks>
    /// <param name="bucketSize">Length of a bucket.</param>
    /// <param name="query">Filter criteria; null for all entries. <see cref="LogQuery.Limit"/> bounds the number of counted entries.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The buckets in ascending order. Buckets without entries are omitted.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bucketSize"/> is not positive.</exception>
    public Task<IReadOnlyList<LogTimeCount>> CountByTimeAsync(TimeSpan bucketSize, LogQuery query = null, CancellationToken cancellationToken = default)
    {
        if (bucketSize <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(bucketSize), "The bucket size must be positive.");
        var counter = new Counter<long>(null);
        // Entries are ordered by time, so consecutive ones mostly fall into the same bucket.
        long start = 0, end = 0;
        int slot = -1;
        foreach (var cursor in Scan(query, null, cancellationToken))
        {
            long ticks = cursor.Handle.Header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(cursor.Records, cursor.Offset)).Ticks;
            if (slot < 0 || ticks < start || ticks >= end)
            {
                start = ticks - ticks % bucketSize.Ticks;
                end = start > long.MaxValue - bucketSize.Ticks ? long.MaxValue : start + bucketSize.Ticks;
                slot = counter.GetSlot(start);
            }
            counter.Counts[slot]++;
        }

        var result = new List<LogTimeCount>(counter.Slots.Count);
        foreach (var pair in counter.Slots) result.Add(new LogTimeCount(new DateTime(pair.Key, DateTimeKind.Utc), counter.Counts[pair.Value]));
        result.Sort((a, b) => a.Start.CompareTo(b.Start));
        return Task.FromResult<IReadOnlyList<LogTimeCount>>(result);
    }

    private static bool HasSource(LogFieldKind kind) => kind == LogFieldKind.Hash || kind == LogFieldKind.Handle;

    private static int GetCountedField(LogIndexSchema segmentSchema, string fieldName, bool hasSource)
    {
        segmentSchema.TryGetFieldIndex(fieldName, out int index);
        if (HasSource(segmentSchema.Fields[index].Kind) != hasSource)
        {
            throw new InvalidOperationException($"Field '{fieldName}' is stored as {segmentSchema.Fields[index].Kind} in a part of the log, which can't be counted together with its current kind.");
        }
        return index;
    }

    private List<LogFieldCount> CountValues(string fieldName, LogQuery query, CancellationToken cancellationToken)
    {
        var counter = new Counter<ulong>(null);
        LogIndexSchema schema = null;
        int field = 0;
        foreach (var cursor in Scan(query, null, cancellationToken, fieldName))
        {
            if (!ReferenceEquals(schema, cursor.Schema))
            {
                schema = cursor.Schema;
                field = GetCountedField(schema, fieldName, false);
            }
            counter.Increment(LogIndexRecordCodec.ReadField(schema, cursor.Records, cursor.Offset, field));
        }

        var result = new List<LogFieldCount>(counter.Slots.Count);
        foreach (var pair in counter.Slots) result.Add(new LogFieldCount(pair.Key, null, counter.Counts[pair.Value]));
        return result;
    }

    private List<LogFieldCount> CountSources(string fieldName, LogQuery query, CancellationToken cancellationToken)
    {
        var counter = new Counter<string>(StringComparer.Ordinal);
        // Handles are the same in all segments of the log, so each one is only resolved once.
        Dictionary<ulong, int> handleSlots = null;
        LogHandleTable.Entry[] tableEntries = null;
        int tableCount = 0;
        LogIndexSchema schema = null;
        int field = 0;
        ulong overflowHandle = 0;
        string[] sources = null;
        foreach (var cursor in Scan(query, null, cancellationToken, fieldName))
        {
            if (!ReferenceEquals(schema, cursor.Schema))
            {
                schema = cursor.Schema;
                field = GetCountedField(schema, fieldName, true);
                sources = new string[schema.Fields.Count];
                overflowHandle = schema.Fields[field].Kind == LogFieldKind.Handle ? schema.Fields[field].MaxValue : 0;
                if (overflowHandle != 0 && handleSlots == null)
                {
                    handleSlots = new Dictionary<ulong, int>();
                    tableEntries = GetHandleTableCache().GetEntries(fieldName, out tableCount);
                }
            }

            ulong handle = 0;
            if (overflowHandle != 0)
            {
                handle = LogIndexRecordCodec.ReadField(schema, cursor.Records, cursor.Offset, field);
                if (handle != overflowHandle)
                {
                    if (!handleSlots.TryGetValue(handle, out int slot))
                    {
                        string value = handle == 0 ? string.Empty : FindHandle(tableEntries, tableCount, handle);
                        // Not in the table: added after it was loaded, or the table is damaged.
                        if (value == null && !TryReadSource(cursor, sources, field, out value))
                        {
                            cursor.IsDiscarded = true;
                            continue;
                        }
                        handleSlots.Add(handle, slot = counter.GetSlot(value));
                    }
                    counter.Counts[slot]++;
                    continue;
                }
            }

            if (TryReadSource(cursor, sources, field, out string source)) counter.Increment(source);
            else cursor.IsDiscarded = true;
        }

        var result = new List<LogFieldCount>(counter.Slots.Count);
        foreach (var pair in counter.Slots) result.Add(new LogFieldCount(0, pair.Key, counter.Counts[pair.Value]));
        return result;
    }

    private static bool TryReadSource(IndexCursor cursor, string[] buffer, int field, out string source)
    {
        Array.Clear(buffer, 0, buffer.Length);
        var record = new LogRecord { FieldSources = buffer };
        bool success = cursor.TryReadRecord(ref record);
        source = success ? buffer[field] ?? string.Empty : null;
        return success;
    }

    // Null if unknown. The entries are in ascending handle order.
    private static string FindHandle(LogHandleTable.Entry[] entries, int count, ulong handle)
    {
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (entries[mid].Handle == handle) return entries[mid].Value;
            if (entries[mid].Handle < handle) lo = mid + 1;
            else hi = mid - 1;
        }
        return null;
    }

    /// <summary>Counts per key. The counts are kept outside the dictionary, so counting a known key needs one lookup only.</summary>
    private sealed class Counter<TKey>
    {
        public readonly Dictionary<TKey, int> Slots;
        public long[] Counts = new long[16];

        public Counter(IEqualityComparer<TKey> comparer) => Slots = new Dictionary<TKey, int>(comparer);

        public void Increment(TKey key)
        {
            // Resolved first: a new key may replace the array.
            int slot = GetSlot(key);
            Counts[slot]++;
        }

        public int GetSlot(TKey key)
        {
            if (Slots.TryGetValue(key, out int slot)) return slot;
            slot = Slots.Count;
            if (slot == Counts.Length) Array.Resize(ref Counts, slot * 2);
            Slots.Add(key, slot);
            return slot;
        }
    }
}

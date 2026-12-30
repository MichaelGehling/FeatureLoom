using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;
/// <summary>
/// Default file-based log reader. Can run concurrently with a <see cref="LogWriter"/> on the same folder and also works on read-only archives.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Query field filters and flags refer to the reader's schema (<see cref="Schema"/>). They are mapped by name to the schema
/// of each segment, so segments written with an older/newer schema remain queryable. A segment lacking a filtered field or
/// required flag yields no results; a missing excluded flag is treated as unset.</item>
/// <item>Hash source filters pre-filter by hash in the index and verify the source value stored in the full record header,
/// so hash collisions never produce false matches.</item>
/// <item>Handle source filters (<see cref="LogFieldFilter.SourceEquals"/>, <see cref="LogFieldFilter.SourceMatches"/>) are resolved
/// to handles once per query via the lookup table (<c>handles.tbl</c>); only records with the overflow handle are verified against
/// the record header.</item>
/// <item>Time bounds and value filters on <see cref="LogFieldKind.Ascending"/> / <see cref="LogFieldKind.Descending"/> fields are binary
/// searched in the index. Payloads of consecutive matching entries are read in contiguous blocks
/// (up to 64 KB), so dense queries need few file reads.</item>
/// <item>The segment list is cached. New entries and segments created by a <see cref="LogWriter"/> of the same process are visible
/// immediately; segments created by other processes become visible within <see cref="SegmentListRefreshInterval"/>.</item>
/// <item>Readers may run in other processes than the (single) <see cref="LogWriter"/>, on a local file system. Payload type ids are
/// resolved by name from the log's type map (<c>types.map</c>), which is reloaded when it grew, so types the writer registers later
/// are found. Follow new entries with <see cref="GetEndId"/> and <see cref="WaitForEntriesAsync"/> (as <c>MessageLogReader</c> does).</item>
/// <item>Flag, type id and field filters (incl. <see cref="LogFieldFilter.ValueRange"/>) skip blocks of index records whose zone map
/// summary (see <see cref="LogZoneMap"/>) rules out a match. Zone maps never change results; missing or corrupt ones only disable skipping.</item>
/// <item>Closed segments are skipped without opening their files if their summary (see <see cref="LogSegmentSummaryFile"/>) rules out
/// a match by time range, schema, flags, type ids or field values.</item>
/// <item>Paging and following: <see cref="ReadBatchAsync"/>. Index-only statistics: <see cref="CountAsync"/>,
/// <see cref="CountByFieldAsync"/>, <see cref="CountByTimeAsync"/>.</item>
/// <item>Not yet supported: index caching (each query reads the index files), truly asynchronous I/O.</item>
/// </list>
/// </remarks>
public sealed partial class LogReader : ILogReader
{
    private bool disposed;
    // One cursor (with its buffers) is reused by subsequent queries; concurrent queries create their own.
    private IndexCursor cachedCursor;
    // Signals segments created by writers of this process.
    private readonly LogSegmentListChanges.Counter segmentListChanges;

    private readonly LogPayloadTypeRegistry payloadTypes;

    /// <summary>
    /// Opens the log in <paramref name="directory"/> for reading, with the schema stored in the log. Also works on read-only archives.
    /// Payload types stored with an own codec or name must be registered in <see cref="PayloadTypes"/>; other types are read as JSON.
    /// </summary>
    /// <param name="directory">Folder of the log, absolute or relative to the current directory. It may be created later.</param>
    public LogReader(string directory) : this(directory, LogPayloadTypeRegistry.CreateWithPreliminarySchema(LogStorageOptions.DefaultSchema))
    {
    }

    /// <summary>Opens the log in <paramref name="directory"/> for reading. Also works on read-only archives.</summary>
    /// <param name="directory">Folder of the log, absolute or relative to the current directory.</param>
    /// <param name="payloadTypes">
    /// Prepared payload types used to decode payloads. Type ids are resolved by name from the log's type map, so ids the registry
    /// assigned itself don't matter; persisted ids it doesn't know yet are imported, so types it registers later get the log's ids.
    /// </param>
    public LogReader(string directory, LogPayloadTypeRegistry payloadTypes)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Directory must be set.", nameof(directory));
        this.payloadTypes = payloadTypes ?? throw new ArgumentNullException(nameof(payloadTypes));
        Directory = Path.GetFullPath(directory);
        segmentListChanges = LogSegmentListChanges.Get(Directory);
    }

    /// <summary>Folder of the log (absolute path).</summary>
    public string Directory { get; }

    /// <inheritdoc/>
    public LogIndexSchema Schema => PayloadTypes.Schema;

    /// <inheritdoc/>
    public LogPayloadTypeRegistry PayloadTypes
    {
        get
        {
            // The log may be created after the reader, so its schema is looked up until it exists.
            if (payloadTypes.IsSchemaPreliminary && LogSchemaFile.TryLoad(Directory, out var schema, out _)) payloadTypes.AdoptSchema(schema);
            return payloadTypes;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Deleted entries and entries that aren't of type <typeparamref name="T"/> are not found.</remarks>
    public Task<(bool found, LogEntry<T> entry)> TryReadAsync<T>(LogEntryId id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckNotDisposed();
        var types = SelectTypes<T>(refresh: false);
        if (DeclaredType<T>.IsFinal && types.Ids.Length == 0) return NotFound<T>.Task;
        // A segment list change signaled by a writer of this process (e.g. retention) retires cached handles of removed segments.
        if (segmentListChanges.Version != Volatile.Read(ref segmentListChangeVersion)) GetSegmentList();
        var handle = AcquireHandle(id.SegmentSequence);
        if (handle == null) return NotFound<T>.Task;
        try
        {
            bool found = handle.TryRead(id.EntryIndex, types, out var entry, out ushort? otherTypeId);
            // The type may have been added to the log since the types were selected.
            if (otherTypeId.HasValue && !DeclaredType<T>.IsFinal && !types.IsKnown(otherTypeId.Value))
                found = handle.TryRead(id.EntryIndex, SelectTypes<T>(), out entry, out _);
            return found ? Task.FromResult((true, entry)) : NotFound<T>.Task;
        }
        finally
        {
            handle.Release();
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<LogEntry<T>>> QueryAsync<T>(LogQuery query = null, CancellationToken cancellationToken = default)
    {
        var result = new List<LogEntry<T>>();
        foreach (var entry in Query<T>(query, cancellationToken)) result.Add(entry);
        return Task.FromResult<IReadOnlyList<LogEntry<T>>>(result);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<LogEntryInfo>> QueryInfoAsync(LogQuery query = null, CancellationToken cancellationToken = default)
    {
        var result = new List<LogEntryInfo>();
        foreach (var cursor in Scan(query, null, cancellationToken)) result.Add(cursor.GetInfo());
        return Task.FromResult<IReadOnlyList<LogEntryInfo>>(result);
    }

    /// <inheritdoc/>
    public Task<long> CountAsync(LogQuery query = null, CancellationToken cancellationToken = default)
    {
        long count = 0;
        foreach (var _ in Scan(query, null, cancellationToken)) count++;
        return Task.FromResult(count);
    }

    /// <summary>
    /// Returns the id following the last entry visible to this reader: <c>(sequence of the last segment, its entry count)</c>,
    /// or the default id for an empty log. All existing entries have smaller ids; entries appended later have equal or larger ids.
    /// Use it as <see cref="LogQuery.ToId"/> to read a stable range, or as start position to read only new entries.
    /// </summary>
    /// <remarks>Segments created by other processes become visible within <see cref="SegmentListRefreshInterval"/>.</remarks>
    public LogEntryId GetEndId()
    {
        CheckNotDisposed();
        var sequences = GetSegmentList().Sequences;
        for (int i = sequences.Length - 1; i >= 0; i--)
        {
            var handle = AcquireHandle(sequences[i]);
            if (handle == null)
            {
                // Removed since the segment list was built.
                InvalidateSegmentList();
                continue;
            }
            try
            {
                return new LogEntryId(sequences[i], handle.GetCount());
            }
            finally
            {
                handle.Release();
            }
        }
        return default;
    }

    private TimeSpan externalWritePollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How often <see cref="WaitForEntriesAsync"/> checks for entries written by other processes. Writers of the same process wake
    /// waiting readers immediately. Default: 100 ms. <see cref="Timeout.InfiniteTimeSpan"/> only reacts to writers of this process.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Zero or negative value other than <see cref="Timeout.InfiniteTimeSpan"/>, or above <see cref="int.MaxValue"/> milliseconds.</exception>
    public TimeSpan ExternalWritePollInterval
    {
        get => externalWritePollInterval;
        set
        {
            if ((value <= TimeSpan.Zero && value != Timeout.InfiniteTimeSpan) || value.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(value));
            externalWritePollInterval = value;
        }
    }

    /// <summary>
    /// Waits until the log contains an entry with an id of at least <paramref name="fromId"/> (<c><see cref="GetEndId"/> &gt; fromId</c>),
    /// e.g. to follow a log after reading it up to <paramref name="fromId"/>. Completes immediately if such an entry exists.
    /// </summary>
    /// <remarks>
    /// Any entry counts, including deleted entries and entries of other payload types. Writers of the same process wake the reader
    /// immediately after flushing; entries of other processes are detected within <see cref="ExternalWritePollInterval"/>
    /// (new segments of other processes within <see cref="SegmentListRefreshInterval"/>).
    /// </remarks>
    /// <param name="fromId">Id to wait for.</param>
    /// <param name="timeout">Maximum wait time; <see cref="Timeout.InfiniteTimeSpan"/> waits without limit.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>True if an entry exists, false if the timeout elapsed.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Negative timeout other than <see cref="Timeout.InfiniteTimeSpan"/>, or above <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public async Task<bool> WaitForEntriesAsync(LogEntryId fromId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if ((timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) || timeout.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(timeout));
        bool infinite = timeout == Timeout.InfiniteTimeSpan;
        long deadline = infinite ? long.MaxValue : NowMs() + (long)Math.Ceiling(timeout.TotalMilliseconds);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Read before checking, so a write in between makes the wait return immediately.
            long version = segmentListChanges.WriteVersion;
            if (GetEndId() > fromId) return true;

            var wait = externalWritePollInterval;
            if (!infinite)
            {
                long remainingMs = deadline - NowMs();
                if (remainingMs <= 0) return false;
                if (wait == Timeout.InfiniteTimeSpan || remainingMs < wait.TotalMilliseconds) wait = TimeSpan.FromMilliseconds(remainingMs);
            }
            await segmentListChanges.WaitForWriteAsync(version, wait, cancellationToken).ConfiguredAwait();
        }
    }

#if NETSTANDARD2_1_OR_GREATER || NET
#pragma warning disable CS1998 // File access is synchronous for now; the async signature keeps the contract stable.
    /// <inheritdoc/>
    public async IAsyncEnumerable<LogEntry<T>> QueryStreamAsync<T>(LogQuery query = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
#pragma warning restore CS1998
    {
        foreach (var entry in Query<T>(query, cancellationToken)) yield return entry;
    }
#endif

    /// <inheritdoc/>
    public void Dispose()
    {
        disposed = true;
        DisposeHandles();
        DisposeHandleTable();
        DisposeTypeMapFile();
    }

    private IEnumerable<LogEntry<T>> Query<T>(LogQuery query, CancellationToken cancellationToken)
    {
        CheckNotDisposed();
        var types = SelectTypes<T>();
        if (!types.TryRestrict(ref query, out ushort? typeId)) yield break;

        foreach (var cursor in Scan(query, typeId, cancellationToken))
        {
            var record = new LogRecord();
            // Entries that can't be decoded (e.g. torn tail being written) are skipped.
            // The payload refers to the cursor's buffer, so it is decoded before the scan continues.
            var info = cursor.GetInfo();
            if (cursor.TryReadRecord(ref record) && types.TryDecode(info.TypeId, record.Payload, out T payload))
            {
                yield return new LogEntry<T>(info, payload);
            }
            else cursor.IsDiscarded = true;
        }
    }

    /// <summary>
    /// Resolves the payload type definition and the type id the log uses for it. The id is looked up by name in the log's
    /// persisted type map, not taken from the registry: a registry created before the writer persisted a type assigned a
    /// local id that may differ, and types the writer registered later are not known to the registry at all.
    /// </summary>
    private bool TryResolveType<T>(out LogPayloadType<T> payloadType, out ushort typeId)
    {
        typeId = 0;
        if (!PayloadTypes.TryGet(out payloadType) && !PayloadTypes.AllowImplicitTypes) return false;
        string name = payloadType?.Name ?? TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(T));
        // Unknown to the log: no entries of this type exist (yet).
        if (!TryGetPersistedTypeId(name, out typeId)) return false;
        // Implicit types are only registered once the log knows them; the registry got the persisted id imported before.
        payloadType ??= PayloadTypes.GetOrRegister<T>();
        return true;
    }

    private sealed class PersistedTypeMap
    {
        public PersistedTypeMap(LogPayloadTypeMap map, long fileLength)
        {
            Map = map;
            FileLength = fileLength;
        }

        public LogPayloadTypeMap Map { get; }
        public long FileLength { get; }
    }

    // Snapshot of the log's types.map; replaced (never mutated) when the writer added types.
    private PersistedTypeMap persistedTypes;

    private bool TryGetPersistedTypeId(string name, out ushort typeId)
    {
        var snapshot = Volatile.Read(ref persistedTypes);
        // Persisted ids never change, so a hit needs no file access.
        if (snapshot != null && snapshot.Map.TryGetId(name, out typeId)) return true;
        return RefreshPersistedTypes(snapshot).Map.TryGetId(name, out typeId);
    }

    private static readonly PersistedTypeMap NoTypeMap = new PersistedTypeMap(new LogPayloadTypeMap(), 0);
    private const int TypeMapLoadAttempts = 10;

    // Only used to check for new types: the length of an open file is known much faster than that of a path.
    private LogReadFile typeMapFile;

    /// <summary>Current type map of the log. Loads it again if types were added; otherwise only checks the length of the open file.</summary>
    private PersistedTypeMap GetPersistedTypes()
    {
        var current = Volatile.Read(ref persistedTypes);
        // The map file is append-only and never replaced, so an open handle always refers to the current one.
        if (current == null || current.FileLength == 0) return RefreshPersistedTypes(current);
        try
        {
            var file = Volatile.Read(ref typeMapFile);
            if (file == null)
            {
                file = new LogReadFile(Path.Combine(Directory, LogPayloadTypeMap.FileName));
                var existing = Interlocked.CompareExchange(ref typeMapFile, file, null);
                if (existing != null)
                {
                    file.Dispose();
                    file = existing;
                }
                // Disposed meanwhile: nobody else would close the file.
                else if (Volatile.Read(ref disposed)) DisposeTypeMapFile();
            }
            if (file.GetLength() == current.FileLength) return current;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ObjectDisposedException)
        {
            // Handled by the reload, which retries.
        }
        return RefreshPersistedTypes(current);
    }

    private void DisposeTypeMapFile() => Interlocked.Exchange(ref typeMapFile, null)?.Dispose();

    private PersistedTypeMap RefreshPersistedTypes(PersistedTypeMap current)
    {
        // The map file is append-only (ids are never removed or reused), so an unchanged file length means an unchanged map
        // and a miss costs one file system stat.
        var info = new FileInfo(Path.Combine(Directory, LogPayloadTypeMap.FileName));
        if (current != null && info.Exists && current.FileLength == info.Length) return current;
        // Once created, the map is never replaced or removed, and the writer creates it before the first entry. So if it existed
        // before or the log has entries, a missing map is transient (e.g. delayed visibility on a share) or the log is damaged.
        // Silently returning no types would make followers like MessageLogReader skip entries.
        bool mustExist = info.Exists || (current != null && current.FileLength > 0);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (LogPayloadTypeMap.TryLoadExisting(Directory, out var map, out long length))
                {
                    var loaded = new PersistedTypeMap(map, length);
                    PayloadTypes.ImportTypeIds(map);
                    Interlocked.CompareExchange(ref persistedTypes, loaded, current);
                    return loaded;
                }
                if (!mustExist && !(mustExist = HasEntries())) return current ?? NoTypeMap;
            }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < TypeMapLoadAttempts)
            {
                // Transient, e.g. a sharing conflict with another tool holding the file.
            }
            if (attempt >= TypeMapLoadAttempts) throw new IOException($"The type map '{LogPayloadTypeMap.FileName}' of the log in '{Directory}' is missing.");
            Thread.Sleep(attempt);
        }
    }

    // Any segment but the newest one has entries: a writer only rolls over after writing to the active segment (an empty segment is
    // only closed on a schema change at open, after the type map was created).
    private bool HasEntries()
    {
        var end = GetEndId();
        return end.EntryIndex > 0 || GetSegmentList().Sequences.Length > 1;
    }

    /// <summary>
    /// Yields a cursor positioned on each matching index record. The cursor is reused: its data is only valid until the next iteration.
    /// Segments are accessed through the cached handles; index records are read in chunks, never as whole files.
    /// An entry doesn't count towards the limit if the caller sets <see cref="IndexCursor.IsDiscarded"/> before the next iteration.
    /// </summary>
    /// <param name="query">Filter criteria.</param>
    /// <param name="typeId">Payload type id to restrict the scan to, in addition to <see cref="LogQuery.TypeIds"/>; null for no restriction.</param>
    /// <param name="cancellationToken">Checked while scanning.</param>
    /// <param name="requiredField">Name of a field: segments without it are skipped. Null for no restriction.</param>
    private IEnumerable<IndexCursor> Scan(LogQuery query, ushort? typeId, CancellationToken cancellationToken, string requiredField = null)
    {
        CheckNotDisposed();
        query ??= new LogQuery();
        if (query.Limit.HasValue && query.Limit.Value <= 0) yield break;
        var segments = GetSegmentList();
        var sequences = segments.Sequences;
        if (sequences.Length == 0) yield break;

        long remaining = query.Limit ?? long.MaxValue;
        DateTime? from = query.From?.ToUniversalTime();
        DateTime? to = query.To?.ToUniversalTime();
        LogEntryId fromId = query.FromId ?? default;
        LogEntryId? toId = query.ToId;
        if (toId.HasValue && toId.Value <= fromId) yield break;
        // Filter for the schema of the last segment (null if none of its entries can match); segments with equal schemas share one schema instance.
        LogIndexSchema filterSchema = null;
        SegmentFilter filter = null;
        var handles = HasSourceFilters(query) ? new HandleResolver(this, query) : null;
        var cursor = Interlocked.Exchange(ref cachedCursor, null) ?? new IndexCursor();
        try
        {
            for (int s = 0; s < sequences.Length; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int listIndex = query.Reverse ? sequences.Length - 1 - s : s;
                uint sequence = sequences[listIndex];
                if (sequence < fromId.SegmentSequence || (toId.HasValue && !IsBelow(sequence, 0, toId.Value))) continue;
                // Closed segments whose summary rules out a match are skipped without opening their files.
                var summary = segments.Summaries?[listIndex];
                if (summary != null)
                {
                    if (to.HasValue && summary.FirstTime >= to.Value) continue;
                    if (from.HasValue && summary.LastTime < from.Value) continue;
                    SelectFilter(summary.Layout.Schema, query, typeId, requiredField, handles, ref filterSchema, ref filter);
                    if (filter == null) continue;
                    if (filter.UsesZoneMap && !filter.MayMatchBlock(summary.Layout, summary.ZoneMapEntry, 0)) continue;
                }
                var handle = AcquireHandle(sequence);
                if (handle == null)
                {
                    // Removed (e.g. by retention) since the segment list was built.
                    InvalidateSegmentList();
                    continue;
                }
                try
                {
                    if (to.HasValue && handle.Header.BaseTime >= to.Value) continue;
                    SelectFilter(handle.Schema, query, typeId, requiredField, handles, ref filterSchema, ref filter);
                    if (filter == null) continue;
                    uint count = handle.GetCount();
                    if (count == 0) continue;

                    // Id bounds map directly to entry indexes.
                    uint idStart = sequence == fromId.SegmentSequence ? Math.Min(fromId.EntryIndex, count) : 0;
                    uint idEnd = toId.HasValue && sequence == toId.Value.SegmentSequence ? Math.Min(toId.Value.EntryIndex, count) : count;
                    if (idStart >= idEnd) continue;
                    // The writer keeps timestamps non-decreasing within a segment, so time bounds can be binary searched.
                    // If a probe read fails, the full range is scanned; the filter still checks timestamps.
                    uint start = 0, end = count;
                    if (from.HasValue && !handle.TryFindFirstAtOrAfter(from.Value, count, cursor.GetProbeBuffer(handle.SearchBufferSize), out start)) start = 0;
                    if (to.HasValue && !handle.TryFindFirstAtOrAfter(to.Value, count, cursor.GetProbeBuffer(handle.SearchBufferSize), out end)) end = count;
                    start = Math.Max(start, idStart);
                    end = Math.Min(end, idEnd);
                    // Blocks whose zone map summary rules out a match are skipped without reading their index records.
                    var zoneMap = filter.UsesZoneMap ? handle.GetZoneMap(count, mayBeActive: sequence == sequences[sequences.Length - 1]) : null;
                    if (start < end && filter.HasMonotonicFilters)
                    {
                        long covered = zoneMap != null && zoneMap.EntryCount > 0 ? zoneMap.CoveredRecords : 0;
                        filter.NarrowByMonotonicFields(handle, covered, ref start, ref end, cursor.GetProbeBuffer(handle.SearchBufferSize));
                    }
                    if (start >= end) continue;

                    cursor.Reset(handle, filter, start, end, count, query.Reverse, remaining);
                    cursor.UseZoneMap(zoneMap);
                    while (cursor.NextRun())
                    {
                        while (cursor.MoveNext())
                        {
                            if (!filter.Matches(handle, cursor.Records, cursor.Offset)) continue;
                            // Bounds the payload read-ahead to the results still needed.
                            cursor.Remaining = remaining;
                            if (filter.NeedsVerification && !filter.VerifySources(cursor)) continue;
                            cursor.IsDiscarded = false;
                            yield return cursor;
                            if (cursor.IsDiscarded) continue;
                            if (--remaining == 0) yield break;
                        }
                    }
                }
                finally
                {
                    handle.Release();
                }
            }
        }
        finally
        {
            cursor.Clear();
            Volatile.Write(ref cachedCursor, cursor);
        }
    }

    // Creates a new filter only if the schema changed; it is null if no entry of the schema can match.
    private void SelectFilter(LogIndexSchema schema, LogQuery query, ushort? typeId, string requiredField, HandleResolver handles, ref LogIndexSchema filterSchema, ref SegmentFilter filter)
    {
        if (ReferenceEquals(schema, filterSchema)) return;
        if (requiredField != null && !schema.TryGetFieldIndex(requiredField, out _)) filter = null;
        else SegmentFilter.TryCreate(Schema, schema, query, typeId, handles, out filter);
        filterSchema = schema;
    }

    private static bool IsBelow(uint sequence, uint entryIndex, LogEntryId bound) => new LogEntryId(sequence, entryIndex) < bound;

    private static bool Contains(IReadOnlyList<ushort> list, ushort value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == value) return true;
        }
        return false;
    }

    private void CheckNotDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(LogReader));
    }

    /// <summary>Query criteria translated to the schema of one segment.</summary>
    private sealed class SegmentFilter
    {
        private DateTime? from;
        private DateTime? to;
        private ulong requiredFlags;
        private ulong excludedFlags;
        private ushort? typeId;
        private IReadOnlyList<ushort> typeIds;
        private int[] fieldIndices;
        private ulong[] fieldValues;
        private ulong[] fieldMaxValues;
        private string[] fieldSources;
        private Func<string, bool>[] fieldPredicates;
        // Handle source filters (null if there are none): the overflow handle of the segment field per filter (0 for other filters),
        // and the sorted handle set if it has more than one element (min/max are in fieldValues/fieldMaxValues).
        private ulong[] overflowHandles;
        private ulong[][] handleSets;
        // Hash source filters need verification of every match, Handle source filters only of overflow handles.
        private bool alwaysVerify;
        // Per field filter: the segment field is Ascending (1) / Descending (-1) and can be binary searched; 0 otherwise.
        private sbyte[] fieldOrder;
        private const int MinNarrowBytes = IndexCursor.ChunkBytes;

        public bool HasMonotonicFilters { get; private set; }

        /// <summary>True if the record last accepted by <see cref="Matches"/> must be verified with <see cref="VerifySources"/>.</summary>
        public bool NeedsVerification { get; private set; }

        /// <summary>True if zone map summaries can rule out blocks (the deleted flag and time are not summarized).</summary>
        public bool UsesZoneMap =>
            ((requiredFlags | excludedFlags) & ~LogReservedFlags.Deleted) != 0 || typeId.HasValue || typeIds != null || fieldIndices.Length > 0;

        public static bool TryCreate(LogIndexSchema readerSchema, LogIndexSchema segmentSchema, LogQuery query, ushort? typeId, HandleResolver handles, out SegmentFilter filter)
        {
            filter = null;
            if (!TryMapFlags(readerSchema, segmentSchema, query.RequiredFlags, true, out ulong required)) return false;
            TryMapFlags(readerSchema, segmentSchema, query.ExcludedFlags, false, out ulong excluded);

            var filters = query.FieldFilters;
            int filterCount = filters?.Count ?? 0;
            var indices = new int[filterCount];
            var values = new ulong[filterCount];
            var maxValues = new ulong[filterCount];
            var order = new sbyte[filterCount];
            bool hasMonotonic = false;
            string[] sources = null;
            Func<string, bool>[] predicates = null;
            ulong[] overflow = null;
            ulong[][] sets = null;
            bool alwaysVerify = false;
            for (int i = 0; i < filterCount; i++)
            {
                var fieldFilter = filters[i];
                if (fieldFilter.FieldIndex < 0 || fieldFilter.FieldIndex >= readerSchema.Fields.Count) throw new ArgumentException($"Invalid field index {fieldFilter.FieldIndex}.", nameof(query));
                var readerField = readerSchema.Fields[fieldFilter.FieldIndex];
                if (!segmentSchema.TryGetFieldIndex(readerField.Name, out int segmentIndex)) return false;
                var segmentField = segmentSchema.Fields[segmentIndex];
                indices[i] = segmentIndex;
                if (fieldFilter.Source == null && fieldFilter.SourcePredicate == null)
                {
                    values[i] = fieldFilter.Value;
                    // Stored values never exceed the field's max value, so the upper bound can be clamped.
                    maxValues[i] = Math.Min(fieldFilter.MaxValue, segmentField.MaxValue);
                    if (segmentField.Kind == LogFieldKind.Ascending || segmentField.Kind == LogFieldKind.Descending)
                    {
                        order[i] = segmentField.Kind == LogFieldKind.Ascending ? (sbyte)1 : (sbyte)-1;
                        hasMonotonic = true;
                    }
                    if (values[i] > segmentField.MaxValue) return false;
                    continue;
                }

                sources ??= new string[filterCount];
                predicates ??= new Func<string, bool>[filterCount];
                sources[i] = fieldFilter.Source;
                predicates[i] = fieldFilter.SourcePredicate;
                if (segmentField.Kind == LogFieldKind.Hash)
                {
                    // Predicates can't be applied to hashes: all records pass and are verified.
                    values[i] = fieldFilter.Source != null ? LogFieldHash.Compute(fieldFilter.Source, segmentField.MaxValue) : 0;
                    maxValues[i] = fieldFilter.Source != null ? values[i] : segmentField.MaxValue;
                    alwaysVerify = true;
                }
                else if (segmentField.Kind == LogFieldKind.Handle)
                {
                    // Handles that don't fit this segment's field are stored as its overflow handle, which is matched and verified separately.
                    ulong overflowHandle = segmentField.MaxValue;
                    var all = handles.GetHandles(i, readerField.Name);
                    int count = CountBelow(all, overflowHandle);
                    overflow ??= new ulong[filterCount];
                    overflow[i] = overflowHandle;
                    if (count == 0)
                    {
                        // Empty range: only overflow handles can match.
                        values[i] = 1;
                        maxValues[i] = 0;
                    }
                    else
                    {
                        values[i] = all[0];
                        maxValues[i] = all[count - 1];
                        if (count > 1)
                        {
                            sets ??= new ulong[filterCount][];
                            sets[i] = count == all.Length ? all : Slice(all, count);
                        }
                    }
                }
                else throw new ArgumentException($"Field '{segmentField.Name}' has no source values.", nameof(query));
            }

            filter = new SegmentFilter
            {
                from = query.From?.ToUniversalTime(),
                to = query.To?.ToUniversalTime(),
                requiredFlags = required,
                excludedFlags = excluded,
                typeId = typeId,
                typeIds = query.TypeIds,
                fieldIndices = indices,
                fieldValues = values,
                fieldMaxValues = maxValues,
                fieldOrder = order,
                HasMonotonicFilters = hasMonotonic,
                fieldSources = sources,
                fieldPredicates = predicates,
                overflowHandles = overflow,
                handleSets = sets,
                alwaysVerify = alwaysVerify
            };
            return true;
        }

        private static int CountBelow(ulong[] sorted, ulong limit)
        {
            int count = sorted.Length;
            while (count > 0 && sorted[count - 1] >= limit) count--;
            return count;
        }

        private static ulong[] Slice(ulong[] array, int count)
        {
            var result = new ulong[count];
            Array.Copy(array, result, count);
            return result;
        }

        /// <summary>True if the sorted <paramref name="set"/> contains a value within [<paramref name="min"/>, <paramref name="max"/>].</summary>
        private static bool ContainsInRange(ulong[] set, ulong min, ulong max)
        {
            // First element >= min.
            int lo = 0, hi = set.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (set[mid] < min) lo = mid + 1;
                else hi = mid;
            }
            return lo < set.Length && set[lo] <= max;
        }

        private static bool TryMapFlags(LogIndexSchema readerSchema, LogIndexSchema segmentSchema, ulong flags, bool requireAll, out ulong mapped)
        {
            const ulong reservedMask = (1UL << LogReservedFlags.Count) - 1;
            mapped = flags & reservedMask;
            for (int i = 0; i < readerSchema.FlagNames.Count; i++)
            {
                ulong readerMask = 1UL << (LogReservedFlags.Count + i);
                if ((flags & readerMask) == 0) continue;
                if (segmentSchema.TryGetFlagMask(readerSchema.FlagNames[i], out ulong segmentMask)) mapped |= segmentMask;
                else if (requireAll) return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Matches(SegmentHandle handle, byte[] records, int offset) => Matches(handle.Schema, handle.Header, records, offset);

        /// <summary>Checks an index record of <paramref name="schema"/>; <paramref name="header"/> is only needed for time bounds.</summary>
        public bool Matches(LogIndexSchema schema, LogIndexFileHeader header, byte[] records, int offset)
        {
            ulong flags = LogIndexRecordCodec.ReadFlags(schema, records, offset);
            if ((flags & requiredFlags) != requiredFlags || (flags & excludedFlags) != 0) return false;

            ushort entryTypeId = LogIndexRecordCodec.ReadTypeId(schema, records, offset);
            if (typeId.HasValue && entryTypeId != typeId.Value) return false;
            if (typeIds != null && !Contains(typeIds, entryTypeId)) return false;

            if (from.HasValue || to.HasValue)
            {
                var timestamp = header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(records, offset));
                if (from.HasValue && timestamp < from.Value) return false;
                if (to.HasValue && timestamp >= to.Value) return false;
            }

            bool verify = alwaysVerify;
            for (int i = 0; i < fieldIndices.Length; i++)
            {
                ulong value = LogIndexRecordCodec.ReadField(schema, records, offset, fieldIndices[i]);
                if (value < fieldValues[i] || value > fieldMaxValues[i])
                {
                    // The overflow handle stands for any value without a fitting handle; the record header tells.
                    if (overflowHandles == null || overflowHandles[i] == 0 || value != overflowHandles[i]) return false;
                    verify = true;
                    continue;
                }
                if (handleSets != null && handleSets[i] != null && Array.BinarySearch(handleSets[i], value) < 0) return false;
            }
            NeedsVerification = verify;
            return true;
        }

        /// <summary>
        /// Narrows [<paramref name="start"/>, <paramref name="end"/>) to the entries whose Ascending / Descending fields lie within the filter bounds.
        /// Only the part after the first <paramref name="covered"/> entries is probed: zone map summaries already skip non-matching blocks
        /// in memory, which is cheaper than probe reads. If a probe read fails, the range is left as is; <see cref="Matches"/> still checks every value.
        /// </summary>
        public void NarrowByMonotonicFields(SegmentHandle handle, long covered, ref uint start, ref uint end, byte[] probeBuffer)
        {
            var fields = handle.Schema.Fields;
            uint from = covered > start ? (uint)Math.Min(covered, end) : start;
            for (int i = 0; i < fieldOrder.Length; i++)
            {
                // A range that fits into one cursor chunk is read with a single read anyway; probing would only add reads.
                if ((long)(end - from) * handle.Schema.RecordSize <= MinNarrowBytes) return;
                if (fieldOrder[i] == 0) continue;
                int field = fieldIndices[i];
                ulong min = fieldValues[i], max = fieldMaxValues[i];
                bool descending = fieldOrder[i] < 0;
                // Ascending: [first >= min, first > max); descending: [first <= max, first < min).
                ulong first = descending ? max : min;
                if (!handle.TryFindFirstField(field, first, descending, from, end, probeBuffer, out uint lo)) continue;
                uint hi = end;
                bool bounded = descending ? min > 0 : max < fields[field].MaxValue;
                if (bounded && !handle.TryFindFirstField(field, descending ? min - 1 : max + 1, descending, lo, end, probeBuffer, out hi)) hi = end;
                // Entries before lo don't match, including the covered ones (the values are ordered across the whole segment).
                if (lo > from) start = from = lo;
                end = hi;
            }
        }

        /// <summary>
        /// False if no record of the block summarized by the zone map entry at <paramref name="offset"/> can match.
        /// Time is not checked (the scan range is already bounded by binary search).
        /// </summary>
        public bool MayMatchBlock(LogZoneMapLayout layout, byte[] entries, int offset)
        {
            // The deleted flag is set in place after the summary was written, so the summary can't tell about it.
            ulong required = requiredFlags & ~LogReservedFlags.Deleted;
            ulong excluded = excludedFlags & ~LogReservedFlags.Deleted;
            if (required != 0 && (LittleEndian.Read(entries, offset + layout.FlagsOrOffset, layout.FlagSize) & required) != required) return false;
            if (excluded != 0 && (LittleEndian.Read(entries, offset + layout.FlagsAndOffset, layout.FlagSize) & excluded) != 0) return false;

            if (typeId.HasValue || typeIds != null)
            {
                ushort typeMin = 0, typeMax = 0;
                if (layout.TypeIdSize > 0)
                {
                    typeMin = (ushort)LittleEndian.Read(entries, offset + layout.TypeMinOffset, layout.TypeIdSize);
                    typeMax = (ushort)LittleEndian.Read(entries, offset + layout.TypeMaxOffset, layout.TypeIdSize);
                }
                if (typeId.HasValue && (typeId.Value < typeMin || typeId.Value > typeMax)) return false;
                if (typeIds != null && !ContainsInRange(typeIds, typeMin, typeMax)) return false;
            }

            var fields = layout.Schema.Fields;
            for (int i = 0; i < fieldIndices.Length; i++)
            {
                int fieldIndex = fieldIndices[i];
                int size = fields[fieldIndex].Size;
                int fieldOffset = offset + layout.FieldOffsets[fieldIndex];
                ulong blockMin = LittleEndian.Read(entries, fieldOffset, size);
                ulong blockMax = LittleEndian.Read(entries, fieldOffset + size, size);
                // The block contains overflow handles, which may match.
                if (overflowHandles != null && overflowHandles[i] != 0 && blockMax == overflowHandles[i]) continue;
                if (fieldMaxValues[i] < blockMin || fieldValues[i] > blockMax) return false;
                if (handleSets != null && handleSets[i] != null && !ContainsInRange(handleSets[i], blockMin, blockMax)) return false;
            }
            return true;
        }

        private static bool ContainsInRange(IReadOnlyList<ushort> list, ushort min, ushort max)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] >= min && list[i] <= max) return true;
            }
            return false;
        }

        public bool VerifySources(IndexCursor cursor)
        {
            // One source array per filter (i.e. per segment schema), reused for all entries.
            if (sourceBuffer == null) sourceBuffer = new string[cursor.Schema.Fields.Count];
            else Array.Clear(sourceBuffer, 0, sourceBuffer.Length);
            var record = new LogRecord { FieldSources = sourceBuffer };
            if (!cursor.TryReadRecord(ref record)) return false;
            return VerifySources(record.FieldSources);
        }

        /// <summary>Checks the source filters against the field sources of a record (in segment schema order).</summary>
        public bool VerifySources(string[] recordSources)
        {
            for (int i = 0; i < fieldSources.Length; i++)
            {
                string source = recordSources[fieldIndices[i]] ?? string.Empty;
                if (fieldSources[i] != null && !string.Equals(source, fieldSources[i], StringComparison.Ordinal)) return false;
                if (fieldPredicates[i] != null && !fieldPredicates[i](source)) return false;
            }
            return true;
        }

        private string[] sourceBuffer;
    }

    /// <summary>
    /// Iterates the index records of one segment in chunks, so queries never load whole index files.
    /// A chunk always also contains the record following the current one (if any), which bounds the payload length.
    /// Payloads are read through a window: on a miss, one contiguous block is read that covers the current record and the
    /// following matching records of the loaded chunk, so dense queries need few file reads and sparse ones read little extra.
    /// The window only covers indexed records (immutable once indexed), except for the last record of the segment.
    /// Buffers are not thread-static because the scan yields between reads; the reader reuses a cursor across queries.
    /// </summary>
    private sealed class IndexCursor
    {
        internal const int ChunkBytes = 64 * 1024;
        private const int MinChunkRecords = 16;
        private const int WindowBytes = 64 * 1024;
        // Reading a skipped (non-matching) range of up to this size along is cheaper than a separate file read.
        private const int MaxGapBytes = 8 * 1024;
        // Buffers grown beyond this size (huge records) are not retained for later queries.
        private const int MaxRetainedBytes = 1024 * 1024;

        private byte[] chunk = Array.Empty<byte>();
        private byte[] window = Array.Empty<byte>();
        private long windowStart;
        private int windowLength;
        private uint chunkStart, chunkCount, chunkRecords, maxChunkRecords;
        private uint start, end, count, n;
        // Query range of the segment; [start, end) is the current run within it.
        private uint rangeStart, rangeEnd, runPos;
        private ZoneMapSnapshot zoneMap;
        private bool reverse;
        private int recordSize;
        private SegmentFilter filter;

        public SegmentHandle Handle { get; private set; }
        public LogIndexSchema Schema => Handle.Schema;
        public byte[] Records => chunk;
        public uint EntryIndex { get; private set; }
        public int Offset { get; private set; }

        /// <summary>Number of results still needed, including the current one; bounds the payload read-ahead.</summary>
        public long Remaining { get; set; }

        /// <summary>Set by the consumer of the scan if it can't use the current entry, which then doesn't count towards the limit.</summary>
        public bool IsDiscarded { get; set; }

        /// <summary>Provides a buffer for single-record probes; invalidates the loaded chunk.</summary>
        public byte[] GetProbeBuffer(int size)
        {
            if (chunk.Length < size) chunk = new byte[size];
            chunkCount = 0;
            return chunk;
        }

        public void Reset(SegmentHandle handle, SegmentFilter filter, uint start, uint end, uint count, bool reverse, long remaining)
        {
            Handle = handle;
            this.filter = filter;
            recordSize = handle.Schema.RecordSize;
            rangeStart = start;
            rangeEnd = end;
            runPos = reverse ? end : start;
            zoneMap = null;
            this.start = start;
            this.end = start;
            this.count = count;
            this.reverse = reverse;
            Remaining = remaining;
            n = 0;
            chunkCount = 0;
            windowLength = 0;
            maxChunkRecords = (uint)Math.Max(2, ChunkBytes / recordSize);
            // Limited queries (e.g. "latest 100") start with small index chunks; the size doubles per load, as filters may skip records.
            chunkRecords = remaining >= maxChunkRecords ? maxChunkRecords : (uint)Math.Min(maxChunkRecords, Math.Max(MinChunkRecords, remaining + 1));
        }

        /// <summary>Releases the segment and drops oversized buffers before the cursor is reused.</summary>
        public void Clear()
        {
            Handle = null;
            filter = null;
            zoneMap = null;
            chunkCount = 0;
            windowLength = 0;
            if (chunk.Length > MaxRetainedBytes) chunk = Array.Empty<byte>();
            if (window.Length > MaxRetainedBytes) window = Array.Empty<byte>();
        }

        /// <summary>Enables block skipping for the current segment; null scans the whole range.</summary>
        public void UseZoneMap(ZoneMapSnapshot snapshot) => zoneMap = snapshot != null && snapshot.EntryCount > 0 ? snapshot : null;

        /// <summary>
        /// Moves to the next run of consecutive records that may match, in scan order. Runs are computed lazily, so limited
        /// queries only check the blocks they reach. Records not summarized by the zone map are always scanned.
        /// </summary>
        public bool NextRun()
        {
            uint runStart, runEnd;
            if (reverse)
            {
                if (runPos <= rangeStart) return false;
                if (zoneMap == null)
                {
                    runStart = rangeStart;
                    runEnd = runPos;
                    runPos = rangeStart;
                }
                else
                {
                    while (!MayMatchBefore(runPos))
                    {
                        runPos = StepBack(runPos);
                        if (runPos <= rangeStart) return false;
                    }
                    runEnd = runPos;
                    do runPos = StepBack(runPos);
                    while (runPos > rangeStart && MayMatchBefore(runPos));
                    runStart = runPos;
                }
            }
            else
            {
                if (runPos >= rangeEnd) return false;
                if (zoneMap == null)
                {
                    runStart = runPos;
                    runEnd = rangeEnd;
                    runPos = rangeEnd;
                }
                else
                {
                    while (!MayMatchAt(runPos))
                    {
                        runPos = StepForward(runPos);
                        if (runPos >= rangeEnd) return false;
                    }
                    runStart = runPos;
                    do runPos = StepForward(runPos);
                    while (runPos < rangeEnd && MayMatchAt(runPos));
                    runEnd = runPos;
                }
            }
            start = runStart;
            end = runEnd;
            n = 0;
            return true;
        }

        // True if the block containing record i may match (records beyond the zone map always may).
        private bool MayMatchAt(uint i) =>
            i >= zoneMap.CoveredRecords || filter.MayMatchBlock(zoneMap.Layout, zoneMap.Data, (int)(i / (uint)zoneMap.BlockSize) * zoneMap.Layout.EntrySize);

        private bool MayMatchBefore(uint i) => MayMatchAt(i - 1);

        // Start of the next block (or the uncovered tail, or the range end).
        private uint StepForward(uint i)
        {
            if (i >= zoneMap.CoveredRecords) return rangeEnd;
            long next = Math.Min(((long)(i / (uint)zoneMap.BlockSize) + 1) * zoneMap.BlockSize, zoneMap.CoveredRecords);
            return (uint)Math.Min(next, rangeEnd);
        }

        // Start of the block containing record i - 1 (or of the uncovered tail), not below the range start.
        private uint StepBack(uint i)
        {
            uint last = i - 1;
            long previous = last >= zoneMap.CoveredRecords ? zoneMap.CoveredRecords : (long)(last / (uint)zoneMap.BlockSize) * zoneMap.BlockSize;
            return (uint)Math.Max(previous, rangeStart);
        }

        public bool MoveNext()
        {
            if (n >= end - start) return false;
            uint i = reverse ? end - 1 - n : start + n;
            n++;
            if (!IsLoaded(i) && !TryLoad(i)) return false;
            EntryIndex = i;
            Offset = (int)(i - chunkStart) * recordSize;
            return true;
        }

        // Record i is usable if it and its successor are loaded, or if it is the last record of the segment.
        private bool IsLoaded(uint i)
        {
            if (chunkCount == 0 || i < chunkStart) return false;
            uint chunkEnd = chunkStart + chunkCount;
            return i + 1 < chunkEnd || (i < chunkEnd && chunkEnd == count);
        }

        private bool TryLoad(uint i)
        {
            uint perChunk = chunkRecords;
            if (chunkRecords < maxChunkRecords) chunkRecords = Math.Min(maxChunkRecords, chunkRecords * 2);
            // Reverse scans load the chunk that ends with i (plus its successor), forward scans the one starting at i.
            uint first = reverse ? (i + 2 > perChunk ? Math.Max(start, i + 2 - perChunk) : start) : i;
            // Chunks end with the successor of the run's last record: records of skipped blocks are not read.
            uint last = (uint)Math.Min(Math.Min(count, (long)first + perChunk), (long)end + 1);
            int bytes = (int)(last - first) * recordSize;
            if (chunk.Length < bytes) chunk = new byte[bytes];
            chunkCount = 0;
            if (!Handle.ReadIndex(Handle.HeaderSize + (long)first * recordSize, chunk, bytes)) return false;
            chunkStart = first;
            chunkCount = last - first;
            return true;
        }

        public LogEntryInfo GetInfo()
        {
            var header = Handle.Header;
            return new LogEntryInfo(
                new LogEntryId(header.SegmentSequence, EntryIndex),
                header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(chunk, Offset)),
                LogIndexRecordCodec.ReadFlags(Schema, chunk, Offset),
                LogIndexRecordCodec.ReadTypeId(Schema, chunk, Offset));
        }

        /// <summary>
        /// Reads the current record; its payload refers to an internal buffer that is reused by later reads.
        /// False for deleted entries of secure-delete and compacted segments: their record is (or is about to be) zeroed.
        /// </summary>
        public bool TryReadRecord(ref LogRecord record)
        {
            if (Handle.DeletedRecordsZeroed && (LogIndexRecordCodec.ReadFlags(Schema, chunk, Offset) & LogReservedFlags.Deleted) != 0) return false;
            long position = ReadPosition(Offset);
            // Records are contiguous: the next indexed position (or the file end) bounds this record.
            long recordEnd = EntryIndex + 1 < count ? ReadPosition(Offset + recordSize) : Handle.GetSegmentLength();
            if (position < 0 || recordEnd < position || recordEnd - position > int.MaxValue) return false;
            if ((position < windowStart || recordEnd > windowStart + windowLength) && !TryLoadWindow(position, recordEnd)) return false;
            return LogRecordFramer.TryRead(Schema, window, (int)(position - windowStart), (int)(recordEnd - position), ref record) == LogRecordReadStatus.Ok;
        }

        private long ReadPosition(int offset) => (long)LogIndexRecordCodec.ReadPosition(Schema, chunk, offset);

        private bool TryLoadWindow(long lo, long hi)
        {
            if (hi - lo < WindowBytes && Remaining > 1)
            {
                if (reverse) lo = ExtendBackward(lo, hi);
                else hi = ExtendForward(lo, hi);
            }
            int length = (int)(hi - lo);
            if (window.Length < length) window = new byte[Math.Max(length, Math.Min(WindowBytes, Math.Max(4096, window.Length * 2)))];
            windowLength = 0;
            if (!Handle.ReadSegment(lo, window, length)) return false;
            windowStart = lo;
            windowLength = length;
            return true;
        }

        // Extends the window end over following matching records whose bounds are known from the loaded chunk.
        private long ExtendForward(long lo, long hi)
        {
            long budget = Remaining - 1;
            uint chunkEnd = chunkStart + chunkCount;
            for (uint j = EntryIndex + 1; j < end && j + 1 < chunkEnd; j++)
            {
                int offset = (int)(j - chunkStart) * recordSize;
                long position = ReadPosition(offset);
                long recordEnd = ReadPosition(offset + recordSize);
                // Non-contiguous positions only occur in a corrupt index; such records are read individually.
                if (position < hi || recordEnd < position) break;
                if (position - hi > MaxGapBytes || recordEnd - lo > WindowBytes) break;
                if (filter.Matches(Handle, chunk, offset))
                {
                    hi = recordEnd;
                    if (--budget == 0) break;
                }
            }
            return hi;
        }

        // Extends the window start over preceding matching records (reverse scans).
        private long ExtendBackward(long lo, long hi)
        {
            long budget = Remaining - 1;
            for (uint j = EntryIndex; j > start && j > chunkStart;)
            {
                j--;
                int offset = (int)(j - chunkStart) * recordSize;
                long position = ReadPosition(offset);
                long recordEnd = ReadPosition(offset + recordSize);
                if (recordEnd > lo || recordEnd < position) break;
                if (lo - recordEnd > MaxGapBytes || hi - position > WindowBytes) break;
                if (filter.Matches(Handle, chunk, offset))
                {
                    lo = position;
                    if (--budget == 0) break;
                }
            }
            return lo;
        }
    }
}
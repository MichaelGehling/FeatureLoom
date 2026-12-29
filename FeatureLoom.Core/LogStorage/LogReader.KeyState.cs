using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Collections;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

// Key state queries (see LogKeyStatePolicy): the latest entry per key at a time, and series of changes with their initial state.
public sealed partial class LogReader
{
    private CachedKeyStateFile<LogKeyStateFile> cachedKeyState;
    private CachedKeyStateFile<LogRetiredValuesFile> cachedRetiredValues;
    // Keys of the newest (usually active) segment, extended incrementally by later queries. Immutable snapshot, replaced when extended.
    private ActiveKeyScan activeKeyScan;

    /// <summary>
    /// Returns the latest entry of each key (see <see cref="LogStorageOptions.KeyState"/>) at time <paramref name="at"/>, i.e. the newest
    /// undeleted entry of the key with a timestamp at or before <paramref name="at"/>, if it is of type <typeparamref name="T"/>
    /// and matches the query filters. Results are ordered by id (<see cref="LogQuery.Reverse"/> and <see cref="LogQuery.Limit"/> apply).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Filters apply to the latest entry of each key: a key whose latest entry doesn't match is omitted (its older entries are not
    /// considered). Deleting an entry makes the key's previous entry its latest.</item>
    /// <item>Keys whose latest entry at <paramref name="at"/> was removed by retention are answered from the retired values
    /// (<c>keys.retired</c>), which keep the latest value of each removed key; older values of removed segments are unknown. This already
    /// applies while retention removes a segment: at reference times within it, keys whose latest entry is older may be missing.</item>
    /// <item>A key is omitted if its latest entry is a drop entry (<see cref="LogWriter.DropKey{T}(T)"/>) or older than <paramref name="at"/>
    /// (or now) minus <see cref="LogKeyStatePolicy.MaxAge"/>. Retention removes such keys from the retired values, so at reference times
    /// before the oldest remaining entry, keys that were dropped or expired later may be missing.</item>
    /// <item><see cref="LogQuery.From"/>, <see cref="LogQuery.To"/>, <see cref="LogQuery.FromId"/> and <see cref="LogQuery.ToId"/> must not be set.</item>
    /// </list>
    /// </remarks>
    /// <param name="query">Filters (no time or id bounds); null for all keys.</param>
    /// <param name="at">Reference time (inclusive); null means now (all entries).</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <exception cref="InvalidOperationException">The log has no key state (<see cref="LogStorageOptions.KeyState"/> not set).</exception>
    /// <exception cref="ArgumentException">The query has time or id bounds.</exception>
    public Task<IReadOnlyList<LogEntry<T>>> QueryLatestAsync<T>(LogQuery query = null, DateTime? at = null, CancellationToken cancellationToken = default)
    {
        query ??= new LogQuery();
        CheckLatestQuery(query);
        var result = new List<LogEntry<T>>();
        QueryLatest(query, ToKeyStateTicks(at), result, cancellationToken);
        Order(result, query, e => e.Info.Id);
        return Task.FromResult<IReadOnlyList<LogEntry<T>>>(result);
    }

    /// <summary>Like <see cref="QueryLatestAsync{T}"/>, but returns the index metadata of the latest entries of all payload types.</summary>
    /// <param name="query">Filters (no time or id bounds); null for all keys.</param>
    /// <param name="at">Reference time (inclusive); null means now (all entries).</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <exception cref="InvalidOperationException">The log has no key state (<see cref="LogStorageOptions.KeyState"/> not set).</exception>
    /// <exception cref="ArgumentException">The query has time or id bounds.</exception>
    public Task<IReadOnlyList<LogEntryInfo>> QueryLatestInfoAsync(LogQuery query = null, DateTime? at = null, CancellationToken cancellationToken = default)
    {
        query ??= new LogQuery();
        CheckLatestQuery(query);
        var result = new List<LogEntryInfo>();
        CheckNotDisposed();
        RunLatestQuery(query, ToKeyStateTicks(at), null, LoadKeyState(), new InfoCollector(result), cancellationToken);
        Order(result, query, e => e.Id);
        return Task.FromResult<IReadOnlyList<LogEntryInfo>>(result);
    }

    /// <summary>
    /// Returns a time series of the keyed entries in [<see cref="LogQuery.From"/>, <see cref="LogQuery.To"/>) together with its initial
    /// state: the latest entry of each key before <see cref="LogQuery.From"/> (as <see cref="QueryLatestAsync{T}"/> at <c>From</c> minus one tick),
    /// followed by all matching entries of the period (as <see cref="ILogReader.QueryAsync{T}"/>). Results are ordered by id
    /// (<see cref="LogQuery.Reverse"/> and <see cref="LogQuery.Limit"/> apply to the whole result).
    /// </summary>
    /// <remarks>Without <see cref="LogQuery.From"/> the series starts with the first entry and has no initial state. Dropped and expired
    /// keys are not part of the initial state; drop entries of the period are returned (<see cref="LogEntryInfo.IsKeyDropped"/>).</remarks>
    /// <param name="query">Period and filters (no id bounds); null for the whole log.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <exception cref="InvalidOperationException">The log has no key state (<see cref="LogStorageOptions.KeyState"/> not set).</exception>
    /// <exception cref="ArgumentException">The query has id bounds.</exception>
    public async Task<IReadOnlyList<LogEntry<T>>> QuerySeriesAsync<T>(LogQuery query = null, CancellationToken cancellationToken = default)
    {
        query ??= new LogQuery();
        if (query.FromId.HasValue || query.ToId.HasValue) throw new ArgumentException("Series queries don't support id bounds.", nameof(query));
        CheckNotDisposed();
        LoadKeyState();
        if (query.Limit.HasValue && query.Limit.Value <= 0) return Array.Empty<LogEntry<T>>();
        var period = CopyFilters(query);
        period.From = query.From;
        period.To = query.To;
        long fromTicks = query.From.HasValue ? query.From.Value.ToUniversalTime().Ticks : 0;
        var initial = new List<LogEntry<T>>();
        if (!query.Reverse)
        {
            // Initial state first (older than the period), then the period up to the remaining limit.
            if (fromTicks > 0) QueryLatest(CopyFilters(query), fromTicks - 1, initial, cancellationToken);
            Order(initial, query, e => e.Info.Id);
            if (query.Limit.HasValue && initial.Count >= query.Limit.Value) return initial;
            if (query.Limit.HasValue) period.Limit = query.Limit.Value - initial.Count;
            initial.AddRange(await QueryAsync<T>(period, cancellationToken).ConfiguredAwait());
            return initial;
        }
        // Newest first: the period (up to the limit), then the initial state.
        period.Reverse = true;
        period.Limit = query.Limit;
        var result = new List<LogEntry<T>>(await QueryAsync<T>(period, cancellationToken).ConfiguredAwait());
        if (fromTicks > 0 && (!query.Limit.HasValue || result.Count < query.Limit.Value))
        {
            QueryLatest(CopyFilters(query), fromTicks - 1, initial, cancellationToken);
            Order(initial, query, e => e.Info.Id);
            int take = query.Limit.HasValue ? Math.Min(initial.Count, query.Limit.Value - result.Count) : initial.Count;
            for (int i = 0; i < take; i++) result.Add(initial[i]);
        }
        return result;
    }

    private static LogQuery CopyFilters(LogQuery query) => new LogQuery
    {
        RequiredFlags = query.RequiredFlags,
        ExcludedFlags = query.ExcludedFlags,
        FieldFilters = query.FieldFilters,
        TypeIds = query.TypeIds
    };

    private static void CheckLatestQuery(LogQuery query)
    {
        if (query.From.HasValue || query.To.HasValue || query.FromId.HasValue || query.ToId.HasValue)
            throw new ArgumentException("Latest queries take a reference time instead of time or id bounds.", nameof(query));
    }

    private static long ToKeyStateTicks(DateTime? at) => at.HasValue && at.Value != DateTime.MaxValue ? at.Value.ToUniversalTime().Ticks : DateTime.MaxValue.Ticks;

    private static void Order<TItem>(List<TItem> result, LogQuery query, Func<TItem, LogEntryId> getId)
    {
        result.Sort((x, y) => getId(x).CompareTo(getId(y)));
        if (query.Reverse) result.Reverse();
        if (query.Limit.HasValue && result.Count > query.Limit.Value) result.RemoveRange(Math.Max(0, query.Limit.Value), result.Count - Math.Max(0, query.Limit.Value));
    }

    private void QueryLatest<T>(LogQuery query, long atTicks, List<LogEntry<T>> result, CancellationToken cancellationToken)
    {
        CheckNotDisposed();
        var state = LoadKeyState();
        var types = SelectTypes<T>();
        if (!types.TryRestrict(ref query, out ushort? typeId)) return;
        RunLatestQuery(query, atTicks, typeId, state, new EntryCollector<T>(types, result), cancellationToken);
    }

    private void RunLatestQuery(LogQuery query, long atTicks, ushort? typeId, LogKeyStateFile state, LatestCollector collector, CancellationToken cancellationToken)
    {
        if (query.Limit.HasValue && query.Limit.Value <= 0) return;
        var sequences = GetSegmentList().Sequences;
        using var run = new LatestRun(this, query, atTicks, typeId, state, sequences);
        run.Execute(collector, cancellationToken);
    }

    private const int KeyStateLoadAttempts = 10;

    /// <exception cref="InvalidOperationException">The log has no key state.</exception>
    private LogKeyStateFile LoadKeyState()
    {
        var state = LoadKeyStateFile(ref cachedKeyState, LogKeyStateFiles.StateFileName, LogKeyStateFile.TryParse);
        if (state == null) throw new InvalidOperationException($"The log in '{Directory}' has no key state (see {nameof(LogStorageOptions)}.{nameof(LogStorageOptions.KeyState)}).");
        return state;
    }

    private LogRetiredValuesFile LoadRetiredValues(LogKeyStateFile state)
    {
        var retired = LoadKeyStateFile(ref cachedRetiredValues, LogKeyStateFiles.RetiredFileName, LogRetiredValuesFile.TryParse);
        return retired != null && retired.LogId == state.LogId && state.Config.Equals(retired.Config) ? retired : null;
    }

    /// <summary>
    /// Loads a key state file, reusing the cached content while the file is unchanged (same length and write time: the writer replaces
    /// these files as a whole). Null if the file doesn't exist.
    /// </summary>
    private TFile LoadKeyStateFile<TFile>(ref CachedKeyStateFile<TFile> cache, string fileName, Func<byte[], TFile> parse) where TFile : class
    {
        string path = Path.Combine(Directory, fileName);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return null;
                long length = info.Length;
                DateTime lastWrite = info.LastWriteTimeUtc;
                var cached = Volatile.Read(ref cache);
                if (cached != null && cached.Length == length && cached.LastWriteUtc == lastWrite) return cached.Content;
                var data = LogFileIO.TryReadShared(path);
                if (data == null) return null;
                var content = parse(data) ?? throw new InvalidDataException($"The key state file '{path}' is damaged; it is repaired when the log writer opens the log.");
                // Stat taken before reading: if the file changed in between, the next stat differs and the file is read again.
                Volatile.Write(ref cache, new CachedKeyStateFile<TFile>(content, length, lastWrite));
                return content;
            }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < KeyStateLoadAttempts)
            {
                // Transient while the writer replaces the file.
                Thread.Sleep(attempt);
            }
        }
    }

    private sealed class CachedKeyStateFile<TFile>
    {
        public CachedKeyStateFile(TFile content, long length, DateTime lastWriteUtc)
        {
            Content = content;
            Length = length;
            LastWriteUtc = lastWriteUtc;
        }

        public TFile Content { get; }
        public long Length { get; }
        public DateTime LastWriteUtc { get; }
    }

    private sealed class ActiveKeyScan
    {
        public ActiveKeyScan(uint sequence, LogIndexSchema schema, LogKeyConfig config, uint count, Dictionary<LogKey, LogKeyRange> keys)
        {
            Sequence = sequence;
            Schema = schema;
            Config = config;
            Count = count;
            Keys = keys;
        }

        public uint Sequence { get; }
        public LogIndexSchema Schema { get; }
        public LogKeyConfig Config { get; }
        public uint Count { get; }
        public Dictionary<LogKey, LogKeyRange> Keys { get; }
    }

    /// <summary>Receives the latest entries that matched the query.</summary>
    private abstract class LatestCollector
    {
        public abstract bool NeedsPayload { get; }
        public abstract void Add(IndexCursor cursor);
        public abstract void Add(LogEntryInfo info, ByteSegment payload);
    }

    private sealed class EntryCollector<T> : LatestCollector
    {
        private readonly TypeSelection<T> types;
        private readonly List<LogEntry<T>> result;

        public EntryCollector(TypeSelection<T> types, List<LogEntry<T>> result)
        {
            this.types = types;
            this.result = result;
        }

        public override bool NeedsPayload => true;

        public override void Add(IndexCursor cursor)
        {
            var record = new LogRecord();
            var info = cursor.GetInfo();
            // Entries that can't be decoded are skipped (as by QueryAsync).
            if (cursor.TryReadRecord(ref record) && types.TryDecode(info.TypeId, record.Payload, out T payload)) result.Add(new LogEntry<T>(info, payload));
        }

        public override void Add(LogEntryInfo info, ByteSegment payload)
        {
            if (types.TryDecode(info.TypeId, payload, out T value)) result.Add(new LogEntry<T>(info, value));
        }
    }

    private sealed class InfoCollector : LatestCollector
    {
        private readonly List<LogEntryInfo> result;

        public InfoCollector(List<LogEntryInfo> result) => this.result = result;

        public override bool NeedsPayload => false;
        public override void Add(IndexCursor cursor) => result.Add(cursor.GetInfo());
        public override void Add(LogEntryInfo info, ByteSegment payload) => result.Add(info);
    }

    /// <summary>Restricts the keys to resolve by the query filters that can be checked on the key itself (type id and key field handles).</summary>
    private sealed class KeyPrefilter
    {
        private ushort? typeId;
        private IReadOnlyList<ushort> typeIds;
        private readonly List<int> keyFields = new List<int>();
        private readonly List<ulong> minValues = new List<ulong>();
        private readonly List<ulong> maxValues = new List<ulong>();
        private readonly List<ulong[]> handleSets = new List<ulong[]>();

        public static KeyPrefilter Create(LogIndexSchema readerSchema, LogQuery query, LogKeyConfig config, ushort? typeId, HandleResolver handles)
        {
            var prefilter = new KeyPrefilter();
            if (config.IncludeType)
            {
                prefilter.typeId = typeId;
                prefilter.typeIds = query.TypeIds;
            }
            var filters = query.FieldFilters;
            for (int i = 0; filters != null && i < filters.Count; i++)
            {
                var filter = filters[i];
                // Invalid indexes are reported by SegmentFilter.TryCreate.
                if (filter.FieldIndex < 0 || filter.FieldIndex >= readerSchema.Fields.Count) continue;
                var field = readerSchema.Fields[filter.FieldIndex];
                // Keys hold handles: other kinds (of the reader's schema) can't be compared with them.
                if (field.Kind != LogFieldKind.Handle) continue;
                int keyField = Array.IndexOf(config.Fields, field.Name);
                if (keyField < 0) continue;
                prefilter.keyFields.Add(keyField);
                if (filter.Source == null && filter.SourcePredicate == null)
                {
                    prefilter.minValues.Add(filter.Value);
                    prefilter.maxValues.Add(filter.MaxValue);
                    prefilter.handleSets.Add(null);
                }
                else
                {
                    prefilter.minValues.Add(0);
                    prefilter.maxValues.Add(ulong.MaxValue);
                    prefilter.handleSets.Add(handles.GetHandles(i, field.Name));
                }
            }
            return prefilter;
        }

        public bool Matches(in LogKey key)
        {
            if (typeId.HasValue && key.Type != typeId.Value) return false;
            if (typeIds != null && !Contains(typeIds, key.Type)) return false;
            for (int i = 0; i < keyFields.Count; i++)
            {
                ulong handle = key.GetHandle(keyFields[i]);
                if (handle < minValues[i] || handle > maxValues[i]) return false;
                if (handleSets[i] != null && Array.BinarySearch(handleSets[i], handle) < 0) return false;
            }
            return true;
        }
    }

    /// <summary>Keys of one segment: from its key file, or scanned from its index.</summary>
    private sealed class SegmentKeys
    {
        public SegmentKeys(Dictionary<LogKey, LogKeyRange> keys, bool linked, bool scanned)
        {
            Keys = keys;
            Linked = linked;
            Scanned = scanned;
        }

        public Dictionary<LogKey, LogKeyRange> Keys { get; }
        /// <summary><see cref="LogKeyRange.Previous"/> is set (linked key file).</summary>
        public bool Linked { get; }
        /// <summary>Scanned by this query: the ranges skip entries deleted before (a key file's ranges may refer to deleted entries).</summary>
        public bool Scanned { get; }
    }

    private enum ResolveMode : byte
    {
        Normal,
        // Scan the start segment up to the reference time (its hint referred to a deleted entry).
        Exact,
        // The key has no entry in the start segment (its scanned entry was deleted meanwhile).
        Skip
    }

    private readonly struct PendingKey
    {
        public PendingKey(LogKey key, uint sequence, ResolveMode mode)
        {
            Key = key;
            Sequence = sequence;
            Mode = mode;
        }

        public LogKey Key { get; }
        public uint Sequence { get; }
        public ResolveMode Mode { get; }
    }

    private readonly struct KeyCandidate
    {
        public KeyCandidate(LogKey key, uint sequence, uint index, bool verified)
        {
            Key = key;
            Sequence = sequence;
            Index = index;
            Verified = verified;
        }

        public LogKey Key { get; }
        /// <summary>Segment of the candidate entry; 0 for the retired value.</summary>
        public uint Sequence { get; }
        public uint Index { get; }
        /// <summary>Found by scanning undeleted entries; otherwise a hint that may refer to a deleted entry.</summary>
        public bool Verified { get; }
    }

    /// <summary>
    /// One latest query. Each key is resolved by walking its segments newest first: the unmerged segments (above the state's covered
    /// sequence, by their key files or index scans), then the state's newest segment of the key and the back-links of the key files,
    /// down to the retired values. The candidate entries are then read per segment in runs, verified (not deleted meanwhile) and filtered.
    /// Keys whose candidate turned out to be deleted are resolved again. Used by one thread.
    /// </summary>
    private sealed class LatestRun : IDisposable
    {
        private const int ScanChunkBytes = 64 * 1024;
        private readonly LogReader reader;
        private readonly LogQuery query;
        private readonly long at;
        private readonly ushort? typeId;
        private readonly LogKeyStateFile state;
        private readonly LogKeyConfig config;
        private readonly uint[] sequences;
        private readonly uint covered;
        private readonly HandleResolver handleResolver;
        private readonly Dictionary<uint, SegmentHandle> handles = new Dictionary<uint, SegmentHandle>();
        private readonly Dictionary<uint, SegmentKeys> segmentKeys = new Dictionary<uint, SegmentKeys>();
        private readonly Dictionary<uint, Dictionary<LogKey, LogKeyRange>> exactKeys = new Dictionary<uint, Dictionary<LogKey, LogKeyRange>>();
        private readonly List<KeyValuePair<LogIndexSchema, LogKeyMapping>> mappings = new List<KeyValuePair<LogIndexSchema, LogKeyMapping>>();
        private readonly List<KeyValuePair<LogIndexSchema, SegmentFilter>> filters = new List<KeyValuePair<LogIndexSchema, SegmentFilter>>();
        private LogRetiredValuesFile retired;
        private bool retiredLoaded, retiredReloaded;
        private byte[] scanBuffer = Array.Empty<byte>();
        private IndexCursor cursor;
        private readonly long expiryLimit;

        public LatestRun(LogReader reader, LogQuery query, long at, ushort? typeId, LogKeyStateFile state, uint[] sequences)
        {
            this.reader = reader;
            this.query = query;
            this.at = at;
            this.typeId = typeId;
            this.state = state;
            config = state.Config;
            covered = state.Covered;
            this.sequences = sequences;
            handleResolver = HasSourceFilters(query) ? new HandleResolver(reader, query) : null;
            // Latest entries older than this are expired (LogKeyStatePolicy.MaxAge); the reference time is now if none was given.
            expiryLimit = state.MaxAgeTicks > 0 ? (at >= DateTime.MaxValue.Ticks ? DateTime.UtcNow.Ticks : at) - state.MaxAgeTicks : long.MinValue;
        }

        private uint FirstSequence => sequences.Length > 0 ? sequences[0] : uint.MaxValue;
        private uint LastSequence => sequences.Length > 0 ? sequences[sequences.Length - 1] : 0;

        public void Execute(LatestCollector collector, CancellationToken cancellationToken)
        {
            var prefilter = KeyPrefilter.Create(reader.Schema, query, config, typeId, handleResolver);
            var retiredValues = GetRetired(false);
            var pending = new List<PendingKey>();
            var seen = new HashSet<LogKey>();
            // Walks start at the newest unmerged segment, if any.
            uint top = LastSequence > covered ? LastSequence : 0;

            for (int i = sequences.Length - 1; i >= 0 && sequences[i] > covered; i--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var keys = GetSegmentKeys(sequences[i]);
                if (keys == null) continue;
                foreach (var key in keys.Keys.Keys) AddKey(key);
            }
            foreach (var key in state.Entries.Keys) AddKey(key);
            if (retiredValues != null)
            {
                foreach (var key in retiredValues.Entries.Keys) AddKey(key);
            }

            void AddKey(LogKey key)
            {
                if (!seen.Add(key) || !prefilter.Matches(key) || !MayExistAt(key, retiredValues)) return;
                pending.Add(new PendingKey(key, top != 0 ? top : StateNewest(key), ResolveMode.Normal));
            }

            var bySegment = new Dictionary<uint, List<KeyCandidate>>();
            var retiredCandidates = new List<LogRetiredValue>();
            var failed = new List<PendingKey>();
            while (pending.Count > 0)
            {
                foreach (var key in pending)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var candidate = Resolve(key);
                    if (candidate.Sequence == 0)
                    {
                        var value = GetRetiredValue(key.Key);
                        if (value != null) retiredCandidates.Add(value);
                        continue;
                    }
                    if (!bySegment.TryGetValue(candidate.Sequence, out var list)) bySegment[candidate.Sequence] = list = new List<KeyCandidate>();
                    list.Add(candidate);
                }
                pending.Clear();
                foreach (var pair in bySegment)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CollectSegment(pair.Key, pair.Value, collector, failed);
                }
                bySegment.Clear();
                pending.AddRange(failed);
                failed.Clear();
            }
            foreach (var value in retiredCandidates) CollectRetired(value, collector);
        }

        // False if the key has no entry at or before the reference time: its oldest known entry is newer.
        private bool MayExistAt(in LogKey key, LogRetiredValuesFile retiredValues)
        {
            if (!state.Entries.TryGetValue(key, out var entry) || entry.OldestTicks <= at) return true;
            // A rebuilt state doesn't know the retired values.
            return retiredValues != null && retiredValues.Entries.TryGetValue(key, out var value) && value.Ticks <= at;
        }

        private uint StateNewest(in LogKey key) => state.Entries.TryGetValue(key, out var entry) ? entry.Newest.SegmentSequence : 0;

        /// <summary>Finds the latest entry of the key at the reference time; sequence 0 means the retired value.</summary>
        private KeyCandidate Resolve(PendingKey pending)
        {
            var key = pending.Key;
            uint sequence = pending.Sequence;
            var mode = pending.Mode;
            while (true)
            {
                if (sequence == 0 || sequence < FirstSequence) return new KeyCandidate(key, 0, 0, false);
                if (GetHandle(sequence) == null)
                {
                    // Removed by retention meanwhile: its values were retired before.
                    GetRetired(true);
                    sequence = Previous(key, sequence, default, false);
                    mode = ResolveMode.Normal;
                    continue;
                }
                if (mode == ResolveMode.Normal)
                {
                    // The state's newest entry of the key is its latest one if it isn't newer than the reference time.
                    if (sequence <= covered && state.Entries.TryGetValue(key, out var entry) && entry.Newest.SegmentSequence == sequence && entry.NewestTicks <= at)
                        return new KeyCandidate(key, sequence, entry.Newest.EntryIndex, false);
                    var keys = GetSegmentKeys(sequence);
                    if (!keys.Keys.TryGetValue(key, out var range))
                    {
                        sequence = Previous(key, sequence, default, false);
                        continue;
                    }
                    if (range.FirstTicks > at)
                    {
                        sequence = Previous(key, sequence, range, keys.Linked);
                        continue;
                    }
                    if (range.LastTicks <= at) return new KeyCandidate(key, sequence, range.LastIndex, keys.Scanned);
                }
                if (mode != ResolveMode.Skip && GetExactKeys(sequence).TryGetValue(key, out var exact)) return new KeyCandidate(key, sequence, exact.LastIndex, true);
                var segment = GetSegmentKeys(sequence);
                bool known = segment.Keys.TryGetValue(key, out var hint);
                sequence = Previous(key, sequence, hint, known && segment.Linked);
                mode = ResolveMode.Normal;
            }
        }

        /// <summary>The next older segment that may contain the key.</summary>
        private uint Previous(in LogKey key, uint sequence, LogKeyRange range, bool linked)
        {
            if (sequence > covered) return sequence - 1 > covered ? sequence - 1 : StateNewest(key);
            if (linked) return range.Previous;
            return sequence - 1;
        }

        private SegmentHandle GetHandle(uint sequence)
        {
            if (handles.TryGetValue(sequence, out var handle)) return handle;
            handle = reader.AcquireHandle(sequence);
            handles[sequence] = handle;
            return handle;
        }

        // Must only be called for existing segments (GetHandle not null), except while collecting the initial keys.
        private SegmentKeys GetSegmentKeys(uint sequence)
        {
            if (segmentKeys.TryGetValue(sequence, out var keys)) return keys;
            var handle = GetHandle(sequence);
            if (handle == null) return null;
            if (sequence == LastSequence) keys = new SegmentKeys(reader.GetActiveKeys(handle, config, GetMapping(handle.Schema)), false, false);
            else
            {
                var file = TryLoadKeyFile(handle.KeyFilePath);
                if (file != null && file.Sequence == sequence && file.LogId == state.LogId && config.Equals(file.Config)) keys = new SegmentKeys(file.Entries, file.Linked, false);
                else
                {
                    var scanned = ScanKeys(handle, DateTime.MaxValue.Ticks);
                    if (at >= DateTime.MaxValue.Ticks) exactKeys[sequence] = scanned;
                    keys = new SegmentKeys(scanned, false, true);
                }
            }
            segmentKeys[sequence] = keys;
            return keys;
        }

        private static LogKeyFile TryLoadKeyFile(string path)
        {
            try
            {
                return LogKeyFile.TryLoad(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // E.g. being replaced by the maintenance (linking): the index is scanned instead.
                return null;
            }
        }

        private Dictionary<LogKey, LogKeyRange> GetExactKeys(uint sequence)
        {
            if (exactKeys.TryGetValue(sequence, out var keys)) return keys;
            keys = ScanKeys(GetHandle(sequence), at);
            exactKeys[sequence] = keys;
            return keys;
        }

        /// <summary>Key ranges of the undeleted entries of a segment up to the reference time.</summary>
        private Dictionary<LogKey, LogKeyRange> ScanKeys(SegmentHandle handle, long atTicks)
        {
            var keys = new Dictionary<LogKey, LogKeyRange>();
            var mapping = GetMapping(handle.Schema);
            if (mapping == null) return keys;
            uint count = handle.GetCount();
            uint end = count;
            if (atTicks < DateTime.MaxValue.Ticks)
            {
                if (scanBuffer.Length < handle.SearchBufferSize) scanBuffer = new byte[handle.SearchBufferSize];
                if (!handle.TryFindFirstAtOrAfter(new DateTime(atTicks + 1, DateTimeKind.Utc), count, scanBuffer, out end)) end = count;
            }
            reader.ScanKeyRanges(handle, mapping, 0, end, atTicks, keys, ref scanBuffer);
            return keys;
        }

        private LogKeyMapping GetMapping(LogIndexSchema schema)
        {
            foreach (var pair in mappings)
            {
                if (ReferenceEquals(pair.Key, schema)) return pair.Value;
            }
            var mapping = LogKeyMapping.TryCreate(schema, config);
            mappings.Add(new KeyValuePair<LogIndexSchema, LogKeyMapping>(schema, mapping));
            return mapping;
        }

        // Null if no entry of the schema can match.
        private SegmentFilter GetFilter(LogIndexSchema schema)
        {
            foreach (var pair in filters)
            {
                if (ReferenceEquals(pair.Key, schema)) return pair.Value;
            }
            SegmentFilter.TryCreate(reader.Schema, schema, query, typeId, handleResolver, out var filter);
            filters.Add(new KeyValuePair<LogIndexSchema, SegmentFilter>(schema, filter));
            return filter;
        }

        private LogRetiredValuesFile GetRetired(bool reload)
        {
            if (!retiredLoaded || (reload && !retiredReloaded))
            {
                retiredReloaded |= retiredLoaded && reload;
                retiredLoaded = true;
                retired = reader.LoadRetiredValues(state);
            }
            return retired;
        }

        private LogRetiredValue GetRetiredValue(in LogKey key)
        {
            var values = GetRetired(false);
            if (values == null || !values.Entries.TryGetValue(key, out var value)) return null;
            // Deleted or newer than the reference time: older values of removed segments are unknown.
            return value.Deleted || value.Ticks > at ? null : value;
        }

        /// <summary>Reads the candidate entries of one segment in runs; candidates that turned out to be deleted are added to <paramref name="failed"/>.</summary>
        private void CollectSegment(uint sequence, List<KeyCandidate> candidates, LatestCollector collector, List<PendingKey> failed)
        {
            var handle = GetHandle(sequence);
            if (handle == null)
            {
                foreach (var candidate in candidates) failed.Add(Retry(candidate));
                return;
            }
            candidates.Sort((x, y) => x.Index.CompareTo(y.Index));
            var schema = handle.Schema;
            var mapping = GetMapping(schema);
            var filter = GetFilter(schema);
            uint count = handle.GetCount();
            // Candidates closer than this are read in one run: reading the records in between is cheaper than another read.
            uint maxGap = (uint)Math.Max(16, ScanChunkBytes / schema.RecordSize);
            cursor ??= Interlocked.Exchange(ref reader.cachedCursor, null) ?? new IndexCursor();
            int i = 0;
            while (i < candidates.Count)
            {
                int j = i;
                while (j + 1 < candidates.Count && candidates[j + 1].Index - candidates[j].Index <= maxGap) j++;
                int k = i;
                uint start = candidates[i].Index;
                if (start < count)
                {
                    uint end = Math.Min(candidates[j].Index + 1, count);
                    cursor.Reset(handle, filter, start, end, count, false, j - i + 1);
                    if (cursor.NextRun())
                    {
                        while (k <= j && cursor.MoveNext())
                        {
                            uint index = cursor.EntryIndex;
                            while (k <= j && candidates[k].Index < index) failed.Add(Retry(candidates[k++]));
                            while (k <= j && candidates[k].Index == index)
                            {
                                cursor.Remaining = j - k + 1;
                                if (!Collect(candidates[k], handle, mapping, filter, collector)) failed.Add(Retry(candidates[k]));
                                k++;
                            }
                        }
                    }
                }
                // Beyond the index (e.g. truncated) or unreadable.
                for (; k <= j; k++) failed.Add(Retry(candidates[k]));
                i = j + 1;
            }
        }

        private static PendingKey Retry(KeyCandidate candidate) =>
            new PendingKey(candidate.Key, candidate.Sequence, candidate.Verified ? ResolveMode.Skip : ResolveMode.Exact);

        /// <summary>False if the candidate is no (longer a) valid entry of its key; otherwise collects it if it matches the filters.</summary>
        private bool Collect(KeyCandidate candidate, SegmentHandle handle, LogKeyMapping mapping, SegmentFilter filter, LatestCollector collector)
        {
            var schema = handle.Schema;
            var records = cursor.Records;
            int offset = cursor.Offset;
            if ((LogIndexRecordCodec.ReadFlags(schema, records, offset) & LogReservedFlags.Deleted) != 0) return false;
            if (mapping == null || !mapping.TryGetKey(records, offset, out var key) || !key.Equals(candidate.Key)) return false;
            long ticks = handle.Header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(records, offset)).Ticks;
            if (ticks > at) return false;
            // Dropped or expired: the key is omitted.
            if (IsOmitted(LogIndexRecordCodec.ReadFlags(schema, records, offset), ticks)) return true;
            // The latest entry of the key doesn't match: the key is omitted.
            if (filter == null || !filter.Matches(handle, records, offset)) return true;
            if (filter.NeedsVerification && !filter.VerifySources(cursor)) return true;
            collector.Add(cursor);
            return true;
        }

        private void CollectRetired(LogRetiredValue value, LatestCollector collector)
        {
            var schema = value.Schema;
            if (IsOmitted(LogIndexRecordCodec.ReadFlags(schema, value.IndexRecord, 0), value.Ticks)) return;
            var filter = GetFilter(schema);
            // No time bounds: the header isn't needed.
            if (filter == null || !filter.Matches(schema, null, value.IndexRecord, 0)) return;
            var info = new LogEntryInfo(value.Id, new DateTime(value.Ticks, DateTimeKind.Utc),
                LogIndexRecordCodec.ReadFlags(schema, value.IndexRecord, 0), LogIndexRecordCodec.ReadTypeId(schema, value.IndexRecord, 0));
            if (!filter.NeedsVerification && !collector.NeedsPayload)
            {
                collector.Add(info, default);
                return;
            }
            var record = new LogRecord { FieldSources = filter.NeedsVerification ? new string[schema.Fields.Count] : null };
            if (LogRecordFramer.TryRead(schema, value.Record, 0, value.Record.Length, ref record) != LogRecordReadStatus.Ok) return;
            if (filter.NeedsVerification && !filter.VerifySources(record.FieldSources)) return;
            collector.Add(info, record.Payload);
        }

        private bool IsOmitted(ulong flags, long ticks) => (flags & LogReservedFlags.KeyDropped) != 0 || ticks < expiryLimit;

        public void Dispose()
        {
            foreach (var handle in handles.Values) handle?.Release();
            handles.Clear();
            if (cursor != null)
            {
                cursor.Clear();
                Volatile.Write(ref reader.cachedCursor, cursor);
                cursor = null;
            }
        }
    }

    /// <summary>
    /// Keys of the newest segment (usually the writer's active one). The scan is cached and extended by the entries appended since,
    /// so repeated latest queries only read new index records. Deletions after the scan are detected when the candidates are read.
    /// </summary>
    private Dictionary<LogKey, LogKeyRange> GetActiveKeys(SegmentHandle handle, LogKeyConfig config, LogKeyMapping mapping)
    {
        uint sequence = handle.Header.SegmentSequence;
        uint count = handle.GetCount();
        var cached = Volatile.Read(ref activeKeyScan);
        bool reusable = cached != null && cached.Sequence == sequence && ReferenceEquals(cached.Schema, handle.Schema) && cached.Config.Equals(config) && cached.Count <= count;
        if (reusable && cached.Count == count) return cached.Keys;
        var keys = reusable ? new Dictionary<LogKey, LogKeyRange>(cached.Keys) : new Dictionary<LogKey, LogKeyRange>();
        uint first = reusable ? cached.Count : 0;
        byte[] buffer = null;
        if (mapping != null) ScanKeyRanges(handle, mapping, first, count, DateTime.MaxValue.Ticks, keys, ref buffer);
        Interlocked.CompareExchange(ref activeKeyScan, new ActiveKeyScan(sequence, handle.Schema, config, count, keys), cached);
        return keys;
    }

    /// <summary>Adds the keys of the undeleted entries [<paramref name="first"/>, <paramref name="end"/>) of a segment up to <paramref name="atTicks"/>.</summary>
    private void ScanKeyRanges(SegmentHandle handle, LogKeyMapping mapping, uint first, uint end, long atTicks, Dictionary<LogKey, LogKeyRange> keys, ref byte[] buffer)
    {
        var header = handle.Header;
        var schema = handle.Schema;
        int size = schema.RecordSize;
        int perRead = Math.Max(1, 64 * 1024 / size);
        if (buffer == null || buffer.Length < perRead * size) buffer = new byte[perRead * size];
        for (uint position = first; position < end;)
        {
            int n = (int)Math.Min(perRead, end - position);
            // Unreadable (damaged) records are skipped, like by queries.
            if (handle.ReadIndex(handle.HeaderSize + (long)position * size, buffer, n * size))
            {
                for (int i = 0; i < n; i++)
                {
                    int offset = i * size;
                    if ((LogIndexRecordCodec.ReadFlags(schema, buffer, offset) & LogReservedFlags.Deleted) != 0) continue;
                    long ticks = header.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(buffer, offset)).Ticks;
                    if (ticks > atTicks) continue;
                    if (mapping.TryGetKey(buffer, offset, out var key)) LogKeyRange.Track(keys, key, position + (uint)i, ticks);
                }
            }
            position += (uint)n;
        }
    }
}

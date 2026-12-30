using System.Collections.Generic;
using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Default file-based log writer. Exactly one writer per log folder (enforced via <see cref="WriterLockFileName"/>); any number of
/// <see cref="LogReader"/>s, also in other processes, may read concurrently.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The options are copied when the writer is created. Afterwards, policies can only be changed with <see cref="ChangeRotation"/>,
/// <see cref="ChangeFlush"/>, <see cref="ChangeRetention"/> and <see cref="ChangeMaintenance"/>. Options that contradict an existing log are
/// rejected, unless <see cref="LogStorageOptions.UpdateExistingLog"/> is set.</item>
/// <item>On open, the current schema is persisted as <c>schema.def</c>; if the active segment was written with a different
/// schema, a new segment is started (the schema only changes at rollover).</item>
/// <item>Append order: resolve payload type, append new type ids to <c>types.map</c>, write the segment record,
/// then the index record. All encoding and validation happens before anything is written.</item>
/// <item>The index timestamp is forced monotonic (never smaller than the previous entry) so time queries can binary search;
/// the full record header keeps the original timestamp.</item>
/// <item>Values of <see cref="LogFieldKind.Ascending"/> / <see cref="LogFieldKind.Descending"/> fields keep their order across the log
/// (clamped or rejected, see <see cref="LogStorageOptions.MonotonicFieldViolation"/>), so readers can binary search them.</item>
/// <item>Tail recovery on open: torn index records are truncated and segment records without index record are indexed again, which requires
/// a full record header (otherwise they are truncated; not possible in <see cref="LogHeaderMode.None"/>, where record lengths are not
/// stored). Missing and damaged index files are rebuilt from the segment files the same way (see <see cref="LogStorageOptions.VerifyIndexes"/>).</item>
/// <item><see cref="AppendAsync{T}"/> uses group commit: entries are queued and written by a background flush loop,
/// which writes all queued entries and flushes once per batch (see <see cref="LogFlushPolicy"/>).
/// Ordering between synchronous and queued asynchronous appends is not guaranteed.</item>
/// <item>With zone maps enabled, each rollover appends a summary of the closed segment to <c>segments.sum</c>
/// (see <see cref="LogSegmentSummaryFile"/>), so readers can skip whole segments without opening them.</item>
/// <item><see cref="LogFieldKind.Handle"/> fields intern their source values in the log's lookup table (<c>handles.tbl</c>,
/// see <see cref="LogHandleTableFile"/>). Null and empty sources are stored as handle 0. Values whose handle doesn't fit the field
/// are stored as the overflow handle (the field's max value); readers verify those against the record header.</item>
/// <item>Secure delete (<see cref="LogMaintenancePolicy.SecureDelete"/>): a delete journals the entry id in <c>zeroing.jnl</c>, sets the
/// deleted flag, zeroes the segment record and removes the journal; an interrupted zeroing is completed on open.</item>
/// <item><see cref="TryDeleteManyAsync"/> deletes several entries with one pass per segment.</item>
/// <item>Compression (<see cref="LogMaintenancePolicy.CompressAfter"/>): closed segment files are replaced by block-wise compressed files
/// (see <see cref="LogCompressedSegment"/>) in the background or via <see cref="RunMaintenanceAsync"/>, without blocking appends. The active
/// segment is never compressed. Interrupted compressions are cleaned up on open. With <see cref="LogMaintenancePolicy.CompactClosedSegments"/>
/// (default) the records of deleted entries are zeroed in the compressed file (compaction; ids stay stable).</item>
/// <item>Retention (<see cref="LogStorageOptions.Retention"/>): the oldest closed segments exceeding the age, count or total size limit are
/// removed in the same maintenance, index file first; readers that have them open keep reading them. Leftovers of interrupted removals are
/// deleted on open. With <see cref="LogRetentionPolicy.ArchiveDirectory"/> they are moved into an archive folder (readable with
/// <see cref="LogReader"/>) instead.</item>
/// <item>Segment events (<see cref="SegmentEvents"/>): completed compressions, recompactions, deletions and archivings are published as
/// <see cref="LogSegmentEvent"/> messages, e.g. to move archived files to remote storage.</item>
/// <item>Snapshots (<see cref="CreateSnapshotAsync"/>): consistent copies of the log while appends continue.</item>
/// <item>Key state (<see cref="LogStorageOptions.KeyState"/>): the writer tracks the keys of the active segment in memory and writes a key
/// file per closed segment at rollover; the maintenance merges them into <c>keys.state</c>, and retention keeps the latest value of each key
/// of removed segments in <c>keys.retired</c>. Readers query the latest value per key with <see cref="LogReader.QueryLatestAsync{T}"/>.
/// Keys are dropped with <see cref="DropKey{T}(T)"/> or expire (<see cref="LogKeyStatePolicy.MaxAge"/>).</item>
/// </list>
/// Thread-safe; operations are serialized.
/// </remarks>
public sealed partial class LogWriter : ILogWriter
{
    private readonly MicroLock writeLock = new MicroLock();
    // Own copy, see LogWriter.Options.cs.
    private readonly LogStorageOptions options;
    private readonly string directory;
    // Current directory when the log was opened; relative archive paths refer to it.
    private readonly string baseDirectory;
    private readonly LogIndexSchema schema;
    private readonly Guid logId;
    private readonly LogEntryMetadata metadata;
    private readonly ulong[] fieldValues;
    private readonly byte[] indexBuffer;
    private readonly MemoryStream payloadStream = new MemoryStream();
    private readonly LogSegmentListChanges.Counter segmentListChanges;
    private byte[] recordBuffer = new byte[256];

    private const int StreamBufferSize = 64 * 1024;

    private FileStream segmentStream;
    private FileStream indexStream;
    private LogIndexFileHeader activeHeader;
    private long indexHeaderSize;
    // Tracked append offsets: querying FileStream.Length or setting Position flushes its write buffer,
    // so both streams are kept positioned at their end and these fields are authoritative.
    private long segmentEnd;
    private long indexEnd;
    // Index records before this offset are written to the file for sure (a lower bound), see FlushFullIndexBuffer.
    private long indexFlushedEnd;
    private uint entryCount;
    private DateTime lastTimestamp;
    // Wall-clock creation time of the active segment, used for age-based rollover (BaseTime may be historic).
    private DateTime segmentCreatedUtc;
    private bool disposed;

    /// <summary>
    /// Opens or creates the log in <paramref name="directory"/>. An existing log keeps its schema and key state if they aren't configured. Payload
    /// types with flags, fields or an own codec can be registered in the options or later in <see cref="PayloadTypes"/>; other types are stored as JSON.
    /// </summary>
    /// <param name="directory">Folder of the log, absolute or relative to the current directory; created if missing.</param>
    /// <param name="configure">Changes the default options, e.g. <c>options => options.Retention.MaxAge = TimeSpan.FromDays(30)</c>. Optional.</param>
    /// <exception cref="ArgumentException">
    /// The directory or the options are invalid, or the options contradict the existing log (see <see cref="LogStorageOptions.UpdateExistingLog"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">Another writer (of this or another process) has the log open; see <see cref="WriterLockFileName"/>.</exception>
    public LogWriter(string directory, Action<LogStorageOptions> configure = null) : this(BuildOptions(directory, configure))
    {
    }

    private static LogStorageOptions BuildOptions(string directory, Action<LogStorageOptions> configure)
    {
        var options = new LogStorageOptions { Directory = directory };
        configure?.Invoke(options);
        return options;
    }

    /// <summary>Opens or creates the log described by <paramref name="options"/>, with its <see cref="LogStorageOptions.PayloadTypes"/>.</summary>
    /// <param name="options">Log configuration; copied, so later changes have no effect. Use separate options for each log.</param>
    /// <exception cref="ArgumentException">
    /// The options are invalid or contradict the existing log (see <see cref="LogStorageOptions.UpdateExistingLog"/>), the payload types don't fit
    /// the schema, or the archive folder holds another log.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another writer (of this or another process) has the log open; see <see cref="WriterLockFileName"/>.</exception>
    public LogWriter(LogStorageOptions options) : this(options, (options ?? throw new ArgumentNullException(nameof(options))).PayloadTypes)
    {
    }

    /// <summary>Opens or creates the log described by <paramref name="options"/> with other payload types than those of the options.</summary>
    /// <param name="options">Log configuration; copied. If its schema is set, it must equal the schema of <paramref name="payloadTypes"/>.</param>
    /// <param name="payloadTypes">
    /// Payload types of the log, used instead of <see cref="LogStorageOptions.PayloadTypes"/>. Use a separate registry for each log: the
    /// writer takes over the type ids stored in the log.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The options are invalid or contradict the existing log (see <see cref="LogStorageOptions.UpdateExistingLog"/>), the payload types don't fit
    /// the schema or are used by another log with other type ids, or the archive folder holds another log.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another writer (of this or another process) has the log open; see <see cref="WriterLockFileName"/>.</exception>
    public LogWriter(LogStorageOptions options, LogPayloadTypeRegistry payloadTypes)
    {
        // The parameter is replaced as well, so nothing below uses the caller's object.
        this.options = options = (options ?? throw new ArgumentNullException(nameof(options))).Copy();
        PayloadTypes = payloadTypes ?? throw new ArgumentNullException(nameof(payloadTypes));
        if (string.IsNullOrWhiteSpace(options.Directory)) throw new ArgumentException("Directory must be set.", nameof(options));
        if (options.ExplicitSchema != null && !payloadTypes.IsSchemaPreliminary && !LogIndexSchemaCodec.AreEqual(options.ExplicitSchema, payloadTypes.Schema))
            throw new ArgumentException("The payload types must be registered for the schema of the options.", nameof(payloadTypes));

        // Resolved once, so a later change of the current directory has no effect.
        directory = Path.GetFullPath(options.Directory);
        baseDirectory = System.IO.Directory.GetCurrentDirectory();
        ValidateZoneMapBlockSize(options.ZoneMapBlockSize);
        ValidateMaintenance(options.Maintenance, nameof(options));
        ValidateRetention(options.Retention, nameof(options));

        System.IO.Directory.CreateDirectory(directory);
        writerLock = AcquireWriterLock(directory);
        segmentListChanges = LogSegmentListChanges.Get(directory);
        try
        {
            logId = LogSchemaFile.TryLoad(directory, out var storedSchema, out var storedId) ? storedId : Guid.NewGuid();
            CheckSchemaMatchesLog(options.ExplicitSchema ?? (payloadTypes.IsSchemaPreliminary ? null : payloadTypes.Schema), storedSchema);
            CheckArchiveBelongsToLog(options.Retention, nameof(options));
            ResolveKeyState();
            var persistedTypes = LogPayloadTypeMap.Load(directory);
            persistedTypeCount = persistedTypes.Count;
            payloadTypes.AttachToLog(options.ExplicitSchema ?? storedSchema ?? payloadTypes.Schema, persistedTypes);

            schema = payloadTypes.Schema;
            sourceCache = LogRecordFramer.CreateSourceCache(schema);
            metadata = new LogEntryMetadata(schema);
            fieldValues = new ulong[schema.Fields.Count];
            indexBuffer = new byte[schema.RecordSize];
            InitKeyState();
            InitMonotonicFields();
            InitHandleFields();

            if (storedSchema == null || !LogIndexSchemaCodec.AreEqual(storedSchema, schema)) LogSchemaFile.Write(directory, schema, logId);

            OpenActiveSegment(storedSchema);
            RecoverCompressedSegments();
            RecoverRemovedSegments();
            AtomicFile.TryDelete(SummaryFilePath + AtomicFile.TempExtension);
            ReplayZeroingJournal();
            OpenKeyState();
        }
        catch
        {
            CloseStreams();
            CloseHandleTable();
            writerLock.Dispose();
            throw;
        }
        StartMaintenance();
    }

    /// <summary>File in the log folder that the active writer holds open exclusively, see <see cref="LogWriter(LogStorageOptions)"/>.</summary>
    public const string WriterLockFileName = "writer.lock";

    // Held open with FileShare.None for the writer's lifetime. The OS releases it when the process ends, even after a crash,
    // so a stale file never blocks a new writer. On Unix .NET maps FileShare.None to an exclusive advisory lock (flock).
    private readonly FileStream writerLock;

    private static FileStream AcquireWriterLock(string directory)
    {
        try
        {
            return new FileStream(Path.Combine(directory, WriterLockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException($"The log in '{directory}' is already opened by another {nameof(LogWriter)} (in this or another process). A log supports a single writer and any number of readers.", e);
        }
    }

    /// <inheritdoc/>
    public LogIndexSchema Schema => schema;

    /// <inheritdoc/>
    public LogPayloadTypeRegistry PayloadTypes { get; }

    /// <summary>Folder of the log (absolute path).</summary>
    public string Directory => directory;

    /// <summary>Id of the log, persisted in <c>schema.def</c> and every index header.</summary>
    public Guid LogId => logId;

    /// <summary>Sequence number of the active segment.</summary>
    public uint ActiveSegmentSequence
    {
        get { using (writeLock.Lock()) return activeHeader.SegmentSequence; }
    }

    /// <inheritdoc/>
    public LogEntryId Append<T>(T payload)
    {
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            return AppendAsActualType(payload, true, DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Appends multiple entries under a single lock acquisition and flushes once at the end,
    /// which is considerably faster than calling <see cref="Append{T}(T)"/> per entry.
    /// </summary>
    /// <remarks>
    /// Not atomic: if an entry fails (e.g. validation), all previously appended entries of the batch stay written
    /// and are flushed before the exception is rethrown. The failing entry leaves no partial record.
    /// <paramref name="payloads"/> is enumerated on the calling thread while the write lock is held: lazy enumerables
    /// block other writers for their whole enumeration, and an exception thrown by the enumeration behaves like a failing entry.
    /// Materialize expensive or blocking sources first.
    /// </remarks>
    /// <param name="payloads">Payloads to append in order.</param>
    /// <returns>Ids of the appended entries in input order.</returns>
    public List<LogEntryId> AppendMany<T>(IEnumerable<T> payloads)
    {
        if (payloads == null) throw new ArgumentNullException(nameof(payloads));
        var ids = payloads is ICollection<T> collection ? new List<LogEntryId>(collection.Count) : new List<LogEntryId>();
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            try
            {
                LogPayloadType<T> payloadType = null;
                DateTime now = DateTime.UtcNow;
                foreach (var payload in payloads) ids.Add(AppendAsActualType(payload, false, ref payloadType, now));
            }
            finally
            {
                if (ids.Count > 0) FlushStreams();
            }
        }
        return ids;
    }

    /// <summary>Asynchronous variant of <see cref="AppendMany{T}(IEnumerable{T})"/>.</summary>
    /// <remarks>
    /// Queued as a single item for the background flush loop; all entries are written within one batch.
    /// Cancellation before writing started drops all entries; afterwards all are written.
    /// An <see cref="IReadOnlyList{T}"/> (e.g. array, List) is used without copying and must not be modified until the task completes;
    /// other enumerables are enumerated immediately on the calling thread into a pooled snapshot.
    /// </remarks>
    public Task<List<LogEntryId>> AppendManyAsync<T>(IEnumerable<T> payloads, CancellationToken cancellationToken = default)
    {
        if (payloads == null) throw new ArgumentNullException(nameof(payloads));
        return EnqueueAppendMany(payloads, cancellationToken);
    }

    /// <summary>Appends the payload with the definition of its actual type (see <see cref="LogPayloadTypeRegistry.GetOrRegisterActual{T}"/>).</summary>
    /// <param name="payload">Payload to append.</param>
    /// <param name="flush">Flushes the streams after writing.</param>
    /// <param name="declaredType">Definition of <typeparamref name="T"/>; resolved when it is needed first, batch callers keep it for all entries.</param>
    /// <param name="now">See <see cref="AppendLocked{T}"/>.</param>
    /// <param name="reservedFlags">See <see cref="AppendLocked{T}"/>.</param>
    private LogEntryId AppendAsActualType<T>(T payload, bool flush, ref LogPayloadType<T> declaredType, DateTime now, ulong reservedFlags = 0)
    {
        if (DeclaredType<T>.IsFinal || payload == null || payload.GetType() == typeof(T))
            return AppendLocked(payload, flush, declaredType ??= ResolvePayloadType<T>(), now, reservedFlags);
        return ResolveActualPayloadType<T>(payload.GetType()).AppendTo(this, payload, flush, now, reservedFlags);
    }

    private LogEntryId AppendAsActualType<T>(T payload, bool flush, DateTime now, ulong reservedFlags = 0)
    {
        LogPayloadType<T> declaredType = null;
        return AppendAsActualType(payload, flush, ref declaredType, now, reservedFlags);
    }

    // Single-entry cache of the last used payload type: consecutive appends of the same type skip the registry lookup.
    // Registered types are never removed, so a cached type stays valid. Only accessed under writeLock.
    private LogPayloadType lastPayloadType;

    private readonly LogSourceEncodingCache sourceCache;

    private LogPayloadType<T> ResolvePayloadType<T>()
    {
        if (lastPayloadType is LogPayloadType<T> cached) return cached;
        var payloadType = PayloadTypes.GetOrRegister<T>();
        RememberPayloadType(payloadType);
        return payloadType;
    }

    private LogPayloadType ResolveActualPayloadType<T>(Type actualType)
    {
        // An implicit type may be replaced by the declared one, so only explicit types are taken from the cache.
        var cached = lastPayloadType;
        if (cached != null && !cached.IsImplicit && cached.PayloadType == actualType) return cached;
        var payloadType = PayloadTypes.GetOrRegisterActual<T>(actualType);
        RememberPayloadType(payloadType);
        return payloadType;
    }

    private void RememberPayloadType(LogPayloadType payloadType)
    {
        // A new type id must be persisted before the first entry referencing it.
        if (PayloadTypes.TypeMap.Count != persistedTypeCount) WriteTypeMap();
        lastPayloadType = payloadType;
    }

    // Entries of types.map. Not taken from TypeMap.IsDirty, which another log using the same registry may have reset.
    private int persistedTypeCount;

    private void WriteTypeMap()
    {
        // Read before writing: a type registered meanwhile is written the next time.
        int count = PayloadTypes.TypeMap.Count;
        PayloadTypes.TypeMap.Write(directory);
        persistedTypeCount = count;
    }

    /// <param name="payload">Payload to append.</param>
    /// <param name="flush">Flushes the streams after writing.</param>
    /// <param name="payloadType">Definition used to encode the payload and derive its metadata.</param>
    /// <param name="now">Wall-clock time; batch callers pass one value for all entries (fallback timestamp and age-based rollover).</param>
    /// <param name="reservedFlags">Reserved flags to set; only <see cref="LogReservedFlags.KeyDropped"/>, which requires a keyed entry.</param>
    internal LogEntryId AppendLocked<T>(T payload, bool flush, LogPayloadType<T> payloadType, DateTime now, ulong reservedFlags = 0)
    {
        metadata.Clear();
        payloadType.Extract(payload, now, metadata);

        payloadStream.SetLength(0);
        payloadType.Codec.Encode(payload, payloadStream);
        var payloadSegment = new ByteSegment(payloadStream.GetBuffer(), 0, (int)payloadStream.Length);

        for (int i = 0; i < fieldValues.Length; i++)
        {
            var field = schema.Fields[i];
            var kind = field.Kind;
            fieldValues[i] = kind == LogFieldKind.Hash ? LogFieldHash.Compute(metadata.GetSource(i), field.MaxValue)
                : kind == LogFieldKind.Handle ? GetHandle(i, metadata.GetSource(i), field.MaxValue)
                : metadata.GetValue(i);
        }
        if (monotonicFields.Length != 0) ApplyMonotonicOrder();
        // Rejects entries with an overflowed key field before anything is written.
        bool keyed = TryGetAppendKey(out var key);
        if (reservedFlags != 0)
        {
            if (!keyed) throw new ArgumentException("The payload has no key (all key fields must be set).", nameof(payload));
            metadata.Flags |= reservedFlags;
        }

        DateTime timestamp = metadata.Timestamp.ToUniversalTime();
        if (timestamp < lastTimestamp) timestamp = lastTimestamp;

        long recordLength = LogRecordFramer.GetRecordLength(schema, metadata, payloadSegment.Count, sourceCache);
        if (NeedsRollover(now, timestamp, recordLength)) StartNewSegment(now);
        // An empty segment adopts the first entry's timestamp as base time, so older (e.g. imported) timestamps are kept.
        if (entryCount == 0 && timestamp != activeHeader.BaseTime) RewriteHeader(timestamp);
        if (timestamp < activeHeader.BaseTime) timestamp = activeHeader.BaseTime;

        // Encode everything first: a validation error must not leave a partial record on disk.
        long position = segmentEnd;
        LogIndexRecordCodec.Write(schema, indexBuffer, 0, activeHeader.ToTimeOffset(timestamp), (ulong)position, metadata.Flags, metadata.TypeId, fieldValues);
        if (recordBuffer.Length < recordLength) recordBuffer = new byte[Math.Max(recordLength, recordBuffer.Length * 2L)];
        int written = LogRecordFramer.Write(schema, recordBuffer, 0, metadata, payloadSegment, recordLength, sourceCache);

        try
        {
            segmentStream.Write(recordBuffer, 0, written);
            if (indexEnd + indexBuffer.Length - indexFlushedEnd > StreamBufferSize) FlushFullIndexBuffer();
            indexStream.Write(indexBuffer, 0, indexBuffer.Length);
            if (flush) FlushStreams();
        }
        catch
        {
            TryTruncate(segmentStream, position);
            TryTruncate(indexStream, indexEnd);
            throw;
        }
        segmentEnd = position + written;
        indexEnd += indexBuffer.Length;
        // Only records that were written successfully are summarized.
        if (zoneMapBuilder != null) AddToZoneMap(flush);
        if (monotonicFields.Length != 0) RememberMonotonicValues();
        if (keyed) TrackAppendedKey(key, entryCount, timestamp);

        lastTimestamp = timestamp;
        return new LogEntryId(activeHeader.SegmentSequence, entryCount++);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Queued for group commit; the task completes after the batch containing the entry was written and flushed.
    /// Cancellation before the entry is written drops it and cancels the task; once writing started, the entry is written.
    /// </remarks>
    public Task<LogEntryId> AppendAsync<T>(T payload, CancellationToken cancellationToken = default)
    {
        return EnqueueAppend(payload, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns false if the entry does not exist or is already deleted. Waits for queued asynchronous appends first; cancellation
    /// applies to that wait, the delete itself is not interrupted. In secure-delete segments (see <see cref="LogMaintenancePolicy.SecureDelete"/>)
    /// the segment record is overwritten with zeros (spaces in text records), except its length information.
    /// </remarks>
    public async Task<bool> TryDeleteAsync(LogEntryId id, CancellationToken cancellationToken = default)
    {
        await DrainAsync(cancellationToken).ConfiguredAwait();
        cancellationToken.ThrowIfCancellationRequested();
        return DeleteEntries(new List<LogEntryId>(1) { id }) > 0;
    }

    /// <summary>
    /// Flags several entries as deleted. Much faster than calling <see cref="TryDeleteAsync"/> per entry if several of them are in the
    /// same closed segment: its files are opened, flushed and (secure delete in a compressed segment) rewritten only once.
    /// </summary>
    /// <remarks>
    /// Ids that don't exist or are already deleted are ignored; duplicates count once. Waits for queued asynchronous appends first;
    /// cancellation applies to that wait, the deletes themselves are not interrupted.
    /// Not atomic: if a segment fails (e.g. an IO error), the exception is thrown and entries of other segments may already be deleted;
    /// calling it again with the same ids deletes the remaining ones. Appends only wait while entries of the active segment are deleted.
    /// </remarks>
    /// <param name="ids">Ids in any order; enumerated immediately on the calling thread.</param>
    /// <param name="cancellationToken">Cancels waiting for queued appends.</param>
    /// <returns>Number of entries deleted by this call.</returns>
    public Task<int> TryDeleteManyAsync(IEnumerable<LogEntryId> ids, CancellationToken cancellationToken = default)
    {
        if (ids == null) throw new ArgumentNullException(nameof(ids));
        var sorted = new List<LogEntryId>(ids);
        SortDistinct(sorted);
        return DeleteManyAsync(sorted, cancellationToken);
    }

    private async Task<int> DeleteManyAsync(List<LogEntryId> ids, CancellationToken cancellationToken)
    {
        await DrainAsync(cancellationToken).ConfiguredAwait();
        cancellationToken.ThrowIfCancellationRequested();
        return DeleteEntries(ids);
    }

    /// <inheritdoc/>
    /// <remarks>Waits for queued asynchronous appends first.</remarks>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await DrainAsync(cancellationToken).ConfiguredAwait();
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            segmentStream.Flush(true);
            indexStream.Flush(true);
            FlushZoneMap(true);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Waits for queued asynchronous appends first. An empty active segment is kept (no-op).</remarks>
    public async Task RolloverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await DrainAsync(cancellationToken).ConfiguredAwait();
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            // Closed segments always have entries: readers rely on it (e.g. a missing types.map is only accepted for an empty log).
            if (entryCount == 0) return;
            StartNewSegment(DateTime.UtcNow);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Queued asynchronous appends are written before the files are closed; running maintenance is cancelled.</remarks>
    public void Dispose()
    {
        WritePendingOnDispose();
        StopMaintenance();
        // All locks: running closed-segment deletes and compressions finish before the files are released.
        using (maintenanceLock.Lock())
        using (deleteLock.Lock())
        using (writeLock.Lock())
        {
            if (disposed) return;
            disposed = true;
            CloseStreams();
            CloseHandleTable();
            payloadStream.Dispose();
            // Released last, so a new writer never sees files still being closed.
            writerLock.Dispose();
        }
    }

    private bool NeedsRollover(DateTime now, DateTime timestamp, long recordLength)
    {
        if (entryCount == 0) return false;
        if (entryCount == uint.MaxValue) return true;
        var rotation = options.Rotation;
        long position = segmentEnd;
        if (rotation?.MaxSegmentSize != null && position >= rotation.MaxSegmentSize.Value) return true;
        // Age is wall-clock time since creation, not since BaseTime: BaseTime follows the first entry's timestamp,
        // which may be historic (imports) and would otherwise force a rollover on every append.
        if (rotation?.MaxSegmentAge != null && now - segmentCreatedUtc >= rotation.MaxSegmentAge.Value) return true;
        // Hard format limits: 4-byte positions and the 4-byte time offset range.
        if (schema.PositionSize == LogPositionSize.Bytes4 && position > uint.MaxValue) return true;
        if (timestamp - activeHeader.BaseTime >= schema.MaxTimeRange) return true;
        return false;
    }

    private string FindLastIndexFile(out uint lastSequence)
    {
        lastSequence = 0;
        string lastIndexFile = null;
        foreach (var file in System.IO.Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern))
        {
            if (LogSegmentFiles.TryParseSequence(Path.GetFileName(file), out uint sequence) && (lastIndexFile == null || sequence > lastSequence))
            {
                lastSequence = sequence;
                lastIndexFile = file;
            }
        }
        return lastIndexFile;
    }

    /// <summary>
    /// Deletes an index file with an incomplete or damaged header if its segment file exists and is empty: the creation of the segment was interrupted,
    /// so nothing is lost. <see cref="CreateSegment"/> doesn't leave such files itself, but older versions and copies of a log folder can.
    /// </summary>
    private static bool TryDeleteIncompleteIndex(string indexFile)
    {
        var segmentFile = new FileInfo(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension));
        if (!segmentFile.Exists || segmentFile.Length != 0) return false;
        using (var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (!LogIndexFileHeader.IsDamaged(stream)) return false;
        }
        OptLog.WARNING()?.Build($"Deleting log index file '{indexFile}': the creation of its segment was interrupted.");
        File.Delete(indexFile);
        return true;
    }

    /// <summary>
    /// Deletes the files of a segment whose creation was interrupted before its index file was published. Does nothing if there is any other
    /// file or data in the segment file.
    /// </summary>
    private void DeleteUnpublishedSegment(uint sequence)
    {
        var files = new DirectoryInfo(directory).GetFiles(LogSegmentFiles.GetAllFilesSearchPattern(sequence));
        foreach (var file in files)
        {
            bool deletable = file.Name.EndsWith(LogSegmentFiles.SegmentExtension, StringComparison.Ordinal) ? file.Length == 0
                : file.Name.EndsWith(LogSegmentFiles.ZoneMapExtension, StringComparison.Ordinal)
                || file.Name.EndsWith(LogSegmentFiles.IndexExtension + AtomicFile.TempExtension, StringComparison.Ordinal);
            if (!deletable) return;
        }
        foreach (var file in files) TryDeleteFile(file.FullName);
    }

    private void OpenActiveSegment(LogIndexSchema storedSchema)
    {
        string lastIndexFile = FindLastIndexFile(out uint lastSequence);
        while (lastIndexFile != null && TryDeleteIncompleteIndex(lastIndexFile)) lastIndexFile = FindLastIndexFile(out lastSequence);
        RepairIndexes(storedSchema);
        lastIndexFile = FindLastIndexFile(out lastSequence);
        DeleteUnpublishedSegment(unchecked(lastSequence + 1));

        if (lastIndexFile == null)
        {
            DeleteSegmentSummaries();
            // Sequences restart: stale hints would point to new entries.
            TryDeleteFile(CompactionJournalPath);
            OpenHandleTable(null);
            CreateSegment(1, DateTime.UtcNow);
            return;
        }

        indexStream = new FileStream(lastIndexFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, StreamBufferSize);
        activeHeader = LogIndexFileHeader.Read(indexStream);
        indexHeaderSize = indexStream.Position;
        if (activeHeader.CompressedRecords)
            throw new InvalidDataException($"The index of the last segment '{lastIndexFile}' is compressed; the writer's active segment must be uncompressed.");
        segmentCreatedUtc = LogSegmentFiles.TryParseStartTime(Path.GetFileName(lastIndexFile), out var created) ? created : File.GetCreationTimeUtc(lastIndexFile);
        string segmentFile = Path.ChangeExtension(lastIndexFile, LogSegmentFiles.SegmentExtension);
        // OpenOrCreate below would create an empty segment file and recovery would then truncate the index.
        if (!File.Exists(segmentFile) && LogCompressedSegment.FindCompressedFile(segmentFile) != null)
            throw new InvalidDataException($"The last segment '{lastIndexFile}' is compressed; the writer's active segment must be uncompressed.");
        segmentStream = new FileStream(segmentFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, StreamBufferSize);
        Recover();
        OpenHandleTable(lastIndexFile);
        long unchangedEntries = RollForward();
        RecoverZoneMap(lastIndexFile, unchangedEntries);
        RestoreMonotonicValues();
        RestoreActiveKeys(lastIndexFile);
        StartNewSegmentIfSettingsChanged();
    }

    // Schema and secure delete are settings of a segment.
    private void StartNewSegmentIfSettingsChanged()
    {
        if (LogIndexSchemaCodec.AreEqual(activeHeader.Schema, schema) && activeHeader.SecureDelete == options.Maintenance.SecureDelete) return;
        // The only way to close an empty segment: readers then require the type map (see LogReader.HasEntries), so it must exist.
        if (entryCount == 0 && !File.Exists(Path.Combine(directory, LogPayloadTypeMap.FileName))) WriteTypeMap();
        StartNewSegment(DateTime.UtcNow);
    }

    /// <summary>
    /// Finds the last index record that points to a complete segment record and truncates the index behind it. The segment file is only
    /// truncated by <see cref="RollForward"/>, because it may contain records whose index records are lost.
    /// </summary>
    private void Recover()
    {
        var segmentSchema = activeHeader.Schema;
        int recordSize = segmentSchema.RecordSize;
        long count = (indexStream.Length - indexHeaderSize) / recordSize;
        long segmentLength = segmentStream.Length;
        long validSegmentLength = 0;
        var record = new byte[recordSize];
        var previous = new byte[recordSize];
        long lineEnd = segmentLength;

        while (count > 0)
        {
            ReadIndexRecord(indexStream, indexHeaderSize, recordSize, count - 1, record);
            long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, record, 0);
            if (segmentSchema.HeaderMode == LogHeaderMode.None)
            {
                // Record lengths are not stored; the segment end is the only bound.
                if (segmentSchema.Framing != LogRecordFraming.Text)
                {
                    if (position <= segmentLength)
                    {
                        validSegmentLength = segmentLength;
                        break;
                    }
                }
                // Text records end with a newline, so a torn last record is recognized; the one before it ends where the torn one starts.
                else if (IsBehindPrevious(position) && position < lineEnd)
                {
                    if (ReadByte(segmentStream, lineEnd - 1) == '\n')
                    {
                        validSegmentLength = lineEnd;
                        break;
                    }
                    lineEnd = position;
                }
            }
            else
            {
                long length = ReadRecordLength(segmentStream, segmentSchema, position, segmentLength);
                if (length >= 0 && IsBehindPrevious(position))
                {
                    validSegmentLength = position + length;
                    break;
                }
            }
            count--;
        }

        // A lost index record (zeros after a power loss) points to the first segment record.
        bool IsBehindPrevious(long position)
        {
            if (count <= 1) return true;
            ReadIndexRecord(indexStream, indexHeaderSize, recordSize, count - 2, previous);
            return LogIndexRecordCodec.ReadPosition(segmentSchema, previous, 0) < (ulong)position;
        }

        if (count > uint.MaxValue) throw new InvalidDataException("Index file contains too many entries.");
        long validIndexLength = indexHeaderSize + count * recordSize;
        if (indexStream.Length != validIndexLength) indexStream.SetLength(validIndexLength);
        entryCount = (uint)count;
        segmentEnd = validSegmentLength;
        indexEnd = validIndexLength;
        indexStream.Position = indexEnd;
    }

    private static int ReadByte(Stream stream, long position)
    {
        stream.Position = position;
        return stream.ReadByte();
    }

    private void RestoreLastTimestamp()
    {
        if (entryCount == 0) return;
        var record = new byte[activeHeader.Schema.RecordSize];
        ReadIndexRecord(indexStream, indexHeaderSize, record.Length, entryCount - 1, record);
        indexStream.Position = indexEnd;
        var last = activeHeader.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(record, 0));
        if (last > lastTimestamp) lastTimestamp = last;
    }

    /// <summary>Length of the segment record at <paramref name="position"/>, or -1 if there is no complete record.</summary>
    private static long ReadRecordLength(Stream stream, LogIndexSchema schema, long position, long segmentLength)
    {
        if (position < 0 || position >= segmentLength) return -1;
        int prefixSize = (int)Math.Min(LogRecordFramer.GetMaxLengthPrefixSize(schema), segmentLength - position);
        var header = new byte[prefixSize];
        stream.Position = position;
        if (!LogFileIO.TryReadExactly(stream, header, prefixSize)) return -1;
        if (!LogRecordFramer.TryGetPlausibleLength(schema, LogRecordFramer.GetMinMetaSize(schema), header, 0, prefixSize, out long length, out _)) return -1;
        if (position + length > segmentLength) return -1;
        // The end of a text record can be checked without its checksum (zeros after a power loss).
        if (schema.Framing == LogRecordFraming.Text && ReadByte(stream, position + length - 1) != '\n') return -1;
        return length;
    }

    private void StartNewSegment(DateTime now)
    {
        uint sequence = activeHeader.SegmentSequence + 1;
        if (sequence == 0) throw new InvalidOperationException("Segment sequence numbers are exhausted.");
        // Only the active segment is checked for lost table entries on open, so closed segments must be covered by the durable table.
        SyncHandleTable();
        // A rollover within a batch: creating the summary reads from the index stream, which writes its buffered records. Their segment data
        // must be in the file before, and the batch's final flush only reaches the new segment.
        segmentStream.Flush(options.Flush.FlushToDisk);
        indexStream.Flush(options.Flush.FlushToDisk);
        WriteFinalZoneMapEntry();
        // Before the next segment is created: readers that see the new segment also see the summary of this one.
        AppendSegmentSummary();
        WriteActiveKeyFile();
        CloseStreams();
        CreateSegment(sequence, now);
        // The closed segment may become due for compression.
        maintenanceSignal.Set();
    }

    private void CreateSegment(uint sequence, DateTime now)
    {
        var header = new LogIndexFileHeader(schema, sequence, now, options.Maintenance.SecureDelete, logId);
        string baseName = Path.Combine(directory, LogSegmentFiles.GetBaseName(sequence, now));
        // Segment file first: an index file without segment would be ambiguous on recovery.
        segmentStream = new FileStream(baseName + LogSegmentFiles.SegmentExtension, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, StreamBufferSize);
        CreateZoneMap(baseName, header);
        // The index file makes the segment visible, so it must never exist with an incomplete header.
        string indexFile = baseName + LogSegmentFiles.IndexExtension;
        var headerBytes = header.ToBytes();
        AtomicFile.Write(indexFile, headerBytes);
        // Virus scanners like to open new files right after they were closed.
        indexStream = FileRetry.Run(() => new FileStream(indexFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, StreamBufferSize));
        indexStream.Position = headerBytes.Length;
        activeHeader = header;
        indexHeaderSize = headerBytes.Length;
        segmentCreatedUtc = now;
        entryCount = 0;
        segmentEnd = 0;
        indexEnd = headerBytes.Length;
        indexFlushedEnd = indexEnd;
        // Lets readers of this process refresh their segment list without polling the file system.
        segmentListChanges.NotifyChanged();
    }

    private void RewriteHeader(DateTime baseTime)
    {
        var header = new LogIndexFileHeader(activeHeader.Schema, activeHeader.SegmentSequence, baseTime, activeHeader.SecureDelete, logId);
        var headerBytes = header.ToBytes();
        if (headerBytes.Length != indexHeaderSize) throw new InvalidOperationException("Index header size changed unexpectedly.");
        indexStream.Position = 0;
        indexStream.Write(headerBytes, 0, headerBytes.Length);
        // Seeking writes the buffered header before the first record: readers rely on a final header once a record exists (SegmentHandle.TryOpen).
        indexStream.Position = indexEnd;
        activeHeader = header;
    }

    private static void ReadIndexRecord(FileStream stream, long headerSize, int recordSize, long entryIndex, byte[] record)
    {
        stream.Position = headerSize + entryIndex * recordSize;
        if (!LogFileIO.TryReadExactly(stream, record, recordSize)) throw new InvalidDataException("Index record is truncated.");
    }

    private void FlushStreams()
    {
        bool toDisk = options.Flush.FlushToDisk;
        // Table entries become durable before the index records referencing them.
        if (toDisk) SyncHandleTable();
        segmentStream.Flush(toDisk);
        indexStream.Flush(toDisk);
        indexFlushedEnd = indexEnd;
        FlushZoneMap(toDisk);
        // Wakes readers of this process waiting for new entries.
        segmentListChanges.NotifyWritten();
    }

    /// <summary>
    /// Called within large batches before the index stream would write its full buffer on its own: readers must never see an index record
    /// whose segment data is still buffered, because they skip entries they can't read.
    /// </summary>
    private void FlushFullIndexBuffer()
    {
        segmentStream.Flush();
        indexStream.Flush();
        indexFlushedEnd = indexEnd;
    }

    private static void TryTruncate(FileStream stream, long length)
    {
        try
        {
            stream.SetLength(length);
            stream.Position = length;
        }
        catch
        {
            // Best effort; recovery on next open truncates torn data.
        }
    }

    private void CloseStreams()
    {
        segmentStream?.Dispose();
        indexStream?.Dispose();
        segmentStream = null;
        indexStream = null;
        CloseZoneMap();
    }

    private void CheckNotDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(LogWriter));
    }
}

using System;
using System.Collections.Generic;

namespace FeatureLoom.LogStorage;

/// <summary>When segments are rolled over. Soft limits are checked before appending; hard format limits always apply.</summary>
public sealed class LogRotationPolicy
{
    /// <summary>Roll over when the segment file reaches this size. Null disables size-based rotation.</summary>
    public long? MaxSegmentSize { get; set; } = 256L * 1024 * 1024;

    /// <summary>Roll over when the segment's first entry is older than this. Null disables age-based rotation.</summary>
    public TimeSpan? MaxSegmentAge { get; set; } = TimeSpan.FromDays(1);

    internal LogRotationPolicy Copy() => (LogRotationPolicy)MemberwiseClone();
}

/// <summary>
/// When closed segments are removed by the maintenance of the <see cref="LogWriter"/> (automatically, see <see cref="LogMaintenancePolicy.AutoRun"/>,
/// or via <see cref="LogWriter.RunMaintenanceAsync"/>). All set limits apply; null (default) disables a limit. Segments are removed oldest
/// first and only after all older ones, so the log never has gaps; the active segment is never removed.
/// </summary>
/// <remarks>
/// Readers stay safe: a reader that has a removed segment open keeps reading it until it closes the segment (idle handle eviction), new
/// queries no longer see it (readers in other processes after <see cref="LogReader.SegmentListRefreshInterval"/>).
/// Removed files are deleted, not overwritten, also with <see cref="LogMaintenancePolicy.SecureDelete"/>; with <see cref="ArchiveDirectory"/>
/// they are moved there instead.
/// </remarks>
public sealed class LogRetentionPolicy
{
    /// <summary>
    /// Remove closed segments whose newest entry (index timestamp) is older than this. Checked oldest first: the first segment that is not
    /// expired ends the check. Must not be negative.
    /// </summary>
    public TimeSpan? MaxAge { get; set; }

    /// <summary>Keep at most this many closed segments (0 keeps only the active segment). Must not be negative.</summary>
    public int? MaxSegmentCount { get; set; }

    /// <summary>
    /// Keep the total size of all segment files (data, compressed data, index and zone map files of all segments, including the active one)
    /// at or below this many bytes by removing the oldest closed segments. Checked on each maintenance pass (on open, after each rollover),
    /// so the growing active segment can exceed it until the next pass; it is never removed. Must not be negative.
    /// </summary>
    public long? MaxTotalSize { get; set; }

    /// <summary>
    /// Folder to move removed segments to instead of deleting them; null (default) deletes them. The archive gets the layout of a log folder
    /// (segment, index and zone map files plus copies of <c>types.map</c>, <c>handles.tbl</c> and <c>schema.def</c>), so it can be read with a
    /// <see cref="LogReader"/>, also together with the live log via <see cref="MultiLogReader"/>. Must differ from the log folder and must
    /// not hold segments of another log. The archive is not limited by <see cref="MaxTotalSize"/>.
    /// </summary>
    /// <remarks>
    /// Keep it configured while archived data matters: files left behind by an interrupted move are completed into the archive on open, and
    /// kept while the folder is missing (e.g. an unavailable drive). Moves across volumes copy the files.
    /// </remarks>
    public string ArchiveDirectory { get; set; }

    /// <summary>
    /// Safeguard against a full disk, independent of the other limits: while the free space of the log folder's volume (available to the
    /// current user) is below this many bytes, each maintenance pass removes the oldest closed segments until their size covers the shortfall.
    /// The active segment is never removed. Null (default) disables it; must not be negative.
    /// </summary>
    /// <remarks>
    /// The automatic maintenance (see <see cref="LogMaintenancePolicy.AutoRun"/>) checks it at least every <see cref="FreeDiskSpaceCheckInterval"/>,
    /// so space taken by other applications is noticed between rollovers. With <see cref="ArchiveDirectory"/>, the safeguard only moves a
    /// segment if the archive folder's volume keeps at least this much free space afterwards; an archive on the same volume therefore never
    /// gets segments by it (moving would free nothing). Segments it can't remove are kept and a warning is logged.
    /// </remarks>
    public long? MinFreeDiskSpace { get; set; }

    /// <summary>Maximum interval between two free-space checks of the automatic maintenance (see <see cref="MinFreeDiskSpace"/>). Must be positive.</summary>
    public TimeSpan FreeDiskSpaceCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Returns the free bytes available on the volume holding a folder (log or archive folder), or null if unknown (the safeguard is then
    /// skipped with a warning). Null (default) uses <see cref="FeatureLoom.Helpers.DiskSpace.TryGetAvailableFreeSpace"/>. Set it e.g. to
    /// apply an own quota. Called by maintenance passes; exceptions fail the pass like a retention error.
    /// </summary>
    public Func<string, long?> FreeDiskSpaceProvider { get; set; }

    internal bool HasLimits => MaxAge != null || MaxSegmentCount != null || MaxTotalSize != null || MinFreeDiskSpace != null;

    internal LogRetentionPolicy Copy() => (LogRetentionPolicy)MemberwiseClone();
}

/// <summary>How closed segments are post-processed.</summary>
public sealed class LogMaintenancePolicy
{
    /// <summary>
    /// Compact closed segments when they are compressed (see <see cref="CompressAfter"/>): the records of deleted entries are zeroed in the
    /// compressed file (length information kept, like <see cref="SecureDelete"/>), so they take almost no space. Entry ids, index and zone maps
    /// don't change. Readers never return the payloads of deleted entries of compacted segments, also not of entries deleted afterwards
    /// (queries that include deleted entries skip them). Uncompressed segments are not compacted. Default true.
    /// </summary>
    /// <remarks>Entries deleted after the compaction are zeroed later by recompaction (see <see cref="RecompactThreshold"/>).</remarks>
    public bool CompactClosedSegments { get; set; } = true;

    /// <summary>
    /// Recompaction of compacted segments (see <see cref="CompactClosedSegments"/>) whose entries are deleted after the compaction: once the
    /// records of these entries make up at least this share of a segment's uncompressed length, a maintenance pass zeroes them by rewriting the
    /// compressed file (only blocks with such records are recompressed; entry ids, index and zone map don't change). Lower values free space
    /// sooner but rewrite more often. Null disables it: the records stay in the compressed file (hidden from readers). Between 0 and 1;
    /// default 0.25.
    /// </summary>
    /// <remarks>
    /// Deletes in compressed segments are recorded in <see cref="LogWriter.CompactionJournalFileName"/>, which each maintenance pass processes
    /// (see <see cref="LogWriter.RunMaintenanceAsync"/>; the automatic maintenance, which runs if <see cref="AutoRun"/> is set and compression,
    /// retention or the key state is configured, passes on open, after each rollover and at least hourly). Segments compressed without
    /// compaction are not recompacted. Secure-delete segments (see
    /// <see cref="SecureDelete"/>) are zeroed on each delete anyway.
    /// </remarks>
    public double? RecompactThreshold { get; set; } = 0.25;

    /// <summary>
    /// Compress closed segments this long after they were closed (rolled over); <see cref="TimeSpan.Zero"/> compresses them right after the
    /// rollover. Null (default) disables compression. Only the segment file (<c>.log</c>) is compressed, block-wise, so compressed segments stay
    /// queryable with random access (see <see cref="LogCompressedSegment"/>); zone map and summaries stay uncompressed, the index too unless
    /// <see cref="CompressIndex"/> is set.
    /// Must not be negative.
    /// </summary>
    public TimeSpan? CompressAfter { get; set; }

    /// <summary>
    /// Also compress the index file (<c>.idx</c>) of segments compressed by <see cref="CompressAfter"/> (and of segments compressed before this
    /// was enabled), with the same <see cref="Compression"/> codec (see <see cref="LogCompressedIndex"/>). Worth it for logs with many tiny
    /// entries, where the index may be larger than the compressed payloads. Entry ids, queries and deletes keep working; a point read or binary
    /// search decodes one index block (about 16 KB) instead of reading single records, and index scans decode every block they touch
    /// (measured with 14 B index records: ~2.4× the CPU time per scanned entry, random point reads 1.2–1.4× slower, time window queries faster).
    /// Trade-off: readers of other processes that have the segment
    /// open keep reading its uncompressed index until their next segment list refresh (see <see cref="LogReader.SegmentListRefreshInterval"/>), so
    /// they may still return entries deleted meanwhile. Readers of this process switch immediately. Default false.
    /// </summary>
    public bool CompressIndex { get; set; }

    /// <summary>
    /// Codec for <see cref="CompressAfter"/>; null uses <see cref="LogSegmentCompressions.Default"/>: Zstandard (<c>LogSegmentCompressions.Zstd</c>)
    /// in the .NET 11+ build (faster compression, smaller files, faster reads), <see cref="LogSegmentCompressions.GZip"/> otherwise. Zstandard
    /// segments can only be read on .NET 11+; set <see cref="LogSegmentCompressions.GZip"/> explicitly if older runtimes must read the log.
    /// Readers must have the codec registered (<see cref="LogSegmentCompressions.Register"/>).
    /// </summary>
    public ILogSegmentCompression Compression { get; set; }

    /// <summary>
    /// Target uncompressed block size for <see cref="CompressAfter"/>: a payload read decompresses one block. Larger blocks compress better,
    /// smaller ones make point reads cheaper. Between 1 and <see cref="LogCompressedSegment.MaxTargetBlockSize"/>; default
    /// <see cref="LogCompressedSegment.DefaultBlockSize"/> (64 KB).
    /// </summary>
    public int CompressionBlockSize { get; set; } = LogCompressedSegment.DefaultBlockSize;

    /// <summary>
    /// Run maintenance (compression and retention, see <see cref="LogStorageOptions.Retention"/>) automatically in a background task of the
    /// <see cref="LogWriter"/>: on open, after each rollover and when a closed segment becomes due. If false, maintenance only runs via
    /// <see cref="LogWriter.RunMaintenanceAsync"/>. Automatic failures are logged: a segment whose compression failed stays uncompressed until
    /// the writer is reopened or <see cref="LogWriter.ChangeMaintenance"/> is called, a failed segment removal is retried after a minute.
    /// </summary>
    public bool AutoRun { get; set; } = true;

    /// <summary>
    /// Overwrite the segment records (payload, record header and CRC; not the length information) of deleted entries with zeros.
    /// Stored as a segment header setting: new segments get it from this option, and the first delete in a closed segment without
    /// the setting zeroes its already deleted entries before the setting is persisted. Once set, a segment keeps it.
    /// In compressed segments the affected blocks are recompressed and the file is replaced; readers that have the old file open keep
    /// seeing its content until they reopen the segment (the entry itself is flagged deleted immediately).
    /// Index values (time, flags, fields) and <c>handles.tbl</c> entries are not zeroed; backups and archives are not reached.
    /// </summary>
    public bool SecureDelete { get; set; }

    internal LogMaintenancePolicy Copy() => (LogMaintenancePolicy)MemberwiseClone();
}

/// <summary>Controls batching of writes and flushing to disk.</summary>
public sealed class LogFlushPolicy
{
    /// <summary>
    /// Number of queued asynchronous appends that ends the <see cref="MaxBufferDelay"/> wait early.
    /// </summary>
    public int MaxBufferedEntries { get; set; } = 1000;

    /// <summary>
    /// Time the background flush loop waits to collect more asynchronous appends before writing a batch.
    /// Zero (default) writes immediately; concurrent appends arriving while a batch is written still share the next batch.
    /// </summary>
    public TimeSpan MaxBufferDelay { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Maximum number of log entries in the asynchronous append queue (all entries of an <c>AppendManyAsync</c> call are counted).
    /// When reached, enqueuing callers (<c>AppendAsync</c>, <c>AppendManyAsync</c>, <c>Enqueue</c>, sink posts) block synchronously
    /// until the background loop has taken the queue. Zero or negative (default) means unlimited.
    /// A single <c>AppendManyAsync</c> call larger than the limit is admitted once the queue is empty.
    /// </summary>
    /// <remarks>
    /// Lazy enumerables passed to <c>AppendManyAsync</c> are materialized before the caller blocks.
    /// Must not be used if an <see cref="ILogAppendCallback"/> enqueues into the same writer: callbacks run on the
    /// background loop, so blocking there would deadlock.
    /// </remarks>
    public int MaxQueuedEntries { get; set; }

    /// <summary>Flush to the physical disk (fsync) after each write batch.</summary>
    public bool FlushToDisk { get; set; }

    internal LogFlushPolicy Copy() => (LogFlushPolicy)MemberwiseClone();
}

/// <summary>
/// How the writer handles values of <see cref="LogFieldKind.Ascending"/> / <see cref="LogFieldKind.Descending"/> fields
/// that would break their order (smaller than the previous value of an ascending field, larger for a descending one).
/// </summary>
public enum LogMonotonicFieldViolation
{
    /// <summary>The previous value is stored instead (like the index timestamp, which is clamped to the previous one).</summary>
    Clamp = 0,
    /// <summary>The append fails with an <see cref="System.ArgumentException"/>; nothing of the entry is written.</summary>
    Reject = 1
}

/// <summary>Configuration for opening or creating a log with a <see cref="LogWriter"/>.</summary>
/// <remarks>
/// <list type="bullet">
/// <item>The writer copies the options when it is created: later changes of this object have no effect on it. While the log is open, only
/// the policies with a method of the writer can be changed: <see cref="LogWriter.ChangeRotation"/>, <see cref="LogWriter.ChangeFlush"/>,
/// <see cref="LogWriter.ChangeRetention"/> and <see cref="LogWriter.ChangeMaintenance"/>. More payload types can be registered in
/// <see cref="LogWriter.PayloadTypes"/> at any time.</item>
/// <item><see cref="Schema"/> and the key of <see cref="KeyState"/> are stored in the log. If they are not set, an existing log keeps its own.
/// If they differ from the stored ones, the log is not opened, unless <see cref="UpdateExistingLog"/> is set. All other options can be
/// different each time the log is opened.</item>
/// </list>
/// </remarks>
public sealed class LogStorageOptions
{
    // Without fields and flags, but with room for several payload types: 1 byte per index record.
    internal static readonly LogIndexSchema DefaultSchema = new LogIndexSchema(typeIdSize: 1);

    private LogIndexSchema schema;
    private LogPayloadTypeRegistry payloadTypes;

    /// <summary>Folder containing all files of this log; absolute or relative to the current directory (when the writer is created).</summary>
    public string Directory { get; set; }

    /// <summary>
    /// Index schema of the log. If not set, an existing log keeps its schema, and a new log gets a default schema without flags and fields for
    /// up to 256 payload types. A schema that differs from the one of an existing log is rejected, unless <see cref="UpdateExistingLog"/> is set.
    /// </summary>
    public LogIndexSchema Schema
    {
        get => schema ?? payloadTypes?.Schema ?? DefaultSchema;
        set => schema = value;
    }

    /// <summary>The explicitly set <see cref="Schema"/>, otherwise null.</summary>
    internal LogIndexSchema ExplicitSchema => schema;

    /// <summary>
    /// Payload types of the log. By default a registry for <see cref="Schema"/> is created on first access; types that aren't registered are
    /// stored as JSON. Set <see cref="Schema"/> before registering types that use its flags and fields. Ids of types already stored in the
    /// log are taken over when the writer is created.
    /// </summary>
    /// <remarks>A registry set here defines the schema, unless <see cref="Schema"/> is set as well; both must then be equal.</remarks>
    public LogPayloadTypeRegistry PayloadTypes
    {
        get => payloadTypes ??= schema != null ? new LogPayloadTypeRegistry(schema) : LogPayloadTypeRegistry.CreateWithPreliminarySchema(DefaultSchema);
        set => payloadTypes = value;
    }

    /// <summary>
    /// Allows changing an existing log to a different <see cref="Schema"/> or a different key of <see cref="KeyState"/>. If false (default),
    /// opening the log with options that differ from it fails, and the log stays unchanged. No effect on a new log or if nothing differs.
    /// </summary>
    /// <remarks>
    /// A new schema applies to a new segment; older segments keep theirs and stay readable. A changed or disabled key state deletes the values
    /// kept of segments that retention already removed; the state of the remaining segments is rebuilt. Better set it only for the intended
    /// change than permanently.
    /// </remarks>
    public bool UpdateExistingLog { get; set; }

    /// <summary>Segment rotation policy; null disables rotation by size and age.</summary>
    public LogRotationPolicy Rotation { get; set; } = new LogRotationPolicy();

    /// <summary>Segment retention policy; null or no limits set keeps all segments.</summary>
    public LogRetentionPolicy Retention { get; set; } = new LogRetentionPolicy();

    /// <summary>Maintenance policy for closed segments; null uses the defaults.</summary>
    public LogMaintenancePolicy Maintenance { get; set; } = new LogMaintenancePolicy();

    /// <summary>Write batching and flushing policy; null uses the defaults.</summary>
    public LogFlushPolicy Flush { get; set; } = new LogFlushPolicy();

    /// <summary>
    /// Number of index records summarized per zone map entry (see <see cref="LogZoneMap"/>); 0 disables zone maps.
    /// Zone maps let queries with flag, type or field filters skip blocks that can't match. Smaller blocks skip more
    /// precisely but need more zone map entries. Applies to segments created afterwards; readers take it from the zone map file.
    /// Also enables segment summaries (see <see cref="LogSegmentSummaryFile"/>), which let queries skip whole closed segments.
    /// Must be 0 or between <see cref="LogZoneMap.MinBlockSize"/> and <see cref="LogZoneMap.MaxBlockSize"/>.
    /// </summary>
    public int ZoneMapBlockSize { get; set; } = LogZoneMap.DefaultBlockSize;

    /// <summary>
    /// Handling of values that would break the order of <see cref="LogFieldKind.Ascending"/> / <see cref="LogFieldKind.Descending"/> fields.
    /// The order is kept across segments of the log (also after reopening), so readers can binary search such fields.
    /// </summary>
    public LogMonotonicFieldViolation MonotonicFieldViolation { get; set; } = LogMonotonicFieldViolation.Clamp;

    /// <summary>
    /// Key state ("latest value per key", see <see cref="LogKeyStatePolicy"/>). Enables <see cref="LogReader.QueryLatestAsync{T}"/>,
    /// <see cref="LogReader.QueryLatestInfoAsync"/> and <see cref="LogReader.QuerySeriesAsync{T}"/>. If null (default), a new log has none, and
    /// an existing log keeps its own (key and <see cref="LogKeyStatePolicy.MaxAge"/>; <see cref="LogKeyStatePolicy.MaxRetiredValues"/> isn't stored).
    /// It can be added to an existing log at any time. Changing its key or removing it (<see cref="LogKeyStatePolicy.Enabled"/> = false) requires
    /// <see cref="UpdateExistingLog"/>.
    /// </summary>
    public LogKeyStatePolicy KeyState { get; set; }

    /// <summary>
    /// Compare the index files of all segments with their segment files when the log is opened and repair differences. This reads the whole log,
    /// so it is meant for a check after storage problems. Requires a full record header (see <see cref="LogIndexSchema.HasFullHeader"/>); other
    /// segments are skipped. Default false.
    /// </summary>
    /// <remarks>
    /// Usual damages are always repaired on open: missing index files, damaged headers and lost records at the end of an index. The former index
    /// file is kept with the additional extension <c>.damaged</c>. Repairs are logged as warnings.
    /// </remarks>
    public bool VerifyIndexes { get; set; }

    /// <summary>Copies the options and policies; the payload type registry is shared.</summary>
    internal LogStorageOptions Copy()
    {
        var copy = (LogStorageOptions)MemberwiseClone();
        copy.Rotation = Rotation?.Copy();
        copy.Retention = Retention?.Copy() ?? new LogRetentionPolicy();
        copy.Maintenance = Maintenance?.Copy() ?? new LogMaintenancePolicy();
        copy.Flush = Flush?.Copy() ?? new LogFlushPolicy();
        copy.KeyState = KeyState?.Copy();
        return copy;
    }
}

/// <summary>
/// Key state configuration: entries are grouped by a key (the payload type id and/or up to four <see cref="LogFieldKind.Handle"/> fields),
/// so readers can query the latest entry per key at any time, also long after the key last changed, without scanning the log.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Per closed segment a key file (<c>.key</c>) lists the keys changed in it; the maintenance merges them into <c>keys.state</c>.
/// Values are never copied per segment, so keys that never change cost nothing per segment.</item>
/// <item>An entry has a key only if all key fields are set (handle ≠ 0). An append whose key field would get the overflow handle
/// (the field's handle space is exhausted) is rejected with an <see cref="System.InvalidOperationException"/>, so use fields of 4 bytes.</item>
/// <item>Before retention removes a segment, the latest value of each of its keys is copied to <c>keys.retired</c>
/// (optionally limited, see <see cref="MaxRetiredValues"/>).</item>
/// <item>Keys can be dropped explicitly (<see cref="LogWriter.DropKey{T}(T)"/>) or expire (<see cref="MaxAge"/>); retention then
/// removes them from the state files once their entries are removed.</item>
/// <item>Changing the key configuration rebuilds the state in the background; disabling it deletes the state files. Both also delete the
/// retired values and require <see cref="LogStorageOptions.UpdateExistingLog"/>.</item>
/// </list>
/// </remarks>
public sealed class LogKeyStatePolicy
{
    /// <summary>Maximum number of key fields.</summary>
    public const int MaxKeyFields = 4;

    /// <summary>
    /// True (default) enables the key state. False disables it and removes the one of an existing log (requires
    /// <see cref="LogStorageOptions.UpdateExistingLog"/>); all other properties are ignored then.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Names of the <see cref="LogFieldKind.Handle"/> fields forming the key (0..<see cref="MaxKeyFields"/>).</summary>
    public IList<string> KeyFields { get; set; } = new List<string>();

    /// <summary>True (default): the payload type id is part of the key, so different payload types have separate states.</summary>
    public bool IncludeTypeInKey { get; set; } = true;

    /// <summary>
    /// Key expiry; null (default) disables it. Latest-value queries at time T omit keys whose latest entry is older than T minus
    /// <see cref="MaxAge"/> (T = now if no time is given), and retention removes retired values that are expired for the whole remaining
    /// log. Stored in <c>keys.state</c>, so readers in other processes apply it, too. Must be positive.
    /// </summary>
    public TimeSpan? MaxAge { get; set; }

    /// <summary>
    /// Maximum number of values kept in <c>keys.retired</c> after retention removed their segments; null (default) = no limit, 0 = none.
    /// Bounds the storage of logs with ever new keys. If exceeded, retention drops the values with the oldest entries first. Their keys are
    /// then unknown until their next entry (keys with newer entries in the remaining log only lose the value before those). Keys that are
    /// set once and never change are dropped first, so choose a limit above the number of keys in use. Must not be negative.
    /// </summary>
    /// <remarks>Applied whenever retention removes a segment that contains keys; keys with entries in the remaining log are not limited.</remarks>
    public int? MaxRetiredValues { get; set; }

    internal LogKeyStatePolicy Copy()
    {
        var copy = (LogKeyStatePolicy)MemberwiseClone();
        if (KeyFields != null) copy.KeyFields = new List<string>(KeyFields);
        return copy;
    }
}

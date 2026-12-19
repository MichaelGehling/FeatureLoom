using System;

namespace FeatureLoom.LogStorage;

/// <summary>When segments are rolled over. Soft limits are checked before appending; hard format limits always apply.</summary>
public sealed class LogRotationPolicy
{
    /// <summary>Roll over when the segment file reaches this size. Null disables size-based rotation.</summary>
    public long? MaxSegmentSize { get; set; } = 256L * 1024 * 1024;

    /// <summary>Roll over when the segment's first entry is older than this. Null disables age-based rotation.</summary>
    public TimeSpan? MaxSegmentAge { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>When closed segments are removed. All set limits apply; the active segment is never removed.</summary>
public sealed class LogRetentionPolicy
{
    /// <summary>Remove segments whose newest entry is older than this.</summary>
    public TimeSpan? MaxAge { get; set; }

    /// <summary>Keep at most this many closed segments.</summary>
    public int? MaxSegmentCount { get; set; }

    /// <summary>Keep the total size of all segments below this.</summary>
    public long? MaxTotalSize { get; set; }
}

/// <summary>How closed segments are post-processed.</summary>
public sealed class LogMaintenancePolicy
{
    /// <summary>Compact closed segments containing deleted entries before compression.</summary>
    public bool CompactClosedSegments { get; set; } = true;

    /// <summary>GZip-compress closed segments older than this. Null disables compression.</summary>
    public TimeSpan? CompressAfter { get; set; }

    /// <summary>
    /// Overwrite the segment records (payload, record header and CRC; not the length information) of deleted entries with zeros.
    /// Stored as a segment header setting: new segments get it from this option, and the first delete in a closed segment without
    /// the setting zeroes its already deleted entries before the setting is persisted. Once set, a segment keeps it.
    /// Index values (time, flags, fields) and <c>handles.tbl</c> entries are not zeroed; compressed segments, backups and archives are not reached.
    /// </summary>
    public bool SecureDelete { get; set; }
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

/// <summary>Configuration of a single log. The schema is fixed at creation; policies may change on reopen.</summary>
public sealed class LogStorageOptions
{
    /// <summary>Folder containing all files of this log.</summary>
    public string Directory { get; set; }

    /// <summary>Index schema used when the log is created (or at the next rollover if changed).</summary>
    public LogIndexSchema Schema { get; set; } = new LogIndexSchema();

    /// <summary>Segment rotation policy.</summary>
    public LogRotationPolicy Rotation { get; set; } = new LogRotationPolicy();

    /// <summary>Segment retention policy.</summary>
    public LogRetentionPolicy Retention { get; set; } = new LogRetentionPolicy();

    /// <summary>Maintenance policy for closed segments.</summary>
    public LogMaintenancePolicy Maintenance { get; set; } = new LogMaintenancePolicy();

    /// <summary>Write batching and flushing policy.</summary>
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
}

# Log Storage – Deletion, flush, query, lifecycle, multi-log

Parent: [log-storage.md](../log-storage.md)

## Operations
- **Deletion**: only by setting the deleted flag in the index record (in place; works for compressed segments too since the index stays uncompressed). Readers skip flagged entries.
- **Compaction** (optional, policy-driven): rewrite a closed segment without deleted entries and rebuild its index (offsets change). Triggered after rollover and/or before compression; swap via temp file + atomic rename, deferred while readers hold the segment.
- **Flush policy**: `LogFlushPolicy { MaxEntries, MaxDelay }` plus `FlushAsync()`.
- **Query**: time range + flag/custom field filters → lazy batched reads (D10): batch API with continuation token on all targets; `IAsyncEnumerable` wrapper where available (conditional compilation).
- **Lifecycle** (`LogSegmentPolicy`, all limits optional):
  - Rotation: start new segment when `MaxSegmentAge` or soft `MaxSegmentSize` is exceeded (soft = checked after a record is appended, records never split).
  - Compression: compress closed segment when older than `CompressAfterAge` or when `CompressAfterSegmentCount` newer segments exist. Block-wise with an embedded block table, default multi-member GZip (`System.IO.Compression`, all targets, readable with `gzip -dc`), optional Zstandard package; see [10-compression.md](10-compression.md). Index files stay uncompressed so lookups still work without decompression; payload reads decompress only the affected block.
  - Retention: delete oldest segments (+ index) when `DeleteAfterAge`, `MaxTotalSize` or `MaxSegmentCount` is exceeded. Active segment is never deleted.
  - Lifecycle runs in background after rotation and on a timer; never blocks appends; readers holding a segment defer its deletion/compression.
- **Multi-log handling**:
  - Each log is fully self-contained in its own folder (segments, indexes, lookup tables, schema). Deleting a folder removes exactly one log; no cross-log files or dependencies.
  - Cross-log queries via a runtime `MultiLogReader`: runs the query per log (each resolving its own lookup tables/handles), then merges results by index timestamp (k-way merge) or concatenates, depending on the query. Continuation token holds a position per log.
  - Logs in one merged query may have different schemas; filters referring to a field missing in a log exclude (or optionally ignore) that log.

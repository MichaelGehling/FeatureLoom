# Log Storage – Deletion, flush, query, lifecycle, multi-log

Parent: [log-storage.md](../log-storage.md)

## Operations
- **Deletion**: only by setting the deleted flag in the index record (in place; works for compressed segments too since the index is not part of the segment file). In a compressed index ([17-index-compression.md](17-index-compression.md)) a bit of the deleted bitmap is set instead. Readers skip flagged entries.
- **Compaction** (`CompactClosedSegments`, default on): implemented id-stable as zero-fill during compression, see [16-compaction.md](16-compaction.md). (Original idea: rewrite a closed segment without deleted entries and rebuild its index; rejected because offsets and ids would change.)
- **Flush policy**: `LogFlushPolicy { MaxEntries, MaxDelay }` plus `FlushAsync()`.
- **Query**: time range + flag/custom field filters → lazy batched reads (D10): batch API with continuation (`ReadBatchAsync`) on all targets; `IAsyncEnumerable` (`QueryStreamAsync`) where available (conditional compilation). Both use the same scan.
- **Lifecycle** (`LogSegmentPolicy`, all limits optional):
  - Rotation: start new segment when `MaxSegmentAge` or soft `MaxSegmentSize` is exceeded (soft = checked after a record is appended, records never split).
  - Compression: compress closed segment when older than `CompressAfterAge` or when `CompressAfterSegmentCount` newer segments exist. Block-wise with an embedded block table; default Zstandard on .NET 11+ (readable with `zstd -dc`), multi-member GZip on older targets (`System.IO.Compression`, all targets, readable with `gzip -dc`); see [10-compression.md](10-compression.md). Index files stay uncompressed by default so lookups still work without decompression; payload reads decompress only the affected block. Opt-in `CompressIndex` also compresses the index of compressed segments (for many tiny entries), see [17-index-compression.md](17-index-compression.md).
  - Retention (done, [14-retention.md](14-retention.md)): `LogRetentionPolicy { MaxAge, MaxSegmentCount, MaxTotalSize }` removes the oldest closed segments (all files, `.idx` first) while any set limit is exceeded. Active segment is never deleted.
  - Lifecycle runs in background after rotation and on a timer; never blocks appends; readers with an open segment keep reading it after its removal (delete sharing).
- **Multi-log handling**:
  - Each log is fully self-contained in its own folder (segments, indexes, lookup tables, schema). Deleting a folder removes exactly one log; no cross-log files or dependencies.
  - Cross-log queries via a runtime `MultiLogReader`: runs the query per log (each resolving its own lookup tables/handles), then merges results by index timestamp (k-way merge) or concatenates, depending on the query. The continuation (`MultiLogBatch<T>`) holds a position per log.
  - Logs in one merged query may have different schemas; filters referring to a field missing in a log exclude (or optionally ignore) that log.

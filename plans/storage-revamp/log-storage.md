# Phase 1 – Log Storage

Parent: [overview.md](overview.md)

Embedded, file-based append-only log: segment files with framed records plus a fixed-size index per segment for lookup by time, flags and custom fields. Code: `FeatureLoom.Core/LogStorage`, tests: `FeatureLoom.Tests/LogStorage`, benchmarks: `FeatureLoom.PerformanceTests/LogStorage`.

## Topics
| File | Content |
|---|---|
| [01-format-and-index.md](log-storage/01-format-and-index.md) | Segments, record framing and header modes, codecs, index schema, custom field kinds, lookup tables |
| [02-operations.md](log-storage/02-operations.md) | Deletion, compaction, flush policy, query model, segment lifecycle (rotation, compression, retention), multi-log handling |
| [03-payload-types-and-schema.md](log-storage/03-payload-types-and-schema.md) | Prepared payload types, type map, schema evolution |
| [04-archiving.md](log-storage/04-archiving.md) | Archiving, backup, snapshots, read-only archives |
| [05-performance.md](log-storage/05-performance.md) | Performance goals, write/read benchmark results, optimization history and remaining levers, buffer tool choice |
| [06-features.md](log-storage/06-features.md) | Additional features from the TSDB / Kafka comparison (v1 and later) |
| [07-crc-and-full-header.md](log-storage/07-crc-and-full-header.md) | Sub-plan (done): CRC-32C and compact `Full` / `FullReadable` header split |
| [08-zone-maps.md](log-storage/08-zone-maps.md) | Sub-plan (done): zone maps (block summaries in a sidecar file) and range filters |
| [09-segment-summaries.md](log-storage/09-segment-summaries.md) | Sub-plan (done): segment summaries (one zone map entry per closed segment in `segments.sum`) |
| [10-compression.md](log-storage/10-compression.md) | Sub-plan: block-wise segment compression (embedded block table; default Zstandard on .NET 11+, GZip on older targets) |
| [11-handle-fields.md](log-storage/11-handle-fields.md) | Sub-plan (done): `Handle` fields with per-log lookup table (`handles.tbl`), overflow handle, predicate filters |
| [12-secure-delete.md](log-storage/12-secure-delete.md) | Sub-plan (done): secure delete zeroing with pending-zeroing journal (`zeroing.jnl`) |
| [13-messageflow.md](log-storage/13-messageflow.md) | Sub-plan (done): `MessageLog<T>` / `MessageLogReader<T>` on LogStorage, single writer with parallel reader processes |
| [14-retention.md](log-storage/14-retention.md) | Sub-plan (done): retention (reader-safe removal of old segments by age, count and total size) |
| [15-archiving.md](log-storage/15-archiving.md) | Sub-plan (done): archiving (retention into an archive folder), snapshots, reading archives |
| [16-compaction.md](log-storage/16-compaction.md) | Sub-plan (done): id-stable compaction (zero-fill of deleted records during compression) |
| [17-index-compression.md](log-storage/17-index-compression.md) | Sub-plan (done): opt-in index compression of closed segments (delta + byte shuffle blocks, deleted bitmap) |
| [18-key-state.md](log-storage/18-key-state.md) | Sub-plan (done): key state – latest value per key at a time, per-segment key files, state file, retired table (replaces carry-forward copies) |
| [19-recompaction.md](log-storage/19-recompaction.md) | Sub-plan (done): recompaction of compressed segments with entries deleted after compaction (`compaction.jnl`, `RecompactThreshold`) |
| [20-segment-events.md](log-storage/20-segment-events.md) | Sub-plan (done): MessageFlow hook for maintenance results (`LogWriter.SegmentEvents`: compressed, recompacted, deleted, archived) |
| [21-refactoring.md](log-storage/21-refactoring.md) | Sub-plan (stages A and B done): simplify and optimize the existing code (review results and steps) |
| [FileFormats.md](../../FeatureLoom.Core/LogStorage/FileFormats.md) | Reference: byte-level specification of all files of a log folder (kept next to the code) |

## Steps and status
Status: ✅ done, 🟡 partly done, ⬜ open.
1. 🟡 Primitives: segment file IO, `Binary` framing with CRC-32C, header modes (`None` / `Minimal` / `Full` / `FullReadable`), flush policy. Open: `Text` framing (optional, low priority).
2. 🟡 Codecs: `ILogEntryCodec<T>` with `JsonLogEntryCodec<T>` and `DelegateLogEntryCodec<T>`. Open: dedicated text/bytes codecs.
3. ✅ `LogWriter`: append (sync, async group commit, batch), rotation by size/age, `LogPayloadTypeRegistry` / `types.map`, `schema.def`.
4. ✅ Index: fixed-size records, `Raw` / `Hash` / `Handle` / `Ascending` / `Descending` fields, flags, type ids, global entry ids, delete flag, secure delete zeroing ([12-secure-delete.md](log-storage/12-secure-delete.md)), zone maps (`.zmp` block summaries), segment summaries (`segments.sum`), monotonic field enforcement, `Handle` fields with lookup table (`handles.tbl`, [11-handle-fields.md](log-storage/11-handle-fields.md)).
5. 🟡 `LogReader`: forward/reverse queries, field/flag/type/time filters (time and `Ascending` / `Descending` fields via binary search with end probe and interpolation window), hash source verification, index-only `CountAsync` / `QueryInfoAsync`, streaming (`QueryStreamAsync`), payload read-ahead, cached segment list, range filters (`LogFieldFilter.ValueRange`), zone-map block skipping, segment skipping via segment summaries, `Handle` source filters and predicate filters (`LogFieldFilter.SourceMatches`). Open: histograms / field value distributions, distinct-value API, batch API with continuation token (D10).
5a. ✅ `MultiLogReader` (k-way merge across logs).
6. 🟡 Recovery of torn tails on open. Open: index rebuild from the segment.
7. 🟡 Lifecycle: rotation, block-wise compression ([10-compression.md](log-storage/10-compression.md); GZip container, Zstd codec on .NET 11+, reader integration, writer maintenance with `CompressAfter` / `AutoRun` / `RunMaintenanceAsync`, crash recovery, secure delete on compressed segments) and reader-safe retention ([14-retention.md](log-storage/14-retention.md); `MaxAge`, `MaxSegmentCount`, `MaxTotalSize`, free disk space safeguard `MinFreeDiskSpace`) done. Id-stable compaction done ([16-compaction.md](log-storage/16-compaction.md); `CompactClosedSegments`, zero-fill during compression). Opt-in index compression done ([17-index-compression.md](log-storage/17-index-compression.md); `CompressIndex`). Key state (latest value per key, replaces carry-forward entries) done ([18-key-state.md](log-storage/18-key-state.md); `KeyState`, `QueryLatestAsync`, `QuerySeriesAsync`, `DropKey`, key `MaxAge`, cleanup at retention). Recompaction of compressed segments done ([19-recompaction.md](log-storage/19-recompaction.md); `RecompactThreshold`). Segment events for maintenance results done ([20-segment-events.md](log-storage/20-segment-events.md); `SegmentEvents`, e.g. upload archived files).
7a. ✅ Archiving ([15-archiving.md](log-storage/15-archiving.md)): retention into an archive folder (`LogRetentionPolicy.ArchiveDirectory`), `LogWriter.CreateSnapshotAsync`, archives and snapshots readable with `LogReader` / `MultiLogReader`, re-attach by moving files back.
7b. ✅ MessageFlow: `LogWriterSink`, `MessageLog<T>` / `MessageLogReader<T>` backed by a log incl. position store, one writer process with parallel reader processes ([13-messageflow.md](log-storage/13-messageflow.md)). Open (optional): cross-process wake-up without polling, "flushed up to id" notifications.
8. 🟡 Tests: implemented parts covered (round trips, queries, multi-log merge, recovery, concurrency, read-ahead, segment list refresh, zone maps, monotonic fields, segment summaries, handle fields incl. lookup table overflow and repair, secure delete incl. journal replay, compression incl. maintenance and crash states, retention limits incl. open readers and leftover recovery, archiving incl. interrupted moves and re-attach, snapshots incl. concurrent appends). Randomized crash tests done (`LogCrashRecoveryTests`: 12 seeds × 120 random operations over all features; crash = folder copy while the writer is open, plus torn active tail, damaged / missing optional files and leftover temp files; all queries checked against a model). Found: an explicit rollover of an empty segment created an empty closed segment, so readers demanded a missing `types.map` (fixed: no-op). Not covered: crashes inside maintenance replaces beyond leftover temp files.
9. 🟡 Benchmarks: append (`LogWriterAppendBenchmark`, `LogWriterCpuBenchmark`), query (`LogReaderQueryBenchmark`, `LogReaderCpuBenchmark`, `LogReaderZoneMapBenchmark`, `LogReaderSegmentSummaryBenchmark`, `LogHandleFieldBenchmark`), compressed segments (`LogReaderCompressionBenchmark`, results in [10-compression.md](log-storage/10-compression.md)) and compressed indexes (`LogReaderIndexCompressionBenchmark`, results in [17-index-compression.md](log-storage/17-index-compression.md)) done. Open: multi-log merge.
10. ✅ Skill file [`.github/skills/log-storage.md`](../../.github/skills/log-storage.md) (structure, invariants, lock order, testing conventions).
11. ✅ Refactoring ([21-refactoring.md](log-storage/21-refactoring.md)): stage A (shared schema instances, `AtomicFile`, `LogFileIO`) and stage B (segment handle, key state files, maintenance steps, test base class) done; stage C (append path field access, test run time) is optional and only kept if measurements justify it.

## Next
1. Bugs in the index header handling (older than the refactoring, both reproduced with a probe test):
   - `CreateSegment` creates the `.idx` file empty and writes the header afterwards. After a crash in between, the log can't be opened anymore (`InvalidDataException`: header truncated); readers of other processes can hit the same exception in that window. Idea: publish the file with its complete header (temp file + move), and let recovery handle a last segment with an incomplete header.
   - `RewriteHeader` changes the base time on the first append to an empty segment, but a reader that opened the segment before keeps the old one and returns wrong timestamps. Idea: don't cache the header of an empty segment.
2. Optional: refactoring stage C ([21-refactoring.md](log-storage/21-refactoring.md)).
3. Candidates: key state later stage (`MaxKeys`, initial values / aggregates in the retired table, append-only state updates; see [18-key-state.md](log-storage/18-key-state.md)).

## Non-goals / limitations
- Single writer process per log (enforced by `writer.lock`; readers may run in other processes on the same machine); no replication, partitioning or HA.
- Embedded API only; no network protocol, query language or general aggregations beyond index-only queries.
- Non-monotonic field filters are scans (mitigated by zone maps, later bloom filters).
- Batched flush can lose the last unflushed batch on crash; no cross-log transactions, no exactly-once.
- Schema changes only at rollover.
- Secure delete does not reach backups/archives.

## Open questions
- None currently.

## Resolved (follow-up to "LogStorage: Optimize writer")
- `FeatureLoom.Forms` MSB3822 under `dotnet build`: removed the binary `$this.Icon` resource from `LogViewer.resx` (form uses the default icon now).
- `MultiLogReader.QueryStreamAsync<T>`: covered by `MultiLogReaderTests` (forward/reverse merge, tie order, limit with one pending entry per log, limit 0, early break disposal, `WithCancellation` forwarding).
- Leading tabs in `MultiLogReader.cs`, `LogReader.cs`, `LogReader.Handles.cs`, `LogWriter.Queue.cs` normalized to spaces (whitespace-only).
- `LogWriterAppendBenchmark`: added `AppendManyRepeatedSource` (source encoding cache hit path; the cache only holds the last source per field, so reusing instances across changing values would not hit). `CpuOnly` now resolves type and clock once per batch like the writer; `CpuLookupAndClock` removed. CPU benchmarks keep the public uncached framing overloads because `LogSourceEncodingCache` is internal.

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
| [10-compression.md](log-storage/10-compression.md) | Sub-plan (done): block-wise segment compression (embedded block table; default Zstandard on .NET 11+, GZip on older targets) |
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
| [21-refactoring.md](log-storage/21-refactoring.md) | Sub-plan (done): simplify and optimize the existing code (review results and steps) |
| [22-index-rebuild.md](log-storage/22-index-rebuild.md) | Sub-plan (done): rebuild lost or damaged index files from the segment files on open |
| [23-batch-and-statistics.md](log-storage/23-batch-and-statistics.md) | Sub-plan (done): batch queries with continuation, field value distribution / distinct values, time histograms |
| [24-selective-codec.md](log-storage/24-selective-codec.md) | Sub-plan (done): compact binary codec for selected members of a payload type, JSON for unsupported member types |
| [25-text-framing.md](log-storage/25-text-framing.md) | Sub-plan (done): `Text` record framing, one readable line per record |
| [README.md](../../FeatureLoom.Core/LogStorage/README.md) | User guide (kept next to the code; its examples run in `LogStorageGuideTests`) |
| [FileFormats.md](../../FeatureLoom.Core/LogStorage/docs/FileFormats.md) | Reference: byte-level specification of all files of a log folder (kept next to the code) |

## Steps and status
Status: ✅ done, 🟡 partly done, ⬜ open.
1. ✅ Primitives: segment file IO, `Binary` and `Text` framing ([25-text-framing.md](log-storage/25-text-framing.md)) with CRC-32C, header modes (`None` / `Minimal` / `Full` / `FullReadable`), flush policy.
2. 🟡 Codecs: `ILogEntryCodec<T>` with `JsonLogEntryCodec<T>`, `DelegateLogEntryCodec<T>` and `SelectiveLogEntryCodec<T>` ([24-selective-codec.md](log-storage/24-selective-codec.md)). Open: dedicated text/bytes codecs.
3. ✅ `LogWriter`: append (sync, async group commit, batch), rotation by size/age, `LogPayloadTypeRegistry` / `types.map`, `schema.def`.
4. ✅ Index: fixed-size records, `Raw` / `Hash` / `Handle` / `Ascending` / `Descending` fields, flags, type ids, global entry ids, delete flag, secure delete zeroing ([12-secure-delete.md](log-storage/12-secure-delete.md)), zone maps (`.zmp` block summaries), segment summaries (`segments.sum`), monotonic field enforcement, `Handle` fields with lookup table (`handles.tbl`, [11-handle-fields.md](log-storage/11-handle-fields.md)).
5. ✅ `LogReader`: forward/reverse queries, field/flag/type/time filters (time and `Ascending` / `Descending` fields via binary search with end probe and interpolation window), hash source verification, index-only `CountAsync` / `QueryInfoAsync`, streaming (`QueryStreamAsync`), payload read-ahead, cached segment list, range filters (`LogFieldFilter.ValueRange`), zone-map block skipping, segment skipping via segment summaries, `Handle` source filters and predicate filters (`LogFieldFilter.SourceMatches`). Batch queries with continuation (`ReadBatchAsync`), field value distribution / distinct values (`CountByFieldAsync`) and time histograms (`CountByTimeAsync`): [23-batch-and-statistics.md](log-storage/23-batch-and-statistics.md).
5a. ✅ `MultiLogReader` (k-way merge across logs).
6. ✅ Recovery of torn tails on open; lost or damaged index files are rebuilt from the segment files ([22-index-rebuild.md](log-storage/22-index-rebuild.md); `VerifyIndexes` for a complete check).
7. ✅ Lifecycle: rotation, block-wise compression ([10-compression.md](log-storage/10-compression.md); GZip container, Zstd codec on .NET 11+, reader integration, writer maintenance with `CompressAfter` / `AutoRun` / `RunMaintenanceAsync`, crash recovery, secure delete on compressed segments) and reader-safe retention ([14-retention.md](log-storage/14-retention.md); `MaxAge`, `MaxSegmentCount`, `MaxTotalSize`, free disk space safeguard `MinFreeDiskSpace`) done. Id-stable compaction done ([16-compaction.md](log-storage/16-compaction.md); `CompactClosedSegments`, zero-fill during compression). Opt-in index compression done ([17-index-compression.md](log-storage/17-index-compression.md); `CompressIndex`). Key state (latest value per key, replaces carry-forward entries) done ([18-key-state.md](log-storage/18-key-state.md); `KeyState`, `QueryLatestAsync`, `QuerySeriesAsync`, `DropKey`, key `MaxAge`, cleanup at retention). Recompaction of compressed segments done ([19-recompaction.md](log-storage/19-recompaction.md); `RecompactThreshold`). Segment events for maintenance results done ([20-segment-events.md](log-storage/20-segment-events.md); `SegmentEvents`, e.g. upload archived files).
7a. ✅ Archiving ([15-archiving.md](log-storage/15-archiving.md)): retention into an archive folder (`LogRetentionPolicy.ArchiveDirectory`), `LogWriter.CreateSnapshotAsync`, archives and snapshots readable with `LogReader` / `MultiLogReader`, re-attach by moving files back.
7b. ✅ MessageFlow: `LogWriterSink`, `MessageLog<T>` / `MessageLogReader<T>` backed by a log incl. position store, one writer process with parallel reader processes ([13-messageflow.md](log-storage/13-messageflow.md)). Open (optional): cross-process wake-up without polling, "flushed up to id" notifications.
8. ✅ Tests: implemented parts covered (round trips, queries, multi-log merge, recovery, concurrency, read-ahead, segment list refresh, zone maps, monotonic fields, segment summaries, handle fields incl. lookup table overflow and repair, secure delete incl. journal replay, compression incl. maintenance and crash states, retention limits incl. open readers and leftover recovery, archiving incl. interrupted moves and re-attach, snapshots incl. concurrent appends). Randomized crash tests done (`LogCrashRecoveryTests`: 12 seeds × 120 random operations over all features; crash = folder copy while the writer is open, plus torn active tail, lost or damaged index files, damaged / missing optional files and leftover temp files; all queries checked against a model). Found: an explicit rollover of an empty segment created an empty closed segment, so readers demanded a missing `types.map` (fixed: no-op). Crashes inside a maintenance pass done (`LogCrashRecoveryTests.Maintenance.cs`: every state between two file changes of a pass, derived from folder captures at its step boundaries and the write order of FileFormats.md §12; also part of the random operations). Found: `segments.sum.tmp` was never cleaned up (fixed: deleted on open); while retention removes a segment, latest-value queries at times within it can miss keys (documented limit). Crashes during deletes in closed segments and during archiving done (`LogCrashRecoveryTests.DeleteAndArchive.cs`; the archive is also checked in the maintenance states). Changes within one recompaction step are checked in the documented order only. Write order of the append path: `LogWriteOrderTests`. Found by repeating the multi-process test: index records could reach the file before their segment data (at a rollover within a batch and in batches larger than the write buffers), so following readers permanently skipped entries (fixed in `LogWriter`; there also: with `FlushToDisk`, a rollover within a batch closed the old segment without flushing it to disk, not covered by a test).
9. ✅ Benchmarks: append (`LogWriterAppendBenchmark`, `LogWriterCpuBenchmark`), query (`LogReaderQueryBenchmark`, `LogReaderCpuBenchmark`, `LogReaderZoneMapBenchmark`, `LogReaderSegmentSummaryBenchmark`, `LogHandleFieldBenchmark`), compressed segments (`LogReaderCompressionBenchmark`, results in [10-compression.md](log-storage/10-compression.md)), compressed indexes (`LogReaderIndexCompressionBenchmark`, results in [17-index-compression.md](log-storage/17-index-compression.md)), multi-log merge (`MultiLogReaderBenchmark`, results in [23-batch-and-statistics.md](log-storage/23-batch-and-statistics.md)) and payload codecs (`LogPayloadCodecBenchmark`, results in [24-selective-codec.md](log-storage/24-selective-codec.md)) done.
10. ✅ Skill file [`.github/skills/log-storage.md`](../../.github/skills/log-storage.md) (structure, invariants, lock order, testing conventions).
11. ✅ Refactoring ([21-refactoring.md](log-storage/21-refactoring.md)): stage A (shared schema instances, `AtomicFile`, `LogFileIO`), stage B (segment handle, key state files, maintenance steps, test base class) and stage C (test run time 89 → 55 s; faster field access in the append path tried and reverted, no gain) done.
12. ✅ Index header fixes found during the refactoring: the `.idx` of a new segment is published with its complete header (a crash in between made the log unopenable), interrupted segment creations are cleaned up on open, and readers no longer keep the initial base time of a segment they opened while it was empty (wrong timestamps, segments skipped by time filters). Tests: `LogSegmentCreationTests`.
13. ✅ Batch delete `LogWriter.TryDeleteManyAsync` ([12-secure-delete.md](log-storage/12-secure-delete.md) step 7): one pass per segment; 100 deletes in a closed segment take 2 to 41 ms instead of 0.9 to 2.4 s. Also fixed: the zeroing journal of a failed secure delete was removed by the next delete.
14. ✅ Key state stage 3 ([18-key-state.md](log-storage/18-key-state.md)): `MaxRetiredValues` limits the values kept after retention. Append-only state updates rejected after measuring (merge pass about 57 ms with 100,000 keys, 0.42 s with 1,000,000).
15. ✅ Simpler setup ([03-payload-types-and-schema.md](log-storage/03-payload-types-and-schema.md)): `new LogWriter(path)`, `new LogWriter(options)` with `options.PayloadTypes`, `new LogReader(path)`; the stored schema and type ids are taken over automatically. Also fixed: with a registry shared by two writers, a new type could be missing in the `types.map` of the second log, so its entries were not found.
16. ✅ Options after opening ([03-payload-types-and-schema.md](log-storage/03-payload-types-and-schema.md)): the writer copies the options; `ChangeRotation` / `ChangeFlush` / `ChangeRetention` / `ChangeMaintenance` change policies of an open log. Options that differ from an existing log (schema, key state, log id of the archive folder) are rejected; `UpdateExistingLog` allows an intended schema or key change. Also fixed: opening a log with key state without configuring it deleted the state and the retired values; now the log keeps it (`LogKeyStatePolicy.Enabled = false` removes it).
17. ✅ Actual types ([03-payload-types-and-schema.md](log-storage/03-payload-types-and-schema.md)): payloads are stored as their actual type instead of the type argument, and queries for a base class, an interface or `object` return all assignable types. Also fixed: `TypeNameHelper` didn't find nested generic types with several type arguments by name. Tests: `LogActualTypeTests`.
18. ✅ Configuration by actions, like in the JSON settings ([03-payload-types-and-schema.md](log-storage/03-payload-types-and-schema.md)): `Register<T>(name, configure)`, `UseCodec` / `UseSelectiveCodec`, `new LogWriter(path, configure)`; the `Change…` methods modify the current policy instead of replacing it.


## Next
1. No required step left. Optional, each only with a concrete need: text/bytes codecs (step 2), cross-process wake-up and "flushed up to id" notifications (step 7b), key state initial values / aggregates and key state of archives (step 14).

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

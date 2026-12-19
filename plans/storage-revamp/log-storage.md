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
| [10-compression.md](log-storage/10-compression.md) | Sub-plan: block-wise segment compression (embedded block table, GZip default, optional Zstandard) |
| [11-handle-fields.md](log-storage/11-handle-fields.md) | Sub-plan (done): `Handle` fields with per-log lookup table (`handles.tbl`), overflow handle, predicate filters |
| [12-secure-delete.md](log-storage/12-secure-delete.md) | Sub-plan (done): secure delete zeroing with pending-zeroing journal (`zeroing.jnl`) |
| [13-messageflow.md](log-storage/13-messageflow.md) | Sub-plan (done): `MessageLog<T>` / `MessageLogReader<T>` on LogStorage, single writer with parallel reader processes |
| [FileFormats.md](../../FeatureLoom.Core/LogStorage/FileFormats.md) | Reference: byte-level specification of all files of a log folder (kept next to the code) |

## Steps and status
Status: ✅ done, 🟡 partly done, ⬜ open.
1. 🟡 Primitives: segment file IO, `Binary` framing with CRC-32C, header modes (`None` / `Minimal` / `Full` / `FullReadable`), flush policy. Open: `Text` framing (optional, low priority).
2. 🟡 Codecs: `ILogEntryCodec<T>` with `JsonLogEntryCodec<T>` and `DelegateLogEntryCodec<T>`. Open: dedicated text/bytes codecs.
3. ✅ `LogWriter`: append (sync, async group commit, batch), rotation by size/age, `LogPayloadTypeRegistry` / `types.map`, `schema.def`.
4. ✅ Index: fixed-size records, `Raw` / `Hash` / `Handle` / `Ascending` / `Descending` fields, flags, type ids, global entry ids, delete flag, secure delete zeroing ([12-secure-delete.md](log-storage/12-secure-delete.md)), zone maps (`.zmp` block summaries), segment summaries (`segments.sum`), monotonic field enforcement, `Handle` fields with lookup table (`handles.tbl`, [11-handle-fields.md](log-storage/11-handle-fields.md)).
5. 🟡 `LogReader`: forward/reverse queries, field/flag/type/time filters (time and `Ascending` / `Descending` fields via binary search), hash source verification, index-only `CountAsync` / `QueryInfoAsync`, streaming (`QueryStreamAsync`), payload read-ahead, cached segment list, range filters (`LogFieldFilter.ValueRange`), zone-map block skipping, segment skipping via segment summaries, `Handle` source filters and predicate filters (`LogFieldFilter.SourceMatches`). Open: histograms / field value distributions, distinct-value API, batch API with continuation token (D10).
5a. ✅ `MultiLogReader` (k-way merge across logs).
6. 🟡 Recovery of torn tails on open. Open: index rebuild from the segment.
7. 🟡 Lifecycle: rotation done. Open: carry-forward entries, compaction (id-stable), block-wise compression ([10-compression.md](log-storage/10-compression.md)), retention (reader-safe); `LogRetentionPolicy` / `LogMaintenancePolicy` options exist but are not used yet.
7a. ⬜ Archiving: snapshot API, retention `MoveTo`, read-only open of archive folders.
7b. ✅ MessageFlow: `LogWriterSink`, `MessageLog<T>` / `MessageLogReader<T>` backed by a log incl. position store, one writer process with parallel reader processes ([13-messageflow.md](log-storage/13-messageflow.md)). Open (optional): cross-process wake-up without polling, "flushed up to id" notifications.
8. 🟡 Tests: implemented parts covered (round trips, queries, multi-log merge, recovery, concurrency, read-ahead, segment list refresh, zone maps, monotonic fields, segment summaries, handle fields incl. lookup table overflow and repair, secure delete incl. journal replay). Open: compression/retention limits, snapshot/archive round trip, randomized crash tests (see [overview.md](overview.md)).
9. 🟡 Benchmarks: append (`LogWriterAppendBenchmark`, `LogWriterCpuBenchmark`) and query (`LogReaderQueryBenchmark`, `LogReaderCpuBenchmark`, `LogReaderZoneMapBenchmark`, `LogReaderSegmentSummaryBenchmark`, `LogHandleFieldBenchmark`) done. Open: compressed segments, multi-log merge.
10. ⬜ Skill file `.github/skills/storage`.

## Next
1. Commit the MessageFlow / multi-process work; then block-wise compression ([10-compression.md](log-storage/10-compression.md)) or retention.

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

# Log Storage – Zone maps and range filters (sub-plan)

Parent: [log-storage.md](../log-storage.md)

## Goal
Queries skip whole blocks of index records (and whole segments) that can't match, without reading their index records. Range filters on custom fields make the min/max summaries useful (equality filters alone rarely exclude a block).

## Decisions
- **Separate sidecar file per segment** (`segment.<seq>.<time>.zmp`) instead of the `.idx` header (deviation from the original concept): summaries grow while the segment is written; the `.idx` header is written once and records must stay at `HeaderSize + N * RecordSize`. The index format stays unchanged (no version bump). Zone maps are an optional accelerator: missing, foreign or corrupt files only disable skipping, never change results.
- **Block summaries**, one per block of `ZoneMapBlockSize` index records (option on `LogStorageOptions`, default 1024, 0 disables; stored in the zone map header, so readers don't need the option):
  - flags OR and AND (deleted bit masked out on query: it is set in place after the summary was written),
  - type id min/max,
  - per custom field min/max of the stored value (raw value, hash or handle).
  - Time is not summarized: timestamps are monotonic per segment and already binary searched.
- **File layout** (little-endian): header `"FLZM"` u32 | u16 version | u16 reserved | 16 B log id | u32 segment seq | u32 block size | u16 entry size | u32 CRC-32 (cold header, like other headers). Entries: u32 record count | flags OR | flags AND | type id min | type id max | per field min, max (schema sizes) | u32 CRC-32C.
- **Writer**: accumulates the summary of the current block per append (a few compares) and writes the entry when the block is complete, flushed after the index. At rollover the partial last block is written too (its count < block size), so closed segments are fully covered. Dispose writes no partial entry (the segment stays active).
- **Recovery** (writer open of the active segment): keep only valid full-block entries for blocks completely in the recovered index; truncate the rest; rebuild missing full-block entries and the partial-block accumulator from the index. Creates the file for active segments written before zone maps existed. Closed old segments without zone map are scanned as before.
- **Reader**: the segment handle opens the zone map file with the other files (optional) and loads new entries incrementally when the index has grown past them (entries are immutable once written; CRC checked on load; loading stops at the first invalid entry). The scan splits `[start, end)` into runs of blocks that may match and iterates only those; records after the last summarized block are always scanned.
- **Range filters**: `LogFieldFilter.ValueRange(fieldIndex, min, max)` (inclusive). Equality = range with `min == max`. Checked per record and against block min/max.
- Validation: header log id and sequence must match the index header, entry size must match the segment schema; otherwise the zone map is ignored.

## Steps
1. ✅ Sub-plan.
2. ✅ `LogFieldFilter.ValueRange` + per-record range check.
3. ✅ `LogZoneMap` format (header, entry encode/decode, builder) + `LogSegmentFiles.ZoneMapExtension`.
4. ✅ Writer: accumulate, write, rollover partial entry, recovery/rebuild, option.
5. ✅ Reader: load in `SegmentHandle`, block runs in `Scan`.
6. ✅ Tests: skipping results equal full scan (flags, type ids, equality, ranges, reverse, limit, deleted), partial/torn/corrupt/missing zone map, recovery rebuild, rollover partial block, disabled option.
7. ✅ Benchmark: selective query with and without zone maps.

## Results
- 15 zone map tests (results equal a reference evaluation for all filter shapes, with and without zone maps; tampered summaries prove skipping; corrupt entry/header, missing file, rollover partial block, recovery truncation and rebuild, growing active segment, option validation). Mutation checks (deleted-flag mask, field check, recovery truncation, final entry, entry checksum, reverse run merging) each fail at least one test.
- Benchmarks: up to 27x faster selective queries on clustered data, no measurable overhead otherwise; see [05-performance.md](05-performance.md).

## Open
- Building zone maps for closed segments written before zone maps existed (maintenance job).
- Bloom filters for `Hash`/`Handle` equality (min/max of hashes is useless) – see [06-features.md](06-features.md).
- **Log-level zone file**: see [09-segment-summaries.md](09-segment-summaries.md).
- **Compressed index for closed segments** (idea): per-block columnar encoding using the zone map min/max (frame of reference + bit packing; time and position as deltas). The zone map entry gets the block's file offset. Open points: the deleted flag can't be set in place (separate deletion bitmap), point reads by id decode a whole block, time binary search needs time min/max per block. Best combined with compaction/compression maintenance of closed segments.

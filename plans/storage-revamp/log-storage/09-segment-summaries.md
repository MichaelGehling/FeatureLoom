# Log Storage – Segment summaries (sub-plan)

Parent: [log-storage.md](../log-storage.md)

## Goal
Queries skip whole closed segments that can't match without opening their files (directory search, three file opens, header parse) and without the time binary search (10–17 probe reads). Matters for cold starts, many segments and evicted handles.

## Decisions
- **One file per log**: `segments.sum` (does not match the index search pattern). Optional accelerator like zone maps: missing, foreign or corrupt files only disable skipping.
- **Header** (little-endian): magic `"FLSS"` u32 | u16 version | u16 reserved | 16 B log id | 16 B random file id (readers detect a recreated file) | u32 CRC-32 = 44 bytes.
- **Entries** (append-only, length-prefixed, one per closed segment): u32 entry length | u32 segment seq | i64 start time ticks (from the file name) | i64 index file length | i64 first record time ticks | i64 last record time ticks | u16 schema length | schema (`LogIndexSchemaCodec`) | one zone map entry for the whole segment (`LogZoneMap` entry format, count = record count) | u32 CRC-32C. Schema bytes are deduplicated on load (same `LogIndexSchema` instance).
- **Writer**: at rollover, after the final zone map entry, the `.zmp` entries are merged into one entry and appended (only if zone maps are enabled, the zone map covers all records and the segment is not empty). Best effort: IO errors never fail appends. When the writer creates the first segment of an empty folder, an existing summary file is deleted (sequences restart). A foreign or corrupt header makes the writer recreate the file; a torn tail is truncated.
- **Validity checks (reader)**: an entry is used only if
  - its sequence, file name start time and index file length match the listed index file (the length is taken from the directory enumeration). Any append after the summary (e.g. crash between summary and next segment, then reopen) changes the length; recovery truncation too. Reused sequences (folder emptied) differ in start time.
  - the segment is not the last one in the list (the active segment; directory entry lengths of open files may be stale on Windows).
  - Multiple entries per sequence: the last valid one wins.
- **Reader**: the summary file is loaded incrementally with the segment list refresh (new segments are created after their predecessor's summary is written, so a refresh triggered by a new segment sees the summary). Loading stops at the first invalid entry. `Scan` skips a segment if `first >= to`, `last < from`, the schema lacks a filtered field / required flag, or the zone map entry rules out a match (`SegmentFilter.MayMatchBlock`).
- Entries of removed segments stay until a later rewrite (maintenance).

## Steps
1. ✅ Sub-plan.
2. ✅ Format (`LogSegmentSummaryFile`) + zone map entry merge (`LogZoneMapBuilder.AddEntry`).
3. ✅ Writer (`LogWriter.SegmentSummary.cs`): append at rollover, header validation, torn tail, reset on empty folder.
4. ✅ Reader: `LogSegmentSummaryCache` loaded incrementally with the segment list (file lengths), skip in `Scan`.
5. ✅ Tests (`LogReaderSegmentSummaryTests.cs`): results equal reference across many segments; tampered summary proves skipping; corrupt/torn/missing/foreign file; reopen after crash (length check); reused sequences; disabled zone maps; schema change.
6. ✅ Benchmark (`LogReaderSegmentSummaryBenchmark`): many segments, with and without summary file.

## Results
- Tests: 15 new tests (net10), all LogStorage tests pass. Header is 44 bytes (magic, version, reserved, log id, random file id for detecting recreated files, CRC).
- Mutation checks (12): 11 caught (length check, start time check, last-segment rule, zone entry merge AND/min/max, torn-tail truncation, reverse index, `from` boundary, delete on empty folder, schema mismatch). Survivor: `to` boundary `>=` → `>` is equivalent (a segment starting exactly at `to` is still rejected by the time filter), performance only.
- Benchmark (100 segments × 1,000 entries, see [05-performance.md](05-performance.md)): warm selective queries 9–20× faster (`CountBatch` 257 → 29 µs, `CountTimeRange` 1,291 → 64 µs, `LatestOfOldBatch` 243 → 22 µs); cold one-shot reader 148.7 → 4.4 ms. Write path: one summary entry per rollover only, no per-append cost.

## Open
- Rewrite / compaction of the summary file (drop entries of removed segments).
- Summaries for old segments written before summaries existed (maintenance job).

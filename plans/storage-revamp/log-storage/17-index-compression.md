# Sub-plan: Index compression

Parent: [log-storage.md](../log-storage.md) (step 7) · Builds on: [10-compression.md](10-compression.md), [16-compaction.md](16-compaction.md) · Origin: [08-zone-maps.md](08-zone-maps.md) (idea)

Goal: closed segments with many tiny records don't pay more for the index than for the data. Implements `LogMaintenancePolicy.CompressIndex`.

## Measurements (scratch probe, 300k entries per scenario, Zstd, 4096 records per block, bytes per entry)
| Scenario | idx record | `.log` | `.log.zst` | idx zstd rows | idx zstd cols+delta | idx zstd shuffle+delta | idx gzip shuffle+delta |
|---|---|---|---|---|---|---|---|
| int payload, `None` header, no fields, burst times | 9 | 4.0 | 1.00 | 1.32 | 0.12 | 0.07 | 0.06 |
| same, 50 events/s | 9 | 4.0 | 1.00 | 4.51 | 1.66 | 1.30 | 1.33 |
| `Minimal` header, 2 B Raw field, type id, burst | 12 | 12.0 | 5.29 | 2.35 | 1.21 | 0.84 | 0.85 |
| same, 50/s | 12 | 12.0 | 5.29 | 5.76 | 2.80 | 2.16 | 2.22 |
| JSON ~130 B, `Full` header, Raw + Hash + type id, burst | 15 | 129.5 | 26.62 | 6.64 | 3.88 | 4.20 | 4.09 |
| same, 50/s | 15 | 129.5 | 26.62 | 9.33 | 5.55 | 5.51 | 5.21 |
- Tiny records: the uncompressed index is ~90 % of a compressed segment; shuffle+delta cuts the total ~4× (10 → ~2.3 B/entry at 50/s).
- Typical log entries: ~23 % less in total (41.6 → ~32 B/entry).
- Columnar + delta is far better than row-wise; byte shuffle helps most for tiny schemas; GZip ≈ Zstd here.

## Decisions
- **Opt-in** `LogMaintenancePolicy.CompressIndex` (default false), applied with segment compression (`CompressAfter`, same codec). Stays opt-in after measuring (see Findings): index scans cost ~2.4× CPU per entry and point reads 1.2–1.4×, which only pays off for tiny entries; recommended there.
- **Same file**: the `.idx` is replaced (temp file + `File.Replace`) by a compressed index file; no new file type, listing, retention, archiving and snapshots are unchanged.
  - Layout: index header (settings bit 1 `CompressedRecords`) | descriptor (48 B, CRC-32C) | deleted bitmap (1 bit per record, mutable) | compressed blocks | block table (per block: u32 compressed size + first record, raw) .
  - Index header: unknown settings bits are rejected from now on.
- **Block encoding**: fixed records per block (power of two, ~16 KB uncompressed; 64 KB at first, reduced after measuring point reads); delta of time offset and position (wrapping), byte shuffle (byte b of record i → b * n + i), then the codec's block compression.
- **Deletes**: the Deleted flag goes to the bitmap in place (one byte write, same crash model as the flag in an uncompressed index); readers OR it into decoded records. Compromise (accepted): 0.125 B/entry overhead.
- **Readers**: `SegmentHandle` serves index reads from a `LogCompressedIndexReader` (last two decoded blocks cached, LRU); time / `Ascending` field binary searches first narrow to one block via the block table's first records.
- **Handle staleness**: readers that opened the uncompressed `.idx` before it was replaced would miss later deletes. On a segment list refresh, handles of closed segments whose `.idx` length differs from the open file are retired. Same-process writers signal the change immediately, other processes within `SegmentListRefreshInterval`.
- **Writer paths** read closed indexes through an internal `LogIndexFile` (uncompressed or compressed): closed-segment deletes incl. secure delete and journal replay, handle-table scan, monotonic restore, retention timestamps, `CompressSegment`.
- **Crash safety**: the temp file is complete, flushed and verified (all blocks decoded and compared) before it replaces the index; leftover `segment.*.idx.tmp` files are deleted on open. Maintenance compresses indexes of already compressed segments too (option enabled later, interrupted pass); checked segments are remembered per writer.
- Public manual API `LogCompressedIndex.CompressIndex(indexFile, compression, recordsPerBlock, cancellationToken)` like `CompressSegment` (`recordsPerBlock` 0 = default; public because tests can only use public APIs).
- **Not included**: decompression back to an uncompressed index; zone maps / `segments.sum` stay uncompressed (small).

## Steps
1. ✅ Format: header setting, `LogCompressedIndex` (compress, block transform, verify, replace), `LogCompressedIndexReader` (descriptor, table, block cache, bitmap).
2. ✅ `LogIndexFile` for writer paths; secure delete, handle scan, monotonic, retention, `CompressSegment`.
3. ✅ Readers: `SegmentHandle` integration (.NET and net48 variants), binary search narrowing, handle retirement on replaced index.
4. ✅ Maintenance: option, compression step, catch-up on already compressed segments, `segments.sum` update, leftover cleanup, `LogMaintenanceResult.CompressedIndexes`.
5. ✅ Tests (`LogCompressedIndexTests`, 14): all query kinds and point reads equal before/after (records per block 1/8/default, 4 and 8 B positions, partial last block), invalid records per block, size reduction for tiny entries (> 3×), maintenance with deletes and secure delete reaching an open reader, catch-up and `.idx.tmp` cleanup, writer reopen (monotonic restore, rebuilt handle table), damaged descriptor / block table rejected.
6. ✅ Docs: option doc, `FileFormats.md` §2/§7.1/§7.3/§9/§11, skill file, `02-operations.md`, `log-storage.md`.

## Findings
- Done. LogStorage/MessageLog tests pass on net11/10/9/8/48; full net11 suite passes.
- Closed-segment deletes already hold `maintenanceLock`, so index compression can't lose a concurrent delete.

### Read costs (`LogReaderIndexCompressionBenchmark`, BDN short job, net11)
Setup: 1M entries in one closed compressed segment, 4 B payload, `Minimal` header, 14 B index record (time, 4 B position, flags, 4 B `Ascending` seq, 1 B level; 20 ms grid with pseudo-random jitter and level). Per-entry rows are ns/entry; windows are 1000 entries at changing positions.

| Method | GZip segment, plain idx | GZip segment, compressed idx | Zstd segment, plain idx | Zstd segment, compressed idx |
|---|---|---|---|---|
| CountAll (ns/entry) | 13.8 | 42.4 | 13.5 | 32.7 |
| CountLevel (ns/entry) | 17.9 | 46.6 | 17.6 | 37.1 |
| QueryAll (ns/entry) | 185 | 208 | 176 | 186 |
| CountTimeWindow (µs) | 109 | 98 | 113 | 77 |
| CountSeqWindow (µs) | 47 | 135 | 51 | 106 |
| Latest100 (µs) | 65 | 23 | 65 | 23 |
| TryReadRandom (µs) | 152 | 182 | 71 | 98 |
| TryReadSequential (µs) | 2.9 | 2.9 | 2.8 | 2.8 |

- Size: `.idx` 14.0 MB → 2.2 MB (15.8 %, GZip 15.7 %); `.log` 12.0 MB → 5.0 MB (Zstd). Closed segment total 19.0 → 7.2 MB (2.6×). Single-shot index compression of 1M records: Zstd ~93 ms, GZip ~210 ms.
- Point reads (`TryReadRandom`) include the segment block decode, hence GZip vs Zstd differences in both index modes.
- Block size (earlier runs, Zstd, before the decode optimization and second cache slot): 4096 records/block (64 KB) 12.9 % size, `TryReadRandom` 150 µs, `CountAll` 30 ns; 1024 (16 KB) 15.8 %, 97 µs, 36 ns; 256 (4 KB) 25.1 %, 88 µs, 58 ns. 16 KB chosen: point reads near the uncompressed index for +2.9 points of index size.
- Scratch probe split per 4096-record block: Zstd decompression ~36 µs, decode (unshuffle + delta) ~45 µs → `Decode` rewritten with unchecked per-column unshuffle (little-endian; bytewise fallback for big-endian). Probe numbers were noisy; decisions are based on BDN.
- Two-slot block cache: compressed Zstd `CountTimeWindow` 151 → 113 µs (start and end searches touch different blocks). `Latest100` dropped between runs in both index modes (compressed 41 → 23, plain 83 → 65 µs), so that gain is not attributed to the cache.
- `CountSeqWindow` stays ~2× slower: the zone map run around a 1000-entry window (1024-record zone blocks) spans 2–3 index blocks (~1170 records each), each decoded at ~20 µs. Cursor chunks are already bounded to the run.
- Binary searches (all index kinds) now read the remaining range at once when it fits 4 KB (`SegmentHandle.SearchTailBytes`) and finish in memory: uncompressed `CountTimeWindow` 147 → 110 µs, compressed Zstd 113 → 77 µs. Follow-up for uncompressed indexes (end probe + interpolation window): `CountTimeWindow` 110 → 42 µs, `Latest100` 65 → 28 µs; see [05-performance.md](05-performance.md). The table above predates it.
- Default-on rule (e.g. only when the index outweighs the compressed segment): not added; the option stays a per-log decision.

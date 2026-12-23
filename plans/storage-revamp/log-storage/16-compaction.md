# Sub-plan: Id-stable compaction

Parent: [log-storage.md](../log-storage.md) (step 7) · Concept: [02-operations.md](02-operations.md) · Builds on: [10-compression.md](10-compression.md)

Goal: closed segments with deleted entries take (almost) no space for the deleted records, without changing entry ids, index positions or the crash-safety model. Implements `LogMaintenancePolicy.CompactClosedSegments`.

## Decisions
- **Compaction = zero-fill during compression.** When a closed segment is compressed with `CompactClosedSegments` (default true), the records of deleted entries are zeroed in the compressed output (same layout as secure delete: length information kept, CRC and rest zeroed). Zero runs compress to almost nothing (Zstd/Deflate), so the deleted records cost (nearly) no disk space.
  - Index, positions, block table and uncompressed length stay unchanged: ids are stable, no index rewrite, readers need no position mapping. Crash safety is that of compression (single temp file + rename).
  - The uncompressed `.log` is never modified; uncompressed segments are not compacted (option doc: "before compression").
- **Footer flag `Compacted`** (container footer byte 5; byte 4 is the version, now u8): readers never decode records of deleted entries of a compacted segment, like in secure-delete segments. Also applies to entries deleted after compaction (their records stay intact but are not returned), so behavior per segment is deterministic. Unknown flag bits are rejected.
- **Rejected alternative: holes** (dropping deleted bytes from the container with logical block starts, footer v2). Saves the decompression of zero runs, but needs position mapping in `FindBlock`/`Read`, read-ahead across holes, `RewriteRecords` and validation changes; the disk-space gain over zero-fill is negligible.
- `gzip -dc` / `zstd -dc` output the uncompressed segment with zeroed deleted records.
- Handle-table rebuild can't restore sources from zeroed records (as with secure delete); such handles are still never reassigned.
- **Not included**: recompaction of already compressed segments when more entries are deleted later; done separately in [19-recompaction.md](19-recompaction.md) (`RecompactThreshold`, affected blocks rewritten via `RewriteRecords`).

## Steps
1. ✅ Footer: `Version` (u8) + `Flags` (u8), `LogCompressedSegmentFlags.Compacted`; `RewriteRecords` keeps the flags.
2. ✅ Internal `LogCompressedSegment.Compress` overload with deleted records / `CompressSegment(..., compact = true)`: zeroes deleted records per block (`LogWriter.ZeroRecord`); maintenance passes `CompactClosedSegments`.
3. ✅ Readers: `SegmentHandle.DeletedRecordsZeroed` (secure delete or compacted) in `LogReader` record reads.
4. ✅ Tests: `LogMaintenanceTests` (zeroed layout + stable positions/ids, option off keeps deleted records readable, delete after compaction + secure delete keeps the flag, compressed size with 90 % deleted incompressible entries > 4× smaller), `LogCompressedSegmentTests.Open_ChecksVersionAndFlags`.
5. ✅ Docs: option doc, `LogWriter` remarks, `FileFormats.md` §1/§6.6/§6.7/§6.8, skill file, `02-operations.md`, `log-storage.md`.

## Findings
- Tests: net11 345, net10 336, net9 336, net8 329 pass; net48 327 + known-flaky `ReaderProcess_FollowsWriterProcess` (passed alone). Full net11 suite: 3034 passed, 5 skipped.
- Existing test `EnablingSecureDelete_OnCompressedSegment_ZeroesEarlierDeletedEntries` needed `compact: false`: with the default on, deleted records no longer survive compression.
- Not measured: decompression cost of zero runs (expected negligible; zstd/deflate decode long runs fast).
# Sub-plan: Recompaction of compressed segments

Parent: [log-storage.md](../log-storage.md) (step 7) · Builds on: [16-compaction.md](16-compaction.md), [12-secure-delete.md](12-secure-delete.md)

Goal: entries deleted after their segment was compacted also stop taking disk space, without changing ids, positions, index or zone maps. Implements `LogMaintenancePolicy.RecompactThreshold`.

## Decisions
- **Recompaction = zeroing via `RewriteRecords`** (as secure delete on compressed segments): only blocks with records to zero are decompressed, zeroed and recompressed; other blocks are copied. Temp file + validation + `File.Replace`; footer flags kept.
- **Hint journal `compaction.jnl`** (u64 entry ids little-endian, no header): the footer (48 B, no spare bytes) and `segments.sum` have no room for a "deleted since compaction" count, and finding unzeroed deleted records by decoding is too expensive per pass.
  - Appended by non-secure deletes in closed segments without `.log` file (compressed), after the index flag is persisted. Not flushed; IO failures only log a warning.
  - Only a hint: readers never return deleted entries of compacted segments, so a lost, torn or foreign entry at most leaves a hidden record unzeroed or zeroes a record of a deleted entry. Entries are verified against the index (deleted flag, compacted footer) before zeroing.
  - Guarded by `maintenanceLock` (closed-segment deletes hold it), so no race with compression: deletes before the compression are zeroed by the compaction itself.
- **Threshold**: a segment is rewritten once its journaled deleted records reach `RecompactThreshold` × uncompressed length (default 0.25; null disables, also the journaling). Bounds the write amplification (whole file rewritten) to about 4× the freed uncompressed size. Pending entries stay journaled across passes and reopen.
- **Pass step** after compression, under `maintenanceLock` for the whole step (closed-segment deletes wait). Entries of removed, uncompressed, uncompacted, damaged segments, foreign entries (sequence ≥ active) and entries not flagged deleted are dropped; the journal is rewritten only if something was dropped (deleted when empty).
- Failures: `InvalidDataException` (damaged file) drops the segment's entries with a warning; IO errors keep them for the next pass (automatic: logged; explicit `RunMaintenanceAsync`: thrown after the journal was rewritten). Cancellation keeps unprocessed entries.
- `LogMaintenanceResult.RecompactedSegments`.
- **Out of scope**: segments compressed without compaction (readers may return their deleted entries), secure-delete segments (zeroed on each delete), uncompressed segments (zeroed at compression). The automatic loop is not started for recompaction alone, and deletes don't wake it (passes run on open, rollover and at least hourly).

## Steps
1. ✅ Option `RecompactThreshold` (validated 0..1), journal append in `TryDeleteInClosedSegment`, `LogWriter.Recompaction.cs` (pass step), `LogMaintenanceResult.RecompactedSegments`, journal deleted when a log folder starts empty.
2. ✅ Tests: `LogMaintenanceTests` (zeroed layout + stable positions/ids, threshold across reopen, 90 % deleted incompressible entries > 4× smaller, dropped foreign / uncompacted / not deleted entries, no journal when disabled or with secure delete, entries of removed segments dropped, option validation); `LogCrashRecoveryTests` with random threshold (0 / 0.25) and `compaction.jnl` among the damaged optional files.
3. ✅ Docs: option doc, `FileFormats.md` §2/§6.7/§12, `16-compaction.md`, `log-storage.md`, skill file.

## Findings
- Tests: LogStorage + MessageLog + DiskSpace net11 415, net10 406, net9 406, net8 399, net48 398 pass.
- Not measured: whether the fuzz seeds actually trigger a recompaction; the rewrite cost (same code path as secure delete on compressed segments).

# Sub-plan: Archiving and snapshots

Parent: [log-storage.md](../log-storage.md) (step 7a) · Concept: [04-archiving.md](04-archiving.md) · Builds on: [14-retention.md](14-retention.md)

Goal: keep segments removed by retention in an archive folder instead of deleting them, create consistent snapshots of a running log, and read both with the normal `LogReader` (alone or combined with the live log through `MultiLogReader`).

## Decisions
- **Archive folder = log folder layout**: segment files plus `types.map`, `handles.tbl` and `schema.def` (log id). Readable with `LogReader` (it already never writes); no separate read-only API is needed. Live and archive segments have distinct sequences, so `MultiLogReader` over both yields the full history.
- **Retention archiving**: `LogRetentionPolicy.ArchiveDirectory` (null = delete, default). Removed segments are moved there instead of deleted (same contiguity, limits and locks as deletion; `RemovedSegments` counts them). `MaxTotalSize` covers the live folder only; the archive is not limited.
  - Per pass, before the first move: create the folder, reject an archive of another log (`schema.def` with another log id: `InvalidOperationException`; automatic passes log and retry), copy `types.map`, `handles.tbl` (up to the flushed end) and `schema.def` (read under `writeLock`; written via temp file + replace, skipped if unchanged). Metadata is copied before the segments, so archived records never reference unknown types or handles.
  - Per segment: `.idx` moved first (the segment disappears from the live log at once, like deletion), then all other files (temp files are deleted). Existing target files are overwritten (a repeated move after a crash).
  - Moves across volumes are copy + delete (`File.Move`); readers with open handles keep reading (delete sharing).
  - Recovery (on open and per pass): live files of a sequence below the oldest live `.idx` are moved to the archive if it holds that sequence's `.idx`, deleted if the archive exists without it, and kept if the configured archive folder is missing (e.g. unavailable drive), so no archived data is lost.
  - `ArchiveDirectory` must differ from `Directory`.
- **Snapshot**: `LogWriter.CreateSnapshotAsync(targetDirectory)` → `LogEntryId` end id (the snapshot holds exactly the entries with smaller ids).
  - Target must not exist or be empty and differ from the log folder; on failure the files created so far are removed.
  - Queued appends are drained; `maintenanceLock` + `deleteLock` are held for the copy (no compression, retention or deletes meanwhile; appends continue). Under `writeLock` briefly: flush streams to the OS, capture the active segment's ends (`.log`, `.idx`, `.zmp`) and the metadata bytes (`types.map`, `handles.tbl`, `schema.def`, `segments.sum`).
  - Copies all files of closed segments (except temp files) and the captured prefix of the active segment; the copy is a valid log folder (the active segment's partial zone map is completed on writer open). Target files are flushed to disk.
  - Plain copies; hard links are not available in the BCL on all targets (later option).
- **Re-attach**: archived segment files moved back into a log folder are picked up like any segment (by readers on refresh, by the writer on open). Not automated.
- **Not included**: archive size limits, archiving of `segments.sum` / zone-map-only summaries for archives (zone maps `.zmp` are moved with the segment).

## Steps
1. ✅ Options: `ArchiveDirectory` doc + validation; `LogMaintenanceResult` doc.
2. ✅ Retention archiving: archive preparation (log id check, metadata copy), move order, leftover recovery with archive, list-change signal for archive readers (`LogWriter.Archive.cs`, `LogWriter.Retention.cs`).
3. ✅ Snapshot API (`LogWriter.Snapshot.cs`).
4. ✅ Tests (`LogArchivingTests`, 11 tests): archiving incl. handle filter on the archive, `MultiLogReader` over archive + live, open archive reader, foreign archive, invalid options, interrupted archiving recovery (archive present / missing), re-attach; snapshot (closed, compressed, active prefix, deletes, queued appends, zone maps), concurrent appends with rollovers, empty active segment, writer continues a snapshot, invalid targets, cancellation, disposed writer.
5. ✅ Docs: `FileFormats.md`, `04-archiving.md`, `log-storage.md`, `LogWriter` remarks.

## Findings
- The active segment's prefix is immutable except the index header of an empty segment (rewritten on the first append), so for an empty active segment the snapshot reads the prefixes under the write lock; otherwise they are copied without blocking appends.
- Disposing the writer waits for a running snapshot (it needs the maintenance lock).
- Caveat (not tested): a rebuilt live `handles.tbl` (new file id after damage) replaces the archive copy; handles only used by archived segments may then be missing there, so source filters on the archive may miss those entries (handle values in the records stay intact).
- Untested: legacy Windows delete-pending semantics for moves while readers hold files open (tests run on NTFS with POSIX semantics).

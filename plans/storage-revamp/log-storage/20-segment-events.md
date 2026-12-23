# Sub-plan: Segment events (MessageFlow hook for maintenance)

Parent: [log-storage.md](../log-storage.md) (step 7) · Builds on: [15-archiving.md](15-archiving.md), [10-compression.md](10-compression.md)

Goal: applications react to maintenance results, e.g. a CLI script moves archived segment files from the archive folder to remote storage (S3).

## Decisions
- **API**: `LogWriter.SegmentEvents` (`IMessageSource<LogSegmentEvent>`, backed by a `Sender<LogSegmentEvent>`). `LogSegmentEvent`: `Kind`, `SegmentSequence`, `LogDirectory`, `Directory` (archive folder for `Archived`, else the log folder), `Files` (full paths after the operation, ordinal order; for `Deleted` the deleted files), `Time` (UTC).
- **Kinds**: `Compressed`, `IndexCompressed`, `Recompacted`, `Deleted` (retention without archive), `Archived` (retention into `ArchiveDirectory`).
- **Delivery**: synchronous on the maintenance pass thread after each completed operation, outside all writer locks (handlers may call the writer, e.g. deletes). Slow handlers delay the pass, not appends; connect a queue (e.g. `QueueForwarder`) for long-running scripts.
- **Handler exceptions** are logged (`OptLog`) and never fail maintenance.
- **At most once**: an event lost by a crash or a missing handler is not repeated. Consumers should use the event as a trigger and process all segment files found in the folder (e.g. `LogSegmentFiles.IndexSearchPattern`). Archive metadata (`schema.def`, `types.map`, `handles.tbl`) stays in the archive; copy it along so a remote copy stays readable.
- No file listing or event allocation when no sink is connected.
- **Not included**: rollover ("closed") events (rollover runs under `writeLock` in the append path), snapshot events (the caller awaits `CreateSnapshotAsync`), key state merges. Possible extensions.

## Steps
1. ✅ `LogSegmentEvent` / `LogSegmentEventKind`, `LogWriter.Events.cs`, sends in `CompressDueSegments`, `TryRemoveClosedSegment`, `RecompactSegments`.
2. ✅ Tests (`LogSegmentEventTests`, 6 tests): compression / index compression / recompaction events with existing files, archived event with archive files, handler moving archived files away and deleting via the writer without deadlock, deleted event with removed files, throwing handler, automatic maintenance.
3. ✅ Docs: `LogWriter` remarks, `log-storage.md`, skill file.

## Findings
- Tests: LogStorage + MessageLog + DiskSpace net11 421, net10 412, net9 412, net8 405, net48 404 pass; full net11 suite 3110 passed, 5 skipped.

# Log Storage – Archiving and backup

Parent: [log-storage.md](../log-storage.md)

## Archiving & backup
Goal: backup/archive = plain file copy/move of segment + index files (+ lookup table + schema).
- **Self-describing files**: each `.idx` header carries schema, reference time, segment sequence and log id; segment file names include sequence and start time (`<name>.<seq>.<yyyyMMddHHmmss>.log`) → no name collisions when archives from different times are combined.
- **Closed segments are immutable** except for: delete flags (in-place in `.idx`), compaction and compression (both replace files via temp file + atomic rename). A copy of a closed segment pair is therefore always consistent; at worst it misses later delete flags.
- **Lookup tables** are append-only and flushed before referencing index records → copying the table file at any time after the segments yields a consistent superset. Archive copies the table along with the segments.
- **Active segment**: copying while writing may produce a torn tail; the regular truncated-tail recovery handles it on open. For exact snapshots use the API below.
- **API**:
  - `CreateSnapshotAsync(targetDir)`: flush, briefly pause lifecycle jobs (compaction/compression/retention), copy closed segment pairs + table + schema (hard links where supported), resume.
  - Retention action configurable: `Delete` (default) or `MoveTo(archiveDir)` → archiving instead of deletion via plain file move.
  - `LogReader.OpenReadOnly(dir)`: open an archive folder as a read-only log; combinable with live logs through `MultiLogReader`.
  - Re-attach: moving archived files back into a log folder is picked up on next open/rescan (schema per segment, so older layouts stay readable).

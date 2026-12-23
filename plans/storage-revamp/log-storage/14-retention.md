# Sub-plan: Retention

Parent: [log-storage.md](../log-storage.md) · Decision: D9 in [overview.md](../overview.md)

Reader-safe removal of old closed segments by `LogRetentionPolicy` (`MaxAge`, `MaxSegmentCount`, `MaxTotalSize`, `MinFreeDiskSpace`; all optional, all set limits apply).

## Decisions
- **Oldest first, contiguous**: only a prefix of the closed segments is removed (a segment only after all older ones), so the log never has holes (like Kafka). The active segment is never removed.
- **Limits**:
  - `MaxSegmentCount`: at most N closed segments remain (0 removes all closed segments).
  - `MaxTotalSize`: all files of all segments (data `.log` / `.log.gz` / `.log.zst`, `.idx`, `.zmp`; the active segment counts, but is never removed) stay at or below the limit. Checked per pass, so the active segment can overshoot it until the next pass.
  - `MaxAge`: a segment is removed when its newest entry (index timestamp of the last record; header base time if empty) is older than `MaxAge`. Checked oldest first; the first segment that is not expired ends the check and sets the next due time.
  - `MinFreeDiskSpace` (safeguard): while the free space of the log folder's volume (available to the user) is below it, further oldest closed segments are removed until the removed size (including those due by the other limits) covers the shortfall. The automatic loop checks it at least every `FreeDiskSpaceCheckInterval` (default 1 min), so space taken by other applications is noticed between rollovers. With an archive, a segment is only moved while the archive volume keeps at least `MinFreeDiskSpace` afterwards (an archive on the same volume never gets segments by the safeguard, moving would free nothing); kept segments and unknown free space log one warning until the shortage ends. Free space comes from `FreeDiskSpaceProvider` (seam for quotas and tests) or `FeatureLoom.Helpers.DiskSpace` (`GetDiskFreeSpaceEx` on Windows, also UNC and mounted folders; `DriveInfo`/statfs elsewhere).
- **Runs in the maintenance pass** (before compression, so expiring segments aren't compressed first): automatic loop (`AutoRun`) on open, after rollovers and when the next segment expires; `RunMaintenanceAsync` runs it on demand. The loop runs if compression or any retention limit is set.
- **Locks**: each segment is removed under `maintenanceLock` → `deleteLock` (excludes compression and closed-segment deletes of the same segment); appends are not blocked.
- **File order**: `.idx` first (the segment disappears for readers, which list index files), then `.zmp`, data file(s) and leftover compression temp files. A failing `.idx` deletion stops the pass (contiguity); automatic passes log it and retry later, `RunMaintenanceAsync` throws.
- **Crash safety / leftovers**: files of a sequence below the oldest remaining index file can only be leftovers of retention; they are deleted on open and in each retention pass.
- **Readers**: segment files are opened with `FileShare.Delete`, so deletion never fails because of readers. Running reads keep reading the removed segment (Unix unlink semantics; Windows NTFS POSIX delete semantics); cached handles of removed segments are retired when the segment list is rebuilt. New queries and direct reads no longer see it (same-process readers are signaled immediately, other processes after `SegmentListRefreshInterval`). A segment removed between listing and opening is skipped (existing behavior). `MessageLogReader` positions in removed segments continue with the oldest remaining entry.
- **`segments.sum`**: entries of removed segments are harmless (keyed by sequence); the file is compacted (rewritten with a new file id via temp + `File.Replace`, readers reload) when stale entries outnumber live ones.
- **Not touched**: `handles.tbl` (values stay interned), `types.map`, `schema.def`. Removed files are deleted, not overwritten, also with secure delete (documented).
- **Result**: `RunMaintenanceAsync` returns `LogMaintenanceResult` (compressed and removed segment counts) instead of an `int`.
- **Deferred to 7a**: retention action `MoveTo(archiveDir)`.

## Steps
1. ✅ Options: validation (no negative limits), docs; maintenance loop start condition; `LogMaintenanceResult`.
2. ✅ Retention pass in `LogWriter.Retention.cs`: segment listing with sizes, limit evaluation, ordered deletion, leftover cleanup, next due time, list-change signal, failed-compression bookkeeping.
3. ✅ Leftover cleanup on open; `segments.sum` compaction.
4. ✅ Tests (`LogRetentionTests`, `MessageLogStorageTests`): each limit, combined limits, active segment kept, compressed segments, open stream keeps reading / new queries and direct reads skip removed segments, MessageLogReader position in a removed segment, leftover recovery, summary compaction, automatic loop, invalid options.
5. ✅ Docs: `FileFormats.md` (retention order, recovery, `segments.sum` rewrite, readers), `02-operations.md`, `log-storage.md`, `LogWriter` remarks.
6. ✅ Free disk space safeguard: `MinFreeDiskSpace`, `FreeDiskSpaceCheckInterval`, `FreeDiskSpaceProvider`, `DiskSpace` helper; tests (`LogRetentionTests.MinFreeDiskSpace_*`, `AutoRun_ChecksFreeDiskSpaceWithoutRollover`, `DiskSpaceTests`).

## Findings
- Readers kept cached handles of removed segments, so `TryReadAsync` still returned their entries. Fixed: a rebuilt segment list retires cached handles of unlisted segments (running reads finish first), and `TryReadAsync` refreshes the list when a writer of the process signaled a change (one volatile read otherwise). Other processes see the removal after `SegmentListRefreshInterval`.
- Open handles keep reading removed files on this machine (Windows, NTFS POSIX delete semantics), verified by `OpenStream_KeepsReadingAnOpenSegment_SkipsRemovedOnes` on net9.0, net10.0 and net11.0 (the test needs `QueryStreamAsync`, which the netstandard2.0 build used by net8.0/net48 lacks). Legacy Windows delete-pending semantics (before Windows 10 1809/1903, or non-NTFS) were not tested.
- `DiskSpace` was only run on Windows; the Unix path (`DriveInfo` on the folder path, statfs) is untested (no Linux .NET environment available).

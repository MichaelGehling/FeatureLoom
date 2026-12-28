# Log Storage – MessageFlow integration (MessageLog / MessageLogReader)

Parent: [log-storage.md](../log-storage.md)

## Goal
`MessageLog<T>` and `MessageLogReader<T>` can optionally use a LogStorage log, so messages survive restarts and consumers can replay from a persisted position without gaps or duplicates (late-joining, restarting or slow consumers; see "Live tailing reader" in [06-features.md](06-features.md)).

## Design
- **`MessageLog<T>` + `LogWriter`** (optional constructor argument): every added message goes into the circular buffer (unchanged in-memory window, long ids) and is queued to the writer (`Enqueue`, group commit, no per-message task). Write errors go to an optional handler. `Reset` only clears the buffer. The buffer ids are not persisted; storage consumers use `LogEntryId`s.
- **`MessageLogReader<T>` + `LogReader`** (new constructor): reads entries of `T` from the log in id order, starting at `Position` (`LogEntryId`, inclusive; default: start of the log; `LogReader.GetEndId()` = only new entries). `Position` advances after each forwarded message, so consumers can persist it and resume. Catch-up runs in batches (`ReadBatchAsync`; unreadable entries are skipped); then the reader waits for new entries.
- **LogStorage additions**:
  - `LogQuery.FromId` (inclusive) / `ToId` (exclusive): id range filter; segments outside the range are skipped, the range within a segment narrows the scanned index records.
  - `LogReader.GetEndId()`: id following the last entry visible to the reader (`(lastSequence, count)`; default id for an empty log).
  - `LogReader.WaitForEntriesAsync(fromId, timeout, ct)`: completes with true as soon as `GetEndId() > fromId`. Writers of the same process wake waiters immediately (per-folder write signal next to the segment list change counter, raised after each stream flush); writers of other processes are detected by polling (`ExternalWritePollInterval`, default 100 ms).
  - Write signal cost on the writer: one interlocked increment plus a volatile read per flush (no allocation without waiters).
- Interleaved entries of other payload types and deleted entries are skipped (the position moves past them). Entries removed by retention are skipped silently.

## Steps
1. ✅ `LogQuery.FromId` / `ToId` in `LogReader.Scan` (+ tests incl. reverse, rollover, limit).
2. ✅ Write signal (`LogSegmentListChanges.Counter`), `LogReader.GetEndId`, `WaitForEntriesAsync` (+ tests: in-process wake-up, timeout, cancellation, polling for an external writer).
3. ✅ `MessageLog<T>` storage option (+ tests: persisted, error handler).
4. ✅ `MessageLogReader<T>` storage mode (+ tests: replay + follow, resume from `Position`, other types skipped, async forwarding).
5. ✅ Docs: XML docs, plan status.
6. ✅ Multi-process: one writer process, any number of reader processes (see below).
7. ✅ Position store: `ILogPositionStore` (`TryLoadAsync` / `TrySaveAsync`) with `StorageLogPositionStore` (FeatureLoom `Storages`, e.g. `TextFileStorage` / `MemoryStorage`). `MessageLogReader<T>` takes an optional store: the first `Run` continues from the stored position (precedence over `startPosition`), saves every `PositionSaveInterval` (default 1 s; also while idle; zero = after every batch) and when the loop ends. At-least-once: after a crash, messages since the last save are forwarded again. Save failures are logged and retried (idle retry at least every 100 ms); an unreadable stored position faults `Run` instead of silently starting elsewhere.
8. ✅ Cross-process wake-up: kept polling (`LogReader.ExternalWritePollInterval`, default 100 ms, configurable; a poll checks the length of the last index file, the segment list check is throttled by `SegmentListRefreshInterval`). Not done: a writer-side signal per flush (kernel call on the append hot path, paid even without external readers), named `EventWaitHandle` (Windows only in .NET), `FileSystemWatcher` (size changes of files held open are reported late or not at all). Revisit if lower cross-process latency is needed (e.g. a signal only from the flush loop, rate-limited).

## Multi-process (single writer, parallel readers)
- **Writer lock**: `LogWriter` holds `writer.lock` with `FileShare.None` for its lifetime; a second writer (same or other process) gets an `InvalidOperationException`. Released by the OS on process exit; local file systems only (not reliable on network shares).
- **Type ids**: readers resolve payload type ids by name from `types.map` (not from their own registry) and reload the map when it grew, so types registered later by the writer are found; unknown persisted ids are imported into the reader's registry.
- **`types.map` v2, append-only** (CRC-32C per entry, torn tail ignored by readers and truncated by the writer): replacing the file is not possible while readers hold it open on Windows (rename-over fails with access denied) and briefly hides the path. A missing map of a non-empty log is an error (retried, then `IOException`) instead of "no types", since that silently skipped entries.
- **New segments**: the folder's last-write time is updated lazily on NTFS, so readers also probe for the next segment's index file when the cached stamp is unchanged.
- **Tests**: `LogStorageSharingTests` (in-process), `LogStorageMultiProcessTests` (writer in a child process, `MessageLogReader` following in the test process). Before the fixes the two-process test lost entries in 2–3 of 15–35 runs; after them 0 failures in repeated loops on net10, net8 and net48.
- **Known risks** (not addressed, not observed in the test loops): `HeaderMode.None` tailing relies on the segment file length; index records could become visible before buffered payload bytes if buffers auto-flush in that order; a reader opened on an empty segment may keep a stale base time after `RewriteHeader`; queries skip undecodable records silently, so a follower would move past them.

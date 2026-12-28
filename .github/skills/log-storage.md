---
applyTo: "**/LogStorage/**"
---
# LogStorage (embedded append-only log)

## Where things are
- Code: `FeatureLoom.Core/LogStorage/`, namespace `FeatureLoom.LogStorage`. Tests: `FeatureLoom.Tests/LogStorage/`. Benchmarks: `FeatureLoom.PerformanceTests/LogStorage/`.
- **Byte-level spec: `FeatureLoom.Core/LogStorage/FileFormats.md`.** Read the relevant section before touching any file format, write order or recovery; update it with every format or ordering change.
- User guide: `FeatureLoom.Core/LogStorage/README.md`. Its examples are mirrored in `LogStorageGuideTests`: change both together.
- Plans and decisions: `plans/storage-revamp/log-storage.md` (status, next steps) and its sub-plans in `plans/storage-revamp/log-storage/`.
- MessageFlow integration: `LogWriterSink`, `MessageFlow/Endpoints/MessageLog.cs` / `MessageLogReader.cs`, `LogPositionStore`.
- `LogWriter` is a `sealed partial` class split by concern; find the right partial first:
  - `LogWriter.cs`: ctor (open + recovery order), append path, rollover, `Dispose`, class remarks (feature overview)
  - `.Queue.cs`: async group commit (`AppendAsync`, `AppendManyAsync`, `DrainAsync`)
  - `.Maintenance.cs`: maintenance loop, `RunMaintenanceAsync`, compression of closed segments and their indexes, option validation
  - `.Retention.cs` / `.Archive.cs`: retention, archive moves, leftover recovery
  - `.IndexRepair.cs`: detection and rebuild of lost or damaged `.idx` files on open, roll-forward of the active index; the records are recreated by `LogIndexRebuilder`
  - `.Snapshot.cs`: `CreateSnapshotAsync`
  - `.SecureDelete.cs`, `.ZoneMap.cs`, `.SegmentSummary.cs`, `.HandleFields.cs`, `.Monotonic.cs`
  - `.KeyState.cs`: key state (per-append key tracking, `.key` file at rollover, merge into `keys.state`, retired values); key types in `LogKeyState.cs`, files in `LogKeyStateFiles.cs`, encoding in `LogKeyCodec.cs`
- `LogReader` (`.cs`, `.Handles.cs` segment handle cache, `.SegmentHandle*.cs` open/reads/searches/zone maps of one segment, `.HandleFields.cs`, `.KeyState.cs` latest-value/series queries, `.Batch.cs` batches with continuation, `.Aggregation.cs` counts by field value / time) never writes; it also reads archives and snapshots. `MultiLogReader` merges logs by timestamp.
- Record framing (`LogIndexSchema.Framing`): `LogBinaryRecordFraming` (default) and `LogTextRecordFraming` (one readable line per record, FileFormats.md §6.10). Storage code never calls them directly but uses the internal `LogRecordFramer`, which selects by schema; don't assume a header size, zeros in cleared records or a missing record end either (text records end with a newline, also with `None`).
- Payload codecs (`ILogEntryCodec<T>`, chosen per type in `LogPayloadTypeRegistry`): JSON (default), `DelegateLogEntryCodec`, `SelectiveLogEntryCodec` (adapter for the general `FeatureLoom.Serialization.SelectiveSerializer`; value formats in `CompactValueCodecs.cs`). The selective format is persisted (FileFormats.md §6.9, pinned by `SelectiveSerializerTests.Format_IsStable`) and has no version: never change the encoding of an existing member type, also not by giving a type that is stored as JSON so far a compact form.
- Consumers of `LogReader.Scan` set `cursor.IsDiscarded = true` for entries they can't use (unreadable record, failed decoding); otherwise these count towards `Limit`. A short or empty batch does not mean "end of log": use `Continuation` / `HasMore`.
- Shared helpers: `AtomicFile` (FeatureLoom.Helpers) for every whole-file write or replacement, `FileRetry` for other operations on just-written files that a virus scanner may have open (Windows), `LogFileIO` for exact/partial stream reads and shared file reads, `LogReadFile` for thread-safe positioned reads (the only place with per-target read code), `LogSegmentFiles.FindIndexFile` for a segment's index file. Don't write these out again.

## Invariants
- **Single writer per log folder**, enforced by `writer.lock` (`FileShare.None`). Readers may run in other processes on the same machine.
- **Readers open every file with `FileShare.ReadWrite | FileShare.Delete`**; the writer opens active files with `FileShare.Read`. Any new reader-side open must use the shared mode, or it fails while the writer is active.
- **Write order is the crash-safety contract** (FileFormats.md §12): e.g. new segment `.log` → `.zmp` → `.idx`; handle table entry before the index record; removal/archiving `.idx` first. Readers list segments by `.idx`, so the index file makes a segment visible or invisible.
- **An index record must never reach the file before its segment data**: readers skip entries they can't read and continue behind them, so a following reader loses the entry for good. Flush the segment stream before anything that writes out the index buffer: explicit flush, full buffer (`FlushFullIndexBuffer`), seek, `Length` / `Position`, dispose. Pinned by `LogWriteOrderTests`.
- **Entry ids** `(segment sequence, index in .idx)` are stable: never renumber, never reuse sequences (also after retention removed segments).
- Closed segments have entries: `RolloverAsync` on an empty active segment is a no-op (readers accept a missing `types.map` only for a log without closed segments). The only exception, a schema change on open, creates `types.map` first.
- Platform independent: Core must run on every OS .NET supports. OS-specific native calls are allowed only behind a runtime OS check with a portable fallback (e.g. `DiskSpace`).
- Closed segments are immutable except delete flags/zeroing and whole-file replacement (compression) via temp file + atomic replace. Temp files end in `.tmp` (`LogCompressedSegment.TempExtension`) and are cleaned up on open.
- Compaction never changes positions or ids: deleted records are zeroed (secure-delete layout) while compressing, and the footer flag `Compacted` makes readers skip deleted records. Any reader path that decodes records must honor `SegmentHandle.DeletedRecordsZeroed` (secure delete or compacted).
- Single and batch deletes share `LogWriter.DeleteEntries` (one pass per segment). A secure delete removes `zeroing.jnl` only if it created it; older ids belong to a failed delete and wait for the replay on open.
- Recompaction (`RecompactThreshold`) zeroes records of entries deleted after compaction, driven by the hint journal `compaction.jnl` (guarded by `maintenanceLock`). Hint files must stay harmless when lost or damaged: verify each id against the index (deleted flag) and the footer (`Compacted`) before zeroing.
- A closed `.idx` may be compressed (header setting `CompressedRecords`, FileFormats.md §7.3; deletes set bitmap bits). Writer code reads/modifies closed indexes only via `LogIndexFile` (handles both layouts); reader code only via `SegmentHandle.ReadIndex` / `ReadCompressedRecordPair`. Never compute record counts from the file length of a closed index. Same-process readers retire handles whose index file length changed (`IsReplacedIndex`).
- A reader has one `LogIndexSchema` instance per distinct schema (`LogSchemaCache`, under `handleLock`), so data derived from a schema (filters, layouts, key mappings) can be cached by reference. New code that opens index headers in the reader must pass the cache.
- The header of an empty segment is not final: the first append rewrites its base time. A `SegmentHandle` opened on an empty segment stays empty (`openedEmpty`) and `AcquireHandle` replaces it once entries exist. Never cache header data of an empty segment elsewhere.
- The `.idx` makes a segment visible: publish it with a complete header (`AtomicFile`), after all other files of the segment.
- `AtomicFile.Write` creates a missing target. Where a target deleted meanwhile must not come back (rewriting a compressed segment or index), use `AtomicFile.ReplaceExisting`. Never call `File.Replace` directly: it fails while a virus scanner or indexer has one of the files open.
- With a full record header the `.idx` is derived data (FileFormats.md §12 "Index rebuild"): `LogIndexRebuilder` must produce exactly what the append path stores, so change both together when adding index content (field kinds, flags, clamping). Only the `Deleted` flag exists nowhere else. A rebuild replaces everything derived from the index (`.zmp`, `segments.sum` entry, `.key`, `keys.state`) before it publishes the new `.idx`.
- A power loss can leave zeros instead of lost data, also starting within a record: check the content of the last record, not only its position.
- The writer tracks `segmentEnd`, `indexEnd`, `zoneMapEnd`, `handleTableEnd` itself; querying `FileStream.Length`/`Position` flushes the write buffer and is avoided on the hot path.
- File formats follow FileFormats.md §1 (little-endian, magic, u16 version, CRC-32 for headers, CRC-32C for records/entries). Format changes bump the version and keep readers compatible with older versions; readers ignore invalid optional accelerator files (`.zmp`, `segments.sum`) instead of failing.
- Key state files (FileFormats.md §11) only hold hints: entry ids in `.key` / `keys.state` may point to deleted entries, so deletes never modify them and readers verify every candidate in the index (deleted flag, time) and fall back to scans. Never make query results depend on these files being present or current; the active segment's keys live in writer memory only (no append-path writes).
- Key drop and expiry are decided by the reader on the resolved latest entry (`KeyDropped` flag, `keys.state` max age); the files are only cleaned up by retention (`RetireKeyValues`, `PurgeKeyState`). Keep latest-value results independent of whether that cleanup ran for the live range.
- `keys.retired` holds copies of entries, possibly also of segments that still exist (failed or interrupted removal, segment moved back from the archive). Deletes must reach these copies (`MayHaveRetiredValues`), and retiring must not replace values of newer segments.

## Locks
- Lock order: `maintenanceLock` (FeatureLock) → `deleteLock` (FeatureLock) → `writeLock` (MicroLock). Never take them in another order.
- `writeLock` guards the append path; keep work under it minimal (no file copies, no compression). Long work on closed segments holds `maintenanceLock` only, so appends continue.
- `Dispose` takes all three locks and sets `disposed`; background work calls `ThrowIfDisposedDuringMaintenance()` after acquiring `maintenanceLock` (`OperationCanceledException`), API entry points call `CheckNotDisposed()` under `writeLock` (`ObjectDisposedException`).
- After changing the segment set, call `segmentListChanges.NotifyChanged()` (and `LogSegmentListChanges.Get(otherFolder)` for archives), so same-process readers refresh without polling.
- `SegmentEvents` are sent via `SendSegmentEvent` only outside all writer locks (handlers may call the writer); it swallows and logs handler exceptions. Check `HasSegmentEventSinks` before collecting extra data for an event.

## Rules
- Use `.ConfiguredAwait()`, FeatureLoom locks and helpers (see the general instructions); Core stays dependency-free.
- Multi-target: Core builds netstandard2.0/2.1, net8.0, net11.0. Overwriting `File.Move` and similar need `#if NET`. Zstd compression exists only on net11 (default there; GZip elsewhere).
- Automatic maintenance never throws: expected IO failures are logged (`OptLog`) and retried (`MaintenanceRetryWait`); explicit `RunMaintenanceAsync` throws them. `ObjectDisposedException` derives from `InvalidOperationException`; exclude it when filtering.
- Append-path allocations matter: check `LogWriterAppendBenchmark` / `LogWriterCpuBenchmark` for changes there (see the optimization instructions).
- Keep docs in sync: `FileFormats.md`, the user guide `README.md`, `LogWriter` class remarks, the sub-plan's step status and Findings, `log-storage.md` steps and Next.

## Testing
- Tests that need files derive from `LogStorageTestBase`: `directory` (log folder) and `root` (parent, for archives etc.) are unique per test and deleted afterwards. It also has `WaitUntil`, `ReadShared`, `IndexFile` / `SegmentFile` / `SegmentFilesOf` and `FileSequences`.
- Delete several entries with `TryDeleteManyAsync` in tests: each single delete in a closed segment opens and changes the index file (about 9 ms measured on Windows).
- Disable automatic maintenance (`Maintenance = { AutoRun = false }`) unless the test is about it; it defaults to on and races with assertions.
- `QueryStreamAsync` is unavailable on the netstandard2.0 build used by the net8.0/net48 test targets: guard such tests with `#if !CORE_NETSTANDARD2_0`.
- Changes that depend on the record layout: test both framings (theory parameter `framing` in the secure delete and index rebuild tests; `LogTextFramingTests` for the text layout, pinned by `Format_IsStable`).
- Simulate crashes by manipulating files between writer instances (delete/move an `.idx`, truncate a tail, append torn bytes), then reopen and assert recovery. `LogCrashRecoveryTests` fuzzes this against a model of the entries (seeded, reproducible); extend its operations and `Verify` when adding features. After changes to recovery, run it once with several hundred seeds (about 1 s per seed): rare states were only found that way.
- Crashes inside a maintenance pass: `LogCrashRecoveryTests.Maintenance.cs` captures the folder at the step boundaries (segment events, free disk space provider) and derives all states in between from the write order. A new or reordered file change in a pass must be added to `GetWriteOrder` there and to FileFormats.md §12; unknown changes fail the test. `LogCrashRecoveryTests.DeleteAndArchive.cs` does the same for deletes in closed segments and checks the archive.
- Free disk space: inject `LogRetentionPolicy.FreeDiskSpaceProvider` instead of depending on the real volume.
- Run: `cd FeatureLoom.Tests; dotnet test -f net11.0 --filter "FullyQualifiedName~LogStorage|FullyQualifiedName~MessageLog"`; before completion all TFMs (net11.0, net10.0, net9.0, net8.0, net48). `LogStorageMultiProcessTests.ReaderProcess_FollowsWriterProcess` isn't flaky: its rare failures on net48 were lost entries (index written before segment data, fixed). Investigate a failure instead of rerunning.

# Sub-plan: Refactoring (simplify and optimize)

Parent: [log-storage.md](../log-storage.md) (step 11)

Goal: less duplication and easier navigation, plus efficiency where the code shows a real cost. No behavior or file format changes, except where noted. Hot paths must not get slower.

Status: stage A done, stage B next. "Checked" = confirmed in the code; "reported" = found in the review, to be confirmed before starting.

## Stage A: done
1. ✅ **Shared schema instances in the reader**. The caches in `LogReader.KeyState.cs` `LatestRun` are keyed by schema *reference*, but every segment handle parsed its own instance, so they never hit across segments.
   - Done: `LogSchemaCache`, one per reader, shared by the segment handles and the summary cache. `LogReader.Scan` reuses the `SegmentFilter` while the schema stays the same, also for the summary check.
   - Measured (net11, new `LogReaderLatestBenchmark`, one key per segment): `GetLatestInfo` over 1,000 segments allocates 821 instead of 1,244 KB; `CountBatch` 760 B instead of 28.6 KB (without summaries) / 1.3 KB (with).
   - No speedup proven: differences between interleaved runs were within the noise. The expected quadratic lookup cost does not matter at up to 1,000 segments; the gain is allocations only.
2. ✅ **One helper for atomic file replacement**: `AtomicFile` in `FeatureLoom.Helpers` (byte array and stream callback variant, optional flush to disk), used for all whole-file writes of the log storage.
   - `CompressIndex` and `RewriteRecords` keep their own temp file handling (early returns, source closed before the replacement) and use `File.Replace` directly, so a target deleted meanwhile does not come back.
   - Fixed: `schema.def` and a new `types.map` were not flushed to disk, so a power loss could leave them damaged. `types.map` also counted as saved after a failed first write, so later entries could have used type ids missing in the file.
   - Stays separate: the `keys.retired` replacement that zeroes the old file first (secure delete).
3. ✅ **One set of small IO helpers**: `LogFileIO` (partial / exact stream reads, shared whole-file reads, byte comparison) and `LogSegmentFiles.FindIndexFile` replace the copies. The archive lookup in `Retention` stays, because it only asks whether any index file exists.
4. ✅ **Cleanups**: empty `LogStoragePlaceholders_new.cs` deleted, redundant nested block in `AppendLocked` removed.

Also fixed: `AutoRun_CompressesClosedSegmentsAfterRollover_NeverTheActiveOne` was flaky, because it did not wait until the original file was deleted.

## Stage B: structure
5. ⬜ **`SegmentHandle`** (checked): `TryOpen` and `TryRead` exist twice (`#if NET` / legacy) with the same validation, bounds and decode logic. Move `SegmentHandle` out of `LogReader.Handles.cs` (1,090 lines) into its own files and share everything except the positioned reads. The modern path keeps its lock-free reads and thread-local buffers.
6. ⬜ **Key state files**: split `LogKeyState.cs` (768 lines, over a dozen types) into key types, files and codec (checked). Share header / count / CRC handling of `.key`, `keys.state` and `keys.retired` (reported). Best done before the later key state stage.
7. ⬜ **Maintenance steps** (checked): `TryCompressClosedSegment` and `TryCompressClosedIndex` repeat lock, disposed / cancellation check and the automatic-vs-explicit error policy → one wrapper. Check whether retention and recompaction fit it too.
8. ⬜ **Test helpers** (checked): temp folder, `CreateRegistry`, `CreateWriter` are repeated in over 10 test classes, `Fill` in 5, `WaitUntil` in 4 → shared base class / helper. Tests keep their own schemas and options.

## Stage C: only if measured
9. ⬜ **Append path**: `LogIndexSchema.Fields` is an `IReadOnlyList` over an array, so each field access in `AppendLocked` and the framing is an interface call. Try an internal array access; keep it only if `LogWriterCpuBenchmark` shows a gain.
10. ⬜ **Test run time**: LogStorage tests on net11 take 88 s, of which `LogCrashRecoveryTests` 36 s (12 seeds, about 3 s each), `LogReaderTests` 24 s, `LogMaintenanceTests` 7 s. Tests run one after another because `xUnitBehaviour.cs` disables parallelization for the whole assembly (other tests may rely on it). Options: run the crash seeds in parallel inside one test, or fewer seeds by default.

## Deferred
- **Splitting the `LogWriter` state** into active-segment and maintenance classes: would clarify lock ownership, but touches every partial file and the crash-safety order. Reconsider after stage B.
- **`MultiLogReader` on netstandard2.0** loads all results before merging (reported): not a main target.

## Checked and rejected
- `HandleResolver` caching by filter index only: correct, the filter index determines the field name.
- Streaming the block tables and CRC lists of compressed files: a few bytes per block, so a few KB per file.
- Preparing the `Full` header once: already covered by `LogSourceEncodingCache` and the passed header size.
- Rejecting partial trailing index records in `CompressIndex`: readers ignore a torn record too, no entry is lost.
- Merging `ExtendForward` / `ExtendBackward`: the shared part is about 6 lines and the directions differ in bounds and gap checks.
- One directory listing per maintenance pass: passes are rare, and a listing kept across retention and compression could be outdated.
- Shorter data sets and delays in the monotonic, read-ahead and segment list tests: none is among the 20 slowest tests.

## Validation
- Per step: LogStorage tests on all target frameworks; at the end of a stage the full net11 suite.
- Steps 1, 5 and 9: benchmark before and after; revert if slower.
- The crash tests must pass unchanged for steps 2, 6 and 7.

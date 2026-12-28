# Sub-plan: Refactoring (simplify and optimize)

Parent: [log-storage.md](../log-storage.md) (step 11)

Goal: less duplication and easier navigation, plus efficiency where the code shows a real cost. No behavior or file format changes, except where noted. Hot paths must not get slower.

Status: done (stages A to C). "Checked" = confirmed in the code; "reported" = found in the review, to be confirmed before starting.

## Stage A: done
1. ✅ **Shared schema instances in the reader**. The caches in `LogReader.KeyState.cs` `LatestRun` are keyed by schema *reference*, but every segment handle parsed its own instance, so they never hit across segments.
   - Done: `LogSchemaCache`, one per reader, shared by the segment handles and the summary cache. `LogReader.Scan` reuses the `SegmentFilter` while the schema stays the same, also for the summary check.
   - Measured (net11, new `LogReaderLatestBenchmark`, one key per segment): `GetLatestInfo` over 1,000 segments allocates 821 instead of 1,244 KB; `CountBatch` 760 B instead of 28.6 KB (without summaries) / 1.3 KB (with).
   - No speedup proven: differences between interleaved runs were within the noise. The expected quadratic lookup cost does not matter at up to 1,000 segments; the gain is allocations only.
2. ✅ **One helper for atomic file replacement**: `AtomicFile` in `FeatureLoom.Helpers` (byte array and stream callback variant, optional flush to disk), used for the whole-file writes of the log storage except those below and the hint journal `compaction.jnl`, which may be torn.
   - `CompressIndex` and `RewriteRecords` keep their own temp file handling (early returns, source closed before the replacement) and use `AtomicFile.ReplaceExisting`, so a target deleted meanwhile does not come back.
   - Fixed: `schema.def` and a new `types.map` were not flushed to disk, so a power loss could leave them damaged. `types.map` also counted as saved after a failed first write, so later entries could have used type ids missing in the file.
   - Stays separate: the `keys.retired` replacement that zeroes the old file first (secure delete).
3. ✅ **One set of small IO helpers**: `LogFileIO` (partial / exact stream reads, shared whole-file reads, byte comparison) and `LogSegmentFiles.FindIndexFile` replace the copies. The archive lookup in `Retention` stays, because it only asks whether any index file exists.
4. ✅ **Cleanups**: empty `LogStoragePlaceholders_new.cs` deleted, redundant nested block in `AppendLocked` removed.

Also fixed: `AutoRun_CompressesClosedSegmentsAfterRollover_NeverTheActiveOne` was flaky, because it did not wait until the original file was deleted.

## Stage B: done
5. ✅ **`SegmentHandle`**: `TryOpen` and `TryRead` existed twice (`#if NET` / legacy). Now one implementation in `LogReader.SegmentHandle.cs` (open, reads), `.Search.cs` (binary searches) and `.ZoneMap.cs`; `LogReader.Handles.cs` keeps the handle cache only (1,070 → 303 lines). The only per-target code is `LogReadFile` (positioned reads: lock-free `RandomAccess` on .NET, locked `FileStream` elsewhere).
   - Measured (net11, `LogReaderQueryBenchmark` `TryRead` / `Latest1` / `Latest100`, one run each): same times within the noise (about 6.0 / 10.1 / 39 µs) and identical allocations.
   - Changed on netstandard only: `TryRead` locks per file read instead of during the whole read and decode, so codecs may be called concurrently there too, as on .NET.
6. ✅ **Key state files**: `LogKeyState.cs` split into key types (`LogKeyState.cs`), files (`LogKeyStateFiles.cs`) and encoding (`LogKeyCodec.cs`). The common start, key count and handling of invalid data of the three files exist once (`LogKeyCodec.BeginFile` / `TryParseFile`); the formats are unchanged.
7. ✅ **Maintenance steps**: `TryCompressFile` holds lock, disposed / cancellation check and the automatic-vs-explicit error policy for segment and index compression. `CompressDueSegments` has one index compression block instead of two.
   - Retention, recompaction and the key state merge don't fit the wrapper: their failure policies differ (retry later, stop at the first failure, pending outcomes). They only share `ThrowIfDisposedDuringMaintenance` and `SetIfEarlier`.
8. ✅ **Test helpers**: `LogStorageTestBase` (temp folder, segment file lookup, shared reads, `WaitUntil`) replaces the copies in 15 test classes.
   - `CreateRegistry`, `CreateWriter` and `Fill` stay in the classes: they differ in schema, payload and options, so a shared version would need more parameters than it saves lines.

## Stage C: done
9. ❌ **Append path**: tried and reverted, no gain. `LogIndexSchema.Fields` is an `IReadOnlyList` over an array; an internal array access was used in `AppendLocked`, the framing and `LogIndexRecordCodec`.
   - Measured (net11, `LogWriterCpuBenchmark`, two interleaved runs each, unchanged / array): `CpuFraming` `Full` 66.7, 68.4 / 67.2, 68.0 ns, `FullReadable` 66.0, 65.8 / 64.1, 64.2 ns, `Minimal` 28.5, 26.9 / 26.6, 27.0 ns. `PartRecordFraming` alone got 6 ns faster with `Full` and about 1.5 ns slower with `FullReadable`. An append takes 300 to 430 ns in batches.
10. ✅ **Test run time**: LogStorage and MessageLog tests on net11 take 55 instead of 89 s.
   - The crash seeds run in parallel inside one test (10 instead of 32 s); a failure reports its seed.
   - Zone map and compaction tests delete their entries with one `TryDeleteManyAsync` call (added afterwards; first solved by deleting while the segment was active). A delete in a closed segment took about 9 ms on the test machine, as long as a plain open, one-byte change and close of an existing file (raw `FileStream`; opening for reading only takes 0.2 ms).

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

# Sub-plan: Index rebuild from the segment file

Parent: [log-storage.md](../log-storage.md) (step 6)

Goal: a lost or damaged `.idx` must not make entries unreachable, because with a full record header the segment file holds the same information.

Status: done. Byte-level behavior and write order: FileFormats.md §12.

## Decisions
- **Automatic on open, cheap checks only**: missing `.idx`, header of the last index, tail of the active index, and closed segments from the newest one down to the first intact one (a power loss damages the newest data). A complete comparison reads the whole log and is opt-in: `LogStorageOptions.VerifyIndexes`.
- **Existing index records are merged, not discarded**: they are the only source of the `Deleted` flag and of entries whose segment record is unreadable.
- **Entry ids stay stable**: a damaged record between readable ones becomes a deleted entry instead of being skipped.
- **Never make it worse**: the old file is kept as `.idx.damaged`; an index is not replaced if the rebuild is incomplete, nothing is readable, or the version isn't supported.
- **Derived files** (`.zmp`, `segments.sum` entry, `.key`, `keys.state`) are replaced or deleted before the new index is published.
- Results are only logged as warnings, there is no event or API.

## Limits
- Header modes `Minimal` and `None` can't be rebuilt.
- Without their index records, normally deleted entries reappear; secure-deleted and compacted ones stay deleted.
- With retention limits or an archive folder, a segment below the oldest `.idx` counts as a leftover of an interrupted removal, so its index isn't rebuilt.
- Damage in the middle of an index, or in segments older than the first intact one, is only found with `VerifyIndexes`.
- `Hash` fields: the record header doesn't distinguish null from an empty value, so an empty value becomes null if the old index record is lost.
- A damaged header of the active index still fails the open if no segment record is readable.
- Readers in other processes may keep using a damaged index of the same length until they reopen the segment.

## Tests
- `LogIndexRebuildTests`: every damage type × `Full` / `FullReadable` × closed / active segment, rebuilt index byte-identical; deletes, secure delete, compression, schema changes, retention.
- `LogCrashRecoveryTests` loses or damages index files, too. Besides the 12 regular seeds it was run once with seeds 0 to 699 (net11), which found, now fixed:
  - the lost index record of a secure-deleted first entry limited later `Descending` values to 0 and lost its deleted flag
  - segments with only zeroed records weren't rebuilt
  - a last index record of a closed segment that was only partially zeroed counted as intact (time and position were correct, but handle and value were 0)
- The byte-wise test of that last case found that a `Descending` value that lost only its upper bytes was kept.

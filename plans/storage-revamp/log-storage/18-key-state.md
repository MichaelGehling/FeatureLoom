# Sub-plan: Key state (latest value per key, time series)

Parent: [log-storage.md](../log-storage.md) (step 7) · Replaces: carry-forward entries in [06-features.md](06-features.md) (copies per segment)

Goal: "latest value per key at time T" (and the combined "initial states + changes in a period") without copying values into every segment.
Static keys (set once, never changed) cost nothing per segment; each value is stored once in its original segment, and once more in the
retired table after retention removed its segment.

## Decisions
- **No copies per segment** (carry-forward with copies dropped: repeated copies of static keys would multiply the storage).
- **Key** = payload type id (`IncludeTypeInKey`, default true) + 1..4 `Handle` fields, by name (`LogStorageOptions.KeyState`, `LogKeyStatePolicy`;
  null keeps the key state of an existing log, `Enabled = false` removes it). Handles are small, fixed-size and stable across segments and schema changes (per-log lookup table).
  - Key fields must not overflow: an append whose key field gets the overflow handle (field full) is rejected (`InvalidOperationException`,
	nothing written; a full field doesn't add new sources to the table, so overflowed values have no unique handle). Use 4-byte fields for keys.
  - An entry has a key only if all key fields are set (handle ≠ 0); entries without key don't affect the key state.
  - Older segments: key fields mapped by name; a segment without them (or with another kind) has no keyed entries.
- **Per-segment key file** `segment.<seq>.<time>.key`, written by the writer at rollover for the closed segment: per key that occurs in the
  segment its first and last entry index and index timestamp, and a **back-link** to the previous segment where the key occurs (0 = none).
  References only, no payloads; only keys that changed in the segment. Belongs to the segment (retention, archive, snapshot move/copy it).
  - The writer writes it **unlinked** and not flushed to disk (no maintenance-lock work at rollover); the maintenance merge sets the
    back-links from the state, rewrites it durably (linked flag) and then merges it. Readers ignore links of segments above covered.
- **State file** `keys.state` (log folder): key config + per key oldest / newest entry id and index timestamp, merged up to a covered segment
  sequence. Written by maintenance (temp file + replace) from the previous state and the newer key files, never on the append path.
  The writer creates it (empty, covered 0) on open, so readers know the key config. A changed key config rebuilds the state; disabling
  the feature deletes `keys.state` and `keys.retired`. Both require `LogStorageOptions.UpdateExistingLog`.
- **Active segment in memory only**: the writer updates its per-key map on append (one dictionary update per keyed append) and writes
  only at rollover; on open it rebuilds the map by scanning the active index (key fields are index fields, no payload reads).
- **Hints, not truth**: entry indexes in key and state files are hints. Readers check the index record (deleted flag, time); if the hint
  is deleted or newer than T, they scan the segment (up to T) for the latest undeleted entry of the key, then follow the back-link.
  Deletes therefore never modify key or state files, and deleting the latest value makes the previous one current again.
- **Missing files are never wrong**: segments above the covered sequence (incl. the active one) are read from their key file or, if
  missing, by scanning their index. A crash between rollover and state merge only costs speed.
- **Retired table** `keys.retired` (log folder): before retention removes a segment, the latest undeleted value of each of its keys is
  copied there (index record, segment schema, framed record), replacing the key's older retired value; written (temp + replace) before
  the segment is removed (a crash only leaves a duplicate). Ids in removed segments resolve to the retired value.
  - Queries before the retention boundary: if the retired value is newer than T, the value at T is unknown and the key is omitted.
  - Deleting a retired value (by its original id) marks it deleted in the table (secure delete: payload zeroed).
- **Filter semantics: state-then-filter.** Key field / type filters select keys; all other filters (flags, other fields) apply to each key's
  latest entry (not "latest matching entry"). Deleted entries never form the state.
- **API** (`LogReader`):
  - Time series of all changes: existing `QueryAsync` / `QueryStreamAsync` with `From` / `To`.
  - `QueryLatestAsync<T>(query, at)` / `QueryLatestInfoAsync(query, at)`: latest entry per key with index timestamp ≤ `at` (null = now).
	`query.From` / `To` / `FromId` / `ToId` must be null; `Reverse` / `Limit` apply to the result ordered by id.
  - `QuerySeriesAsync<T>(query)`: latest per key before `From` (initial states) followed by all changes in [`From`, `To`).
  - Results are the original entries (original id and timestamp).
- **Lookup at T** (batch for all keys): segments above the covered sequence from newest to oldest (key file or scan up to T), then per remaining
  key the state's newest entry if ≤ T, else back-link walk (hops only over segments where the key changed); the one segment containing T is
  scanned once per query. Keys with oldest timestamp > T didn't exist at T.

## Open points / later stage
- Key expiry by count is done as a limit of the retired values (stage 3), like `MaxAge` and manual key dropping (stage 2).
- Initial (first) value and aggregations in the retired table (aggregates can't undo deletes).
- State file rewrite cost for very many keys: measured, append-only updates not needed (stage 3).
- Writer memory: ~70 B per key of the active segment (dictionary of 4-handle keys); packing keys could halve it.
- `MultiLogReader` support; key state of archives (no state file).

## File formats (little-endian; details in FileFormats.md)
- Key layout (in all three files): u8 flags (bit 0 type id in key) | u8 key field count | per field: u8 stored width (1..8) + u16 len + UTF-8 name.
- `.key`: magic `FLKF` | u8 version | u8 flags (bit 0 linked) | Guid log id | u32 segment sequence | key layout | u32 key count | entries (key:
  [u16 type] + fields at their width, u32 first index, i64 first ticks, u32 last index, i64 last ticks, u32 previous segment) sorted by key
  | u32 CRC-32C of everything before.
- `keys.state`: magic `FLKS` | u8 version | u8 flags | Guid log id | u32 covered sequence | i64 max age ticks | key layout | u32 key count | entries (key, u64 oldest id,
  i64 oldest ticks, u64 newest id, i64 newest ticks) sorted by key | CRC-32C.
- `keys.retired`: magic `FLKR` | u8 version | u8 flags | Guid log id | u16 schema count + schemas (`LogIndexSchemaCodec`) | key layout | u32 count |
  entries (key, u64 original id, i64 index ticks, u16 schema index, u8 deleted, index record, u32 record length + framed record) | CRC-32C.

## Steps
1. ✅ Options + validation (`LogKeyStatePolicy`), `LogKey`, key layout codec, `.key` / `keys.state` / `keys.retired` formats.
2. ✅ Writer: per-append tracking, overflow rejection, key file at rollover (temp + rename), open: state/config check, map rebuild,
   missing key files of closed segments above covered, leftover `.key.tmp` cleanup.
3. ✅ Maintenance: state merge step (maintenance loop also runs for key state), `LogMaintenanceResult` unchanged.
4. ✅ Reader: `QueryLatestAsync<T>`, `QueryLatestInfoAsync`, `QuerySeriesAsync<T>`, lookup with hints/scans/back-links, retired values.
5. ✅ Retention: retire values before removal; deletes of retired values; snapshot copies `keys.state` / `keys.retired`.
6. ✅ Tests (`LogKeyStateTests`, all TFMs), docs (`FileFormats.md` §11, XML docs, skill file, plans).

## Findings
- Retention of a segment not yet merged into `keys.state` throws and is retried (the state must cover a segment before it disappears);
  automatic merge failures are logged and retried after `MaintenanceRetryWait`.
- Reader caches `keys.state` / `keys.retired` by length + last write time and scans the active segment incrementally.
- `QuerySeriesAsync`: initial states = latest at `From` − 1 tick, then `QueryAsync` for [`From`, `To`); with `Reverse` the changes come
  first, then the initial states. `Limit` applies to the whole result.
- Archives: key files are archived with their segments, but there is no state; latest queries on archives are not supported (open point).

## Stage 2: key drop, expiry, cleanup
Decisions:
- **Manual drop**: `LogWriter.DropKey<T>(payload)` / `DropKeyAsync<T>`: appends the payload (it defines the key) as a normal entry with the
  reserved flag `KeyDropped` (bit 1; was the never used `Carried`, so no index format change). Rejected if the payload has no key.
  - Latest queries omit a key whose latest entry is a drop entry; normal and series queries return drop entries as changes
	(`LogEntryInfo.IsKeyDropped`). Deleting the drop entry makes the previous value current again. A later entry revives the key.
- **Expiry**: `LogKeyStatePolicy.MaxAge`: latest queries omit keys whose latest entry at T is older than T − MaxAge (T = now if null).
  Stored in `keys.state` (i64 ticks, 0 = none), so readers in other processes apply the same expiry; a changed value only rewrites the state.
- **Cleanup at retention** (keeps `keys.state` / `keys.retired` bounded by live keys):
  - A key whose latest entry in the removed segment is a drop entry loses its retired value instead of getting a new one.
  - Retired values expired for every time of the remaining log (ticks + MaxAge < newest entry of the removed segment, and < now) are removed.
  - State entries whose newest entry is in a removed segment are purged after the removal (readers answer them from the retired values;
	a crash before the purge leaves entries that resolve to the retired values anyway).
- Queries before the retention boundary stay best effort (as before): purged retired values make keys unknown there.

Steps:
1. ✅ Flag, `DropKey` / `DropKeyAsync`, `IsKeyDropped`.
2. ✅ `MaxAge` option + `keys.state` field, reader omission (drop / expiry) for segment and retired candidates.
3. ✅ Retention cleanup (retired drop / expiry, state purge).
4. ✅ Tests (7 new in `LogKeyStateTests`), docs (`FileFormats.md` §3 flag bits, §11.3, §11.4, §12; XML docs; skill file).

Stage 2 findings:
- The max age field was added to `keys.state` v1 in place (format not released yet).
- `PurgeKeyState` runs after the retention loop under the maintenance lock only; IO failures are logged and leave stale entries.
- A purged key that gets new entries is merged with link 0, so older reference times resolve to its retired value (tested).

## Stage 3: limit of retired values
Decisions:
- `LogKeyStatePolicy.MaxRetiredValues` (null = no limit, 0 = none) instead of the planned `MaxKeys`: only `keys.retired` can grow without bound,
  since the state only holds keys of the remaining segments. A limit on query results would need a rank over all keys for every filtered query.
- Applied when retention removes a segment with keys, after drop and expiry: deleted values go first, then the lowest entry ids. Keys with newer
  entries in the remaining log only lose the value before those; static keys go first, so the limit must be above the number of keys in use.
- Not stored in a file: readers just don't find the value. A changed limit applies with the next removed segment.
- **No append-only state updates**: the cost doesn't justify another file format with its crash states. Measured (net11, one run, 3 merges each;
  whole maintenance pass after a segment with 100 changed keys, in the background once per rollover):

| Keys | `keys.state` | Pass with merge | Allocated | `keys.retired` | Retention per segment with 100 keys |
|---|---|---|---|---|---|
| 1,000 | 0.03 MB | 41 to 56 ms | 0.5 MB | 0.09 MB | 28 to 46 ms |
| 10,000 | 0.34 MB | 41 to 46 ms | 4.4 MB | 0.88 MB | 51 to 62 ms |
| 100,000 | 3.5 MB | 55 to 59 ms | 41 MB | 9.1 MB | 131 to 164 ms |
| 1,000,000 | 35 MB | 420 to 435 ms | 386 MB | 93 MB | 1.2 s |

- Retiring a segment that holds the latest value of every key took 0.7 s with 100,000 and 7 s with 1,000,000 keys (one read per value).

Steps:
1. ✅ Option, validation, limit in `RetireKeyValues`.
2. ✅ Tests in `LogKeyStateTests`, docs (`FileFormats.md` §11.4, XML docs).

## Retired values of existing segments (fixes)
`keys.retired` can hold values of a segment that still exists: its removal failed or was interrupted after its values were retired, or it was archived and
moved back. Two bugs:
- Deleting such an entry only marked it in its segment. The copy stayed, so latest queries returned the deleted value again, and secure delete left its data
  in `keys.retired`. Now the copy is deleted first (`MayHaveRetiredValues`; the file is only read if the segment can have copies).
- Retiring a segment that was moved back overwrote newer retired values with its older ones. Now newer values are kept.

**Not done: one rewrite of `keys.retired` per retention pass** instead of one per segment. It only helps if a pass removes several segments (28 to 46 ms each with
1,000 keys, in the background). In return, every interrupted pass would leave retired copies of all remaining segments, and older retired values that queries for
earlier times still need would be replaced long before their segments are gone.

Still open (no concrete need yet): initial (first) values / aggregates in the retired table; `MultiLogReader` support and key state of archives; the handle table never shrinks.

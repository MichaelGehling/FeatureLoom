# Log Storage – Handle fields and lookup tables (sub-plan)

Parent: [log-storage.md](../log-storage.md)

## Goal
`Handle` fields store a small, exact number per distinct source value (e.g. path, user, host) instead of a hash. The value ↔ handle mapping lives in a per-log lookup table. Queries resolve source values to handles once per query and then compare integers; predicate filters (prefix, pattern, any `Func<string, bool>`) evaluate the table once and scan the index with set membership.

## Decisions
- **One file per log**: `handles.tbl` (all Handle fields, append-only). Mandatory data, but rebuildable: a torn tail is truncated by the writer (readers stop at the first invalid entry); a missing, short, corrupt or foreign table is recreated and rebuilt from the record headers of all segments.
- **Header** (little-endian): magic `"FLHT"` u32 | u16 version | u16 reserved | 16 B log id | 16 B file id | u32 CRC-32 = 44 bytes. The file id lets readers detect a recreated table (reload from scratch).
- **Entries**: u32 entry length | u8 kind | u16 slot | kind-specific | u32 CRC-32C over the preceding bytes.
  - kind 1 (field): UTF-8 field name. Slots are assigned in order of first use; the table is keyed by field name, so it survives schema changes (field size growth or shrink, other fields added or removed).
  - kind 2 (value): u64 handle | UTF-8 source value.
  - Max entry size 64 MB. An entry is invalid (load stops there) if its slot is unknown (field slots must be sequential), the handle is 0 or not greater than the field's previous handle, or the value already exists for the field.
- **Handle numbers**: 0 = null / empty source (never stored in the table, consistent with Hash fields where null equals ""). Handles are assigned sequentially from 1 and never reused (gaps are possible after repair). In a segment whose field has `Size` bytes, the all-ones value (`MaxValue`) is the **overflow handle**; any handle `>= MaxValue` is stored as overflow there, so all-ones numbers need no special treatment. Capacity per field size: 254 (1 B), 65,534 (2 B), ...
- **Overflow**: if the next handle does not fit (`>= MaxValue` of the writer's field), the value gets no table entry and the record stores the overflow handle; the full header keeps the source. Readers verify overflow records against the source in the record header (Handle fields already require `Full` / `FullReadable`). After a schema change that grows the field, overflowed values get regular handles; a handle that does not fit a smaller field is stored as overflow. Correctness: a value with handle `h < MaxValue` of a segment is never stored as overflow in that segment (overflow happens only while `next >= MaxValue`, and `h >= next`).
- **Writer**:
  - Loads the table on open (only if the schema has Handle fields): value → handle dictionaries per field, next handle per field. Torn or invalid tail is truncated and repaired from the active segment; a missing, short, corrupt or foreign table is recreated and rebuilt by scanning all index files.
  - Per append: last-source cache per field (same string instance → same handle), else dictionary lookup; new values append a table entry (field entry first if needed).
  - Crash consistency: before the index record is written, a new table entry is flushed to the OS (on a failed write the table is truncated back), so after a process crash the table always covers the index. `FlushStreams` with `FlushToDisk` and rollover fsync the table first.
  - Repair on open (power loss can persist index pages before table pages): the active segment's index is scanned for handles above the table's max; their sources are restored from the record headers and appended in ascending order. Handles that can't be restored are still reserved (never reassigned), so they can't cause false matches. Scans use separate read streams.
- **Reader**:
  - `LogHandleTableCache`, created on the first query with a Handle source filter; keeps the file open (`FileShare.ReadWrite | Delete`) and loads new entries incrementally. Thread-safe (lock + append-only arrays snapshotted by count).
  - Resolution once per query and filter (lazily, when the first segment with a Handle field is reached): `SourceEquals` → handle (refresh and retry if unknown); `SourceMatches(predicate)` → refresh, evaluate the predicate over all values of the field → sorted handle set (+ handle 0 if `predicate("")`).
  - Per segment: handles `>= MaxValue` of the segment field are removed from the set (stored as overflow there); records with the overflow handle are verified against the header source (equality or predicate); other records need no verification.
  - Zone maps and segment summaries: a block may match if a set element lies within the block's [min, max] (binary search) or the block max is the overflow handle.
- **API**: `LogFieldFilter.SourceEquals` now works on Handle fields; new `LogFieldFilter.SourceMatches(fieldIndex, Func<string, bool>)`. On Hash fields `SourceMatches` is allowed but slow (no pre-filtering: every record header is read and verified); on Raw fields source filters throw `ArgumentException`.

## Steps
1. ✅ Sub-plan.
2. ✅ Format + model: `LogHandleTableFile` (header, entries, validation), shared in-memory `LogHandleTable`.
3. ✅ Writer: load / create / truncate / rebuild, interning with overflow, flush ordering, repair on open.
4. ✅ Reader: table cache, `SourceMatches`, per-query resolution, handle sets in `SegmentFilter` (matching, zone maps, summaries, overflow verification).
5. ✅ Tests: round trip and queries vs. reference (equality, predicate, null / empty); overflow with a 1-byte field; schema change growing the field; table torn tail / corrupt header / foreign log; repair after a lost table tail; concurrent writer (new values visible to an open reader); zone map and summary skipping with handles.
6. ✅ Benchmark: `LogHandleFieldBenchmark` (append with known values, equality and prefix queries, Handle vs. Hash).

## Results
- Code: `LogHandleTable.cs` (format, model, reader cache), `LogWriter.HandleFields.cs`, `LogReader.HandleFields.cs`, `SegmentFilter` in `LogReader.cs`.
- Tests: `LogHandleFieldTests` (15 tests: round trip, equality / predicate / null queries, overflow with a 1-byte field, schema growth, torn tail, corrupt and foreign table rebuild, repair after a lost tail, unrestorable handles never reassigned, live reader, zone map skipping).
- Mutation check: 7 of 8 mutations caught; the survivor (`<=` → `<` for skipping existing values during repair) is equivalent.
- Benchmark (short job, indicative; 100k entries, 1000 random values, zone maps 64): equality count 1.39 ms (Hash 2.16 ms), prefix count (10% of values) 4.4 ms / 4 KB (Hash 9.8 ms / 7 MB), append ~515 vs. ~485 ns per entry (within noise). Random values defeat zone maps; clustered values would skip blocks.

## Open
- Distinct-value API (list known sources of a field, e.g. for UI filters): done as `LogReader.CountByFieldAsync` ([23-batch-and-statistics.md](23-batch-and-statistics.md)).
- Repair scan on open reads the whole active index file; could use the zone map maxima to skip blocks on large segments.
- Table compaction is not planned (handles are never reused).

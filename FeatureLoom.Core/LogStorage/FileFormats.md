# LogStorage – File Formats

Reference for all files of a log folder written by `LogWriter` and read by `LogReader`. Describes the formats as implemented
(index file and type map format version 2, all other files version 1). Code references are in `FeatureLoom.Core/LogStorage`.

## 1. Conventions

- **Byte order**: little-endian for all integers.
- **Variable-width integers**: a field of `n` bytes (1–8) stores the lowest `n` bytes of the value, little-endian. Unsigned.
- **varint**: unsigned LEB128 (`VarUInt`): 7 bits per byte, least significant group first, high bit set on all but the last byte. A u32 takes at most 5 bytes.
- **Strings**: UTF-8 without BOM, prefixed by their byte length (u16 or varint, see each format). Lone surrogates are encoded as U+FFFD.
- **Timestamps**: i64 .NET ticks (100 ns units since 0001-01-01), always UTC.
- **GUIDs** (log id, file id): 16 bytes in .NET `Guid.ToByteArray()` order (first three groups little-endian, last 8 bytes as written).
- **Checksums**:
  - **CRC-32** (IEEE 802.3, reflected polynomial `0xEDB88320`, as zip/gzip/PNG): file headers and small whole-file formats.
  - **CRC-32C** (Castagnoli, reflected polynomial `0x82F63B78`): records and entries (segment records, zone map entries, summary entries, lookup table entries, type map entries).
  - Both use the standard init `0xFFFFFFFF` and final XOR `0xFFFFFFFF`. A checksum always covers all preceding bytes of its header/entry unless stated otherwise.
- **Magic numbers** are 4 ASCII characters stored in file order (as u32 little-endian, e.g. `"FLIX"` = `0x58494C46`).
- **Versions**: every file carries a u16 version. Readers reject unknown versions: for mandatory files with an error, for optional accelerator files by ignoring the file.

## 2. Folder layout

One folder per log; a log is fully self-contained in its folder.

| File | Required | Content |
|---|---|---|
| `schema.def` | yes | Current schema and log id ([§4](#4-schemadef--schema-file)) |
| `types.map` | yes (created before the first entry; append-only) | Payload type name ↔ id ([§5](#5-typesmap--payload-type-map)) |
| `segment.<seq>.<start>.log` | yes | Segment file: framed payload records ([§6](#6-log--segment-file)) |
| `segment.<seq>.<start>.idx` | yes | Index file of the segment: header + fixed-size records ([§7](#7-idx--index-file)) |
| `segment.<seq>.<start>.zmp` | no (accelerator) | Zone map: block summaries of the index ([§8](#8-zmp--zone-map-file)) |
| `segments.sum` | no (accelerator) | One summary per closed segment ([§9](#9-segmentssum--segment-summary-file)) |
| `handles.tbl` | yes, if the schema has `Handle` fields | Lookup table: source value ↔ handle ([§10](#10-handlestbl--lookup-table-file)) |
| `zeroing.jnl` | transient | Pending-zeroing journal of a secure delete in progress ([§6.6](#66-zeroed-records-secure-delete)); replayed and deleted on open |
| `writer.lock` | – | Held open exclusively by the active writer ([§11](#11-write-order-and-recovery)); content unused, may be left behind |
| `schema.def.tmp`, `types.map.tmp` | – | Transient files of an atomic replace (schema) or creation (type map); can be deleted |

**Segment file names**: `segment.<seq>.<start>.<ext>`
- `<seq>`: segment sequence, u32, 10 decimal digits with leading zeros (`D10`). Starts at 1, increases by 1 per segment.
- `<start>`: wall-clock creation time of the segment, UTC, `yyyyMMddHHmmss`.
- `.log`, `.idx` and `.zmp` of one segment share the base name. The sequence and start time make names unique when archives of different times are combined.

**Entry ids** (`LogEntryId`, not stored in files): u64 = `(segment sequence << 32) | index of the record in the index file`. Stable: records are never removed from an index.

## 3. Schema encoding

Shared by `schema.def`, the index file header and segment summary entries (`LogIndexSchemaCodec`). Fixed part: 15 bytes.

| Offset | Size | Content |
|---|---|---|
| 0 | 8 | i64 time resolution in ticks (> 0, ≤ 1 minute; default 1000 = 100 µs) |
| 8 | 1 | Position size: 4 or 8 |
| 9 | 1 | Header mode: 0 = `Full`, 1 = `Minimal`, 2 = `None`, 3 = `FullReadable` |
| 10 | 1 | Framing: 0 = `Binary` (1 = `Text` is reserved, not implemented) |
| 11 | 1 | Number of user flags (0–62) |
| 12 | 1 | Type id size: 0, 1 or 2 |
| 13 | 2 | u16 number of custom fields |
| 15 | var | Flag names: per flag u16 length + UTF-8 name |
| … | var | Fields: per field u8 kind, u8 size (1–8), u16 length + UTF-8 name |

**Field kinds**: 0 = `Raw`, 1 = `Hash`, 2 = `Handle`, 3 = `Ascending`, 4 = `Descending`.

Validation rules: flag and field names are non-empty and unique; `Hash` and `Handle` fields require header mode `Full` or `FullReadable`.

**Derived values**:
- **Flag size**: total flags = 2 reserved + user flags → 1 byte (≤ 8), 2 (≤ 16), 4 (≤ 32) or 8 bytes.
- **Flag bits**: bit 0 = `Deleted`, bit 1 = `Carried` (reserved, not used yet), user flag `i` = bit `2 + i`.
- **Record size**: 4 + position size + flag size + type id size + sum of field sizes.
- **Field max value** (`MaxValue`): `2^(8 × size) − 1`.

Two schemas are equal if their encoded bytes are equal.

## 4. `schema.def` – schema file

Current schema of the log. Written at creation and whenever the writer opens with a different schema, via `schema.def.tmp` + atomic replace. Every index file additionally carries the schema its segment was written with.

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLSC"` |
| 4 | 2 | u16 version = 1 |
| 6 | 16 | Log id (random GUID created with the log) |
| 22 | var | Schema ([§3](#3-schema-encoding)) |
| end − 4 | 4 | CRC-32 over all preceding bytes |

The schema must fill exactly the space up to the CRC. The log id ties all other files to the log: index files, zone maps, segment summaries and the lookup table carry it.

## 5. `types.map` – payload type map

Persisted name ↔ id map of payload types. Ids are assigned once (from 0, in order of first use) and never reused. With type id size 0 all records have type id 0.

The file is append-only, so readers (also of other processes) can load it at any time: created via `types.map.tmp` + rename before the first record, it is never replaced or removed afterwards. Entries with new ids are appended (and fsynced) before the first record with such an id is written.

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLTM"` |
| 4 | 2 | u16 version = 2 |
| 6 | 2 | Reserved (0) |
| 8 | var | Entries |

Entry:

| Offset | Size | Content |
|---|---|---|
| 0 | 2 | u16 type id |
| 2 | 2 | u16 name length `n` |
| 4 | n | UTF-8 name |
| 4 + n | 4 | CRC-32C over the preceding bytes of the entry |

- Names and ids must be unique; duplicates make the file invalid.
- Loading stops at the first incomplete entry or entry with a checksum mismatch (an append in progress, or torn by a crash). The writer truncates such a tail before appending.
- Readers detect changes by the file length, since the file only grows.

## 6. `.log` – segment file

No file header: the first record starts at offset 0 and records follow each other without padding. The index stores the start position of every record. The record layout depends on the header mode of the segment's schema (`LogBinaryRecordFraming`). The payload is the output of the payload type's codec (default `JsonLogEntryCodec`: compact UTF-8 JSON).

### 6.1 `None`

```
payload
```

The record ends at the start position of the next index record, or at the end of the segment file for the last record. No corruption detection and no recovery of the segment from its own content.

### 6.2 `Minimal`

```
u32 payload length | u32 CRC-32C(payload) | payload
```

### 6.3 `Full` (compact)

```
u32 payload length | u32 CRC-32C(meta + payload) | varint meta length | meta | payload
```

Meta:

| Size | Content |
|---|---|
| 8 | i64 timestamp ticks (UTC) |
| flag size | Flags |
| type id size | Type id (omitted if the size is 0) |
| per field | `Hash` / `Handle`: varint byte length + UTF-8 source value (null is written as empty).<br>Other kinds: value with the field's size. |

### 6.4 `FullReadable` (fixed width, for hex viewers and simple external parsers)

```
u32 payload length | u32 CRC-32C(meta + payload) | u16 meta length | meta | payload
```

Meta:

| Size | Content |
|---|---|
| 8 | i64 timestamp ticks (UTC) |
| 8 | u64 flags |
| 2 | u16 type id (also present if the schema's type id size is 0) |
| per field | `Hash` / `Handle`: u16 byte length + UTF-8 source value.<br>Other kinds: u64 value. |

Meta is limited to 65,535 bytes.

### 6.5 Notes

- In all header modes with a checksum, the payload length and meta length fields are not covered by the CRC; the decoder validates them structurally: the meta must be consumed exactly and the timestamp must be a valid `DateTime`.
- The full header stores the values **as supplied** by the payload type. The index may hold adjusted values:
  - the timestamp is clamped to be non-decreasing and not before the segment base time;
  - `Ascending` / `Descending` values may be clamped (`LogMonotonicFieldViolation.Clamp`).
- `Hash` / `Handle` fields store their source in the header and the hash or handle in the index. Readers verify hash matches and overflow handles against the header source.
- Total record length: `8 + varint size + meta length + payload length` (`Full`), `10 + meta length + payload length` (`FullReadable`), `8 + payload length` (`Minimal`).

### 6.6 Zeroed records (secure delete)

In segments whose index header has the secure delete setting ([§7.1](#71-header-logindexfileheader-version-2)), the record of every deleted entry is overwritten with zeros in place, except its length information:

| Mode | Kept | Zeroed |
|---|---|---|
| `None` | – | whole record |
| `Minimal` | u32 payload length | CRC, payload |
| `Full` | u32 payload length, varint meta length | CRC, meta, payload |
| `FullReadable` | u32 payload length, u16 meta length | CRC, meta, payload |

- Record lengths stay parseable, so recovery and positions of following records are unaffected. A record whose prefix can't be parsed is zeroed completely.
- The CRC is zeroed because it could reveal small payloads. A zeroed record fails CRC and structure checks; readers never decode deleted records of secure-delete segments.
- The index record keeps its values (time, flags, type id, field values, hashes, handles): time and `Ascending` / `Descending` values must stay ordered for binary search. `handles.tbl` entries are shared and stay as well.

**`zeroing.jnl`** (pending-zeroing journal): a sequence of u64 little-endian entry ids, no header. A trailing partial id is ignored. Write order of a secure delete:
1. Append the entry id to the journal (fsynced with `FlushToDisk`).
2. Set the `Deleted` flag in the index and flush.
3. Zero the record and flush the segment.
4. Delete the journal.

On open, the writer zeroes every journaled entry that is flagged deleted in a secure-delete segment (idempotent), then deletes the journal. Other ids (crash before step 2, torn or foreign content) are ignored.

## 7. `.idx` – index file

File header followed by fixed-size index records, one per segment record and in the same order. The record count is `(file length − header size) / record size`; a trailing partial record is ignored.

### 7.1 Header (`LogIndexFileHeader`, version 2)

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLIX"` |
| 4 | 2 | u16 version = 2 (CRC-32C segment records, compact `Full` header) |
| 6 | 4 | u32 header size in bytes (including the CRC; at most 16 MiB) |
| 10 | 2 | u16 settings: bit 0 = secure delete (records of deleted entries are zeroed, [§6.6](#66-zeroed-records-secure-delete)) |
| 12 | 16 | Log id |
| 28 | 4 | u32 segment sequence |
| 32 | 8 | i64 base time ticks (UTC) |
| 40 | var | Schema of the segment ([§3](#3-schema-encoding)) |
| size − 4 | 4 | CRC-32 over all preceding header bytes |

The base time is the timestamp of the segment's first entry: the header is created with the creation time and rewritten in place (same size) before the first record is written.

The secure delete setting is taken from the writer options for new segments. A closed segment without it gets it (header rewritten in place) on its first delete while the option is on, after all of its already deleted records were zeroed and flushed. Once set, it is never cleared.

### 7.2 Record

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | u32 time offset = `(timestamp ticks − base time ticks) / resolution ticks` (rounded down) |
| 4 | 4 or 8 | Position: byte offset of the record start in the `.log` file |
| 4 + position size | flag size | Flags |
| … | type id size | Type id (omitted if the size is 0) |
| … | per field | Field values in schema order, each with the field's size |

Records have no checksum. Rules:
- Time offsets are non-decreasing within a segment, which enables binary search by time.
- Positions are strictly increasing.
- `Ascending` / `Descending` values never decrease or increase within the log.

Stored field values by kind:
- `Raw`, `Ascending`, `Descending`: the value as supplied (or clamped, see [§6.5](#65-notes)).
- `Hash`: 64-bit FNV-1a over the UTF-8 bytes of the source (offset basis `14695981039346656037`, prime `1099511628211`), masked with the field's max value. A null source is stored as 0. Matches are verified against the header source.
- `Handle`: handle from `handles.tbl` ([§10](#10-handlestbl--lookup-table-file)). 0 = null or empty source. The field's max value is the **overflow handle**: it is stored for any value whose handle is ≥ max value, and records holding it are verified against the header source.

The only in-place modification of a record is setting the `Deleted` flag (bit 0). In secure-delete segments the segment record is zeroed afterwards ([§6.6](#66-zeroed-records-secure-delete)).

## 8. `.zmp` – zone map file

Optional accelerator (`LogZoneMap`): one summary entry per block of consecutive index records. A missing, foreign or corrupt zone map only disables block skipping. The writer repairs it on open.

### 8.1 Header (38 bytes)

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLZM"` |
| 4 | 2 | u16 version = 1 |
| 6 | 2 | Reserved (0) |
| 8 | 16 | Log id (must match the index header) |
| 24 | 4 | u32 segment sequence (must match the index header) |
| 28 | 4 | u32 block size (records per block, 16 … 1,048,576; default 1024) |
| 32 | 2 | u16 entry size (must match the segment schema) |
| 34 | 4 | CRC-32 over bytes 0–33 |

### 8.2 Entries

Entry `i` summarizes index records `[i × block size, i × block size + count)`. All values use the sizes of the segment schema:

| Size | Content |
|---|---|
| 4 | u32 record count (≥ 1) |
| flag size | OR of all flags |
| flag size | AND of all flags |
| type id size | Min type id |
| type id size | Max type id |
| per field: 2 × field size | Min value, max value |
| 4 | CRC-32C over the preceding entry bytes |

Entry size = `4 + 2 × flag size + 2 × type id size + Σ 2 × field size + 4`.

Rules:
- Entries are written when a block is complete. A partial last block is written only when the segment is closed, so only the last entry of a closed segment may have count < block size.
- Entries are immutable. The `Deleted` flag is set later in the index, so the flag summaries don't reflect deletions.
- The zone map is created before the index file, so a reader that sees the index also sees the zone map header.

## 9. `segments.sum` – segment summary file

Optional accelerator (`LogSegmentSummaryFile`): one entry per closed segment, so queries can skip segments without opening their files. A missing, foreign or corrupt file only disables skipping.

### 9.1 Header (44 bytes)

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLSS"` |
| 4 | 2 | u16 version = 1 |
| 6 | 2 | Reserved (0) |
| 8 | 16 | Log id |
| 24 | 16 | File id (new random GUID per created file; lets readers detect a recreated file) |
| 40 | 4 | CRC-32 over bytes 0–39 |

### 9.2 Entries (appended at rollover)

| Size | Content |
|---|---|
| 4 | u32 entry length (including this field and the CRC; at most 16 MiB) |
| 4 | u32 segment sequence |
| 8 | i64 start time ticks (from the segment file name, second precision) |
| 8 | i64 index file length the summary describes |
| 8 | i64 timestamp ticks of the first record |
| 8 | i64 timestamp ticks of the last record |
| 2 | u16 schema length |
| var | Segment schema ([§3](#3-schema-encoding)) |
| var | Zone map entry ([§8.2](#82-entries)) summarizing all records of the segment, in the layout of that schema |
| 4 | CRC-32C over the preceding entry bytes |

Rules:
- A summary is only valid while sequence, start time and index file length match the segment's index file. Any later change of the index length (append, recovery truncation) invalidates it.
- The last valid entry per sequence wins. Loading stops at the first torn or corrupt entry; the writer truncates such a tail.
- An entry is appended before the next segment is created, so readers that see the new segment also see the summary of the closed one.
- The file is deleted when a new log starts in an empty folder (sequences restart at 1).

## 10. `handles.tbl` – lookup table file

Mandatory if the schema has `Handle` fields (`LogHandleTableFile`). Append-only; maps the source values of all `Handle` fields to handles. Handles are never reused or changed.

### 10.1 Header (44 bytes)

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLHT"` |
| 4 | 2 | u16 version = 1 |
| 6 | 2 | Reserved (0) |
| 8 | 16 | Log id |
| 24 | 16 | File id (new random GUID per created file; lets readers detect a recreated table) |
| 40 | 4 | CRC-32 over bytes 0–39 |

### 10.2 Entries

```
u32 entry length | u8 kind | u16 field slot | kind-specific data | u32 CRC-32C(all preceding entry bytes)
```

The entry length includes the length field and the CRC. Minimum 12 bytes, maximum 64 MiB.

| Kind | Data | Meaning |
|---|---|---|
| 1 (field) | UTF-8 field name (non-empty) | Declares the field for `slot`. Slots are assigned in order of appearance (0, 1, …); the name is unique. |
| 2 (value) | u64 handle, UTF-8 source value (non-empty) | Assigns `handle` (≠ 0) to the value in the field of `slot`. |

Rules (an entry violating them is invalid and loading stops there):
- A value entry's slot must be declared by an earlier field entry.
- Per field, handles strictly increase in file order (gaps are possible) and each value appears only once.
- Tables are keyed by field **name**, not by schema position, so they survive schema changes (fields added, removed or resized).

Handle numbering:
- 0 = null or empty source; never stored.
- Handles are assigned sequentially from 1 per field.
- If the next handle is ≥ the writer's field max value, the value gets no table entry and records store the overflow handle. After the field grows, such values get regular handles.

Consistency rules:
- A new entry is flushed to the OS before the index record referencing it is written. The table is fsynced before index data becomes durable and at every rollover.
- On open, the writer truncates a torn or invalid tail. Handles found in the active segment's index but missing in the table are restored from the record headers. Handles that can't be restored are still reserved (never reassigned).
- A missing, corrupt or foreign table is recreated (new file id) and rebuilt from the record headers of all segments.

## 11. Write order and recovery

Ordering guarantees the writer relies on:

| Step | Order |
|---|---|
| New segment | `.log` created → `.zmp` header written and flushed → `.idx` created with header and fsynced |
| New payload type | `types.map` created or the new entries appended before the first record with the new id |
| Schema change | `schema.def` replaced when the writer is constructed, before segments are opened; a schema differing from the active segment's starts a new segment |
| Append | segment record and index record are written (after a new `handles.tbl` entry, if any); zone map entry when a block completes |
| Rollover | `handles.tbl` fsync → final partial zone map entry → `segments.sum` entry → next segment |
| Delete | `Deleted` flag set in the index; with secure delete: `zeroing.jnl` entry → flag → zeroed record → journal deleted ([§6.6](#66-zeroed-records-secure-delete)) |

Recovery of the active (last) segment on open:
1. Walk the index records backwards and keep the last one whose segment record is complete. Its length is read from the record prefix; with `None`, the position must be within the segment file.
2. Truncate the index file after that record and the segment file after the end of its record.
3. Zone map: keep valid entries of complete blocks within the recovered index, truncate the rest and rebuild missing entries from the index. If the header is missing, foreign or invalid, recreate the zone map.
4. Lookup table: repair as described in [§10](#10-handlestbl--lookup-table-file).
5. Pending-zeroing journal: replayed as described in [§6.6](#66-zeroed-records-secure-delete); this may also zero records of closed segments.

Apart from step 5, closed segments are not modified by recovery.

### Single writer, concurrent readers

- The writer holds `writer.lock` open with exclusive sharing (`FileShare.None`; on Unix an advisory `flock`) for its lifetime; a second writer, in the same or another process, fails to open the log. The OS releases the lock when the process ends, so a left-behind file never blocks a new writer.
- Readers open all files with read/write/delete sharing and never write. They may run in other processes on the same machine; network shares are not supported for concurrent use (locking and change visibility depend on the share).
- Readers resolve type ids by name from `types.map` and reload it when it grew. A missing `types.map` is only accepted for a log without entries.
- Readers find segments created by other processes by the folder's last-write time and by probing for the file of the segment following the newest known one (on Windows the folder time may be updated lazily).

## 12. Planned changes

- **Block-wise segment compression** (`.log` with an embedded block table, GZip default, optional Zstandard): see `plans/storage-revamp/log-storage/10-compression.md`.
- **`Text` framing** (framing value 1): line-based, human-readable segment records.

Any format change must bump the version of the affected file and keep readers compatible with older versions (see `plans/storage-revamp/overview.md`).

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
  - **CRC-32C** (Castagnoli, reflected polynomial `0x82F63B78`): records and entries (segment records, zone map entries, summary entries, lookup table entries, type map entries) and the whole-file key state files (§11).
  - Both use the standard init `0xFFFFFFFF` and final XOR `0xFFFFFFFF`. A checksum always covers all preceding bytes of its header/entry unless stated otherwise.
- **Magic numbers** are 4 ASCII characters stored in file order (as u32 little-endian, e.g. `"FLIX"` = `0x58494C46`).
- **Versions**: every file carries a u16 version (the compressed segment footer and the key state files a u8 version plus u8 flags). Readers reject unknown versions: for mandatory files with an error, for optional accelerator files by ignoring the file.

## 2. Folder layout

One folder per log; a log is fully self-contained in its folder.

| File | Required | Content |
|---|---|---|
| `schema.def` | yes | Current schema and log id ([§4](#4-schemadef--schema-file)) |
| `types.map` | yes (created before the first entry; append-only) | Payload type name ↔ id ([§5](#5-typesmap--payload-type-map)) |
| `segment.<seq>.<start>.log` | yes | Segment file: framed payload records ([§6](#6-log--segment-file)) |
| `segment.<seq>.<start>.log.gz` | instead of `.log` (produced by writer maintenance, see `LogMaintenancePolicy.CompressAfter`, or `LogCompressedSegment.CompressSegment`; never for the last segment) | Block-wise compressed segment file of a closed segment ([§6.7](#67-loggz--compressed-segment-file)) |
| `segment.<seq>.<start>.idx` | yes | Index file of the segment: header + fixed-size records ([§7](#7-idx--index-file)); of closed segments optionally block-wise compressed ([§7.3](#73-compressed-index-closed-segments)) |
| `segment.<seq>.<start>.zmp` | no (accelerator) | Zone map: block summaries of the index ([§8](#8-zmp--zone-map-file)) |
| `segments.sum` | no (accelerator) | One summary per closed segment ([§9](#9-segmentssum--segment-summary-file)) |
| `handles.tbl` | yes, if the schema has `Handle` fields | Lookup table: source value ↔ handle ([§10](#10-handlestbl--lookup-table-file)) |
| `segment.<seq>.<start>.key` | no (accelerator, only with `LogStorageOptions.KeyState`) | Key file of a closed segment: the keys changed in it ([§11.2](#112-key--key-file)) |
| `keys.state` | yes, with `LogStorageOptions.KeyState` (created by the writer) | Merged key state: oldest / newest entry per key ([§11.3](#113-keysstate--key-state-file)) |
| `keys.retired` | no (created by retention with key state) | Latest values of keys whose segments retention removed ([§11.4](#114-keysretired--retired-values)) |
| `zeroing.jnl` | transient | Pending-zeroing journal of a secure delete in progress ([§6.6](#66-zeroed-records-secure-delete)); replayed and deleted on open |
| `compaction.jnl` | no (created by deletes in compressed segments) | Recompaction hints: ids of entries deleted after compaction ([§6.7](#67-loggz--compressed-segment-file)); processed by maintenance passes |
| `writer.lock` | – | Held open exclusively by the active writer ([§12](#12-write-order-and-recovery)); content unused, may be left behind |
| `schema.def.tmp`, `types.map.tmp` | – | Transient files of an atomic replace (schema) or creation (type map); can be deleted |
| `segment.<seq>.<start>.log.gz.tmp` | – | Transient file of a segment compression or a secure-delete rewrite of a compressed segment; deleted by the writer on open |
| `segment.<seq>.<start>.idx.tmp` | – | Transient file of an index compression; deleted by the writer on open |
| `segments.sum.tmp` | – | Transient file of a summary file rewrite after retention; deleted by the writer on open |
| `segment.<seq>.<start>.idx.damaged` | – | Copy of a damaged index file that was replaced by a rebuilt one ([§12](#12-write-order-and-recovery)); not used, removed with its segment |
| `segment.<seq>.<start>.key.tmp`, `keys.state.tmp`, `keys.retired.tmp` | – | Transient files of a key state file replace; on open, a valid state / retired temp file replaces an invalid or missing original, all others are deleted |

**Segment file names**: `segment.<seq>.<start>.<ext>`
- `<seq>`: segment sequence, u32, 10 decimal digits with leading zeros (`D10`). Starts at 1, increases by 1 per segment.
- `<start>`: wall-clock creation time of the segment, UTC, `yyyyMMddHHmmss`.
- `.log`, `.idx` and `.zmp` of one segment share the base name. The sequence and start time make names unique when archives of different times are combined.

**Entry ids** (`LogEntryId`, not stored in files): u64 = `(segment sequence << 32) | index of the record in the index file`. Stable: records are never removed from an index.

**Archives and snapshots** have the same layout, so a `LogReader` reads them directly:
- Archive folder (`LogRetentionPolicy.ArchiveDirectory`): segments removed by retention (all their files) plus copies of `schema.def` (log id of the source log), `types.map` and `handles.tbl`. Its sequences are below those of the live log, so `MultiLogReader` over archive and live log yields the full history. Moving archived segment files back into the log folder re-attaches them.
- Snapshot (`LogWriter.CreateSnapshotAsync`): all files of the closed segments, the active segment's files up to the captured end, `schema.def`, `types.map`, `handles.tbl`, `segments.sum`, `keys.state` and `keys.retired`. No `writer.lock`, `zeroing.jnl` or `compaction.jnl`. A writer can open and continue it.
- Archives keep the `.key` files of their segments but have no `keys.state` / `keys.retired`; latest-value queries are not supported on them.

## 3. Schema encoding

Shared by `schema.def`, the index file header and segment summary entries (`LogIndexSchemaCodec`). Fixed part: 15 bytes.

| Offset | Size | Content |
|---|---|---|
| 0 | 8 | i64 time resolution in ticks (> 0, ≤ 1 minute; default 1000 = 100 µs) |
| 8 | 1 | Position size: 4 or 8 |
| 9 | 1 | Header mode: 0 = `Full`, 1 = `Minimal`, 2 = `None`, 3 = `FullReadable` |
| 10 | 1 | Framing: 0 = `Binary`, 1 = `Text` ([§6.10](#610-text-framing)) |
| 11 | 1 | Number of user flags (0–62) |
| 12 | 1 | Type id size: 0, 1 or 2 |
| 13 | 2 | u16 number of custom fields |
| 15 | var | Flag names: per flag u16 length + UTF-8 name |
| … | var | Fields: per field u8 kind, u8 size (1–8), u16 length + UTF-8 name |

**Field kinds**: 0 = `Raw`, 1 = `Hash`, 2 = `Handle`, 3 = `Ascending`, 4 = `Descending`.

Validation rules: flag and field names are non-empty and unique; `Hash` and `Handle` fields require header mode `Full` or `FullReadable`.

**Derived values**:
- **Flag size**: total flags = 2 reserved + user flags → 1 byte (≤ 8), 2 (≤ 16), 4 (≤ 32) or 8 bytes.
- **Flag bits**: bit 0 = `Deleted`, bit 1 = `KeyDropped` (drop entry of `LogWriter.DropKey`, see [§11](#11-key-state-files)), user flag `i` = bit `2 + i`.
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

No file header: the first record starts at offset 0 and records follow each other without padding. The index stores the start position of every record. The record layout depends on the header mode of the segment's schema and its framing: §6.1 to §6.6 describe `Binary` (`LogBinaryRecordFraming`), [§6.10](#610-text-framing) describes `Text`. The payload is the output of the payload type's codec (default `JsonLogEntryCodec`: compact UTF-8 JSON; `SelectiveLogEntryCodec`: [§6.9](#69-selective-payload-selectivelogentrycodec)). The codec isn't recorded in the log: readers must register the same one.

### 6.1 `None`

```
payload
```

The record ends at the start position of the next index record, or at the end of the segment file for the last record. No corruption detection and no recovery of the segment from its own content.

Limitation: segment data is written before its index records (§12), so a reader that reads the newest entry during an append may take following data as part of its payload. Use another header mode for logs that are read while they are written.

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
- The CRC is zeroed because it could reveal small payloads. A zeroed record fails CRC and structure checks; readers never decode deleted records of secure-delete segments (nor of compacted compressed segments, [§6.7](#67-loggz--compressed-segment-file)).
- The index record keeps its values (time, flags, type id, field values, hashes, handles): time and `Ascending` / `Descending` values must stay ordered for binary search. `handles.tbl` entries are shared and stay as well.

**`zeroing.jnl`** (pending-zeroing journal): a sequence of u64 little-endian entry ids, no header. A trailing partial id is ignored. Write order of a secure delete (one or several entries of a segment):
1. Append the entry ids to the journal, overwriting a trailing partial id (fsynced with `FlushToDisk`).
2. Set the `Deleted` flags in the index and flush.
3. Zero the records and flush the segment.
4. Delete the journal, unless it already had ids before step 1: they belong to a delete that failed after step 2 and are zeroed on the next open.

On open, the writer zeroes every journaled entry that is flagged deleted in a secure-delete segment (idempotent), then deletes the journal. Other ids (crash before step 2, torn or foreign content) are ignored.

### 6.7 `.log.gz` – compressed segment file

Block-wise compressed `.log` of a closed segment (`LogCompressedSegment`, `LogCompressedSegmentReader`, codec `GZipLogSegmentCompression`). The writer's maintenance (`LogMaintenancePolicy.CompressAfter`, `LogWriter.RunMaintenanceAsync`) or `LogCompressedSegment.CompressSegment` produces it from a closed segment (temp file `<seg>.log.gz.tmp`, flush, validate, rename, delete `.log`); the last segment of a log is never compressed. `LogReader` reads it transparently when the `.log` is missing (`.log` wins if both exist). On open, the writer deletes leftover temp files and, if both files exist, deletes the `.log` when the compressed file opens and has its length, otherwise the compressed file. Secure delete rewrites affected blocks with zeroed records via the temp file and `File.Replace`. The file is a valid multi-member gzip file: `gzip -dc` outputs the original `.log` (of a compacted file: with the records of deleted entries zeroed).

**Compaction** (`LogMaintenancePolicy.CompactClosedSegments`, default on; `CompressSegment(..., compact)`): while compressing, the records of entries flagged deleted in the index are zeroed in the compressed blocks exactly like secure-deleted records ([§6.6](#66-zeroed-records-secure-delete)), so they compress to almost nothing. Positions, uncompressed length, index and zone maps are unchanged (ids stay stable); the `.log` is not modified. The footer flag `Compacted` is set; readers never decode records of deleted entries of a compacted file, also of entries deleted after compaction (their records are zeroed by recompaction or a later secure delete). Uncompressed segments are never compacted.

**Recompaction** (`LogMaintenancePolicy.RecompactThreshold`, default 0.25): a non-secure delete in a closed segment without `.log` appends the entry id (a batch delete: all its ids of the segment) to `compaction.jnl` (u64 little-endian ids, no header, not flushed; a trailing partial id is ignored). A maintenance pass groups the ids by segment and, once the records of the journaled entries that are flagged deleted reach the threshold × uncompressed length of a compacted file, zeroes them like a secure delete (affected blocks rewritten via temp file and `File.Replace`). Ids of other segments stay journaled; ids of removed, uncompressed, uncompacted or damaged segments, of the active or later segments and of entries not flagged deleted are dropped. The journal is only a hint: losing or damaging it leaves records unzeroed (still never returned) and can only zero records of deleted entries.

Layout: `block 0 … block n-1 | table chunk(s) | footer chunk`.

- **Blocks**: the `.log` bytes split at record starts (from the index). A block ends at the first record start at or after the target block size, or at the end of the file; a record larger than the target forms one oversized block. Each block is one gzip member: 10-byte header `1F 8B 08 00 00000000 00 FF` (no flags, MTIME 0, OS 255), raw deflate data, CRC-32 of the uncompressed block, u32 uncompressed size. Readers reject members with header flags.
- **Metadata chunk**: an empty gzip member carrying data in its extra field, ignored by gzip tools (26 bytes + data):

| Offset | Size | Content |
|---|---|---|
| 0 | 10 | Header `1F 8B 08 04 00000000 00 FF` (flag `FEXTRA`) |
| 10 | 2 | u16 XLEN = data length + 4 |
| 12 | 2 | Subfield id `'F','L'` |
| 14 | 2 | u16 data length (≤ 65,531) |
| 16 | n | Data |
| 16+n | 2 | Empty final deflate block `03 00` |
| 18+n | 8 | CRC-32 = 0, size = 0 |

- **Block table**: varint pairs (uncompressed size, compressed size) per block in file order, split over as many metadata chunks as needed. Both sizes are > 0; uncompressed sizes ≤ max block size.
- **Footer**: the last metadata chunk, always 48 data bytes (74 bytes for GZip), so readers read a fixed number of bytes at the end of the file:

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLCB"` |
| 4 | 1 | u8 version = 1 |
| 5 | 1 | u8 flags: bit 0 `Compacted`; other bits must be 0 (rejected) |
| 6 | 2 | u16 codec id (1 = GZip, 2 = Zstandard; 0 invalid) |
| 8 | 4 | u32 target block size (1 … 64 MB) |
| 12 | 4 | u32 max block size (largest uncompressed block) |
| 16 | 8 | i64 uncompressed length (length of the original `.log`) |
| 24 | 4 | u32 block count |
| 28 | 8 | i64 table offset (= total size of the blocks) |
| 36 | 4 | u32 table length (bytes of the table chunks) |
| 40 | 4 | CRC-32C of the table data (concatenated chunk data) |
| 44 | 4 | CRC-32C over bytes 0–43 |

- **Validation on open**: footer framing, magic, CRC, version, flags and codec; table offset + table length = file length − footer chunk size; table chunks parse back to back and match the table CRC; the varints consume the table data exactly; uncompressed sizes sum to the uncompressed length and compressed sizes to the table offset. Every block read checks gzip header, size and CRC-32.
- An empty segment has no blocks and no table chunk (table length 0); the file is only the footer chunk.
- Codecs are resolved by codec id or file extension from `LogSegmentCompressions`. Other codecs (e.g. Zstandard, `.log.zst`, §6.8) use the same footer and table data in their own block and metadata framing.

### 6.8 `.log.zst` – Zstandard compressed segment file (.NET 11+)

Same container as §6.7 (layout, block split, table, footer with codec id 2, validation, maintenance and recovery), produced by codec `ZstdLogSegmentCompression` (`LogSegmentCompressions.Zstd`, the default codec of the .NET 11+ build). Only the .NET 11+ build of FeatureLoom can read and write it. The file is a valid sequence of zstd frames: `zstd -dc` outputs the original `.log` (of a compacted file: with the records of deleted entries zeroed).

- **Blocks**: each block is one zstd frame (magic `28 B5 2F FD`) with the content size in the frame header and the content checksum (XXH64, low 4 bytes) at the end. Readers reject blocks that don't start with the frame magic, don't end exactly with the frame, don't decode to exactly the block size or fail the checksum.
- **Metadata chunk**: a skippable frame, ignored by zstd tools (10 bytes + data):

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | u32 magic `0x184D2A5C` (skippable frame variant 0xC) |
| 4 | 4 | u32 frame size = data length + 2 |
| 8 | 2 | Tag `'F','L'` |
| 10 | n | Data (≤ 16 MB) |

- **Footer**: the last metadata chunk with the 48-byte footer of §6.7 (58 bytes for Zstandard).

### 6.9 Selective payload (`SelectiveLogEntryCodec`)

Written by `SelectiveSerializer<T>`. The payload doesn't describe itself: reading it requires the declared members (number and type).

```
varuint header | values of the members whose header bit is set, in order of their numbers
```

- **varuint**: 7 bits per byte, lowest first, bit 7 = another byte follows; a ninth byte holds 8 bits. **Zigzag** maps signed to unsigned numbers (0, -1, 1, -2 → 0, 1, 2, 3).
- **Header**: bit `n - 1` = the value of member `n` follows; one more bit above the last member is always set and marks the member count. Always `member count / 7 + 1` bytes. Header 0 (one byte) = null object.
- A member without its bit has the default value of its type (0, false, null). Members the reader doesn't declare are at the end and ignored; members missing in the payload keep the value of the factory.

| Member type | Value |
|---|---|
| `bool` | None (the header bit means true). `bool?`: u8 0 / 1 |
| `byte` | u8 |
| Other integers, `char`, enums | varuint; signed types as zigzag. The width isn't stored |
| `float`, `double` | varuint code. Lowest 3 bits 0–6: value = zigzag number in the remaining bits / (1, 10, 100, 1000, 10^4, 10^6, 10^7). Code 7: 8 bytes `double` follow. Code 15: 4 bytes `float` follow |
| `decimal` | u8 (bits 0–4 scale, bit 5 = high part follows, bit 6 = negative), varuint lower 64 bits, optional varuint upper 32 bits |
| `TimeSpan`, `TimeOnly` | u8 (bits 0–1 kind = 0, bits 2–3 unit: tick / ms / s / day, bit 4 = negative, bits 5–7 byte count - 1), then the number of units with that many bytes |
| `DateTime` | Like `TimeSpan`, relative to 2020-01-01; kind = `DateTimeKind` |
| `DateTimeOffset` | UTC time like `DateTime` with kind 0, then the offset in minutes as zigzag varuint |
| `DateOnly` | Days relative to 2020-01-01 as zigzag varuint |
| `Guid` | 16 bytes in the order of `Guid.ToByteArray()` |
| `string`, `byte[]` | varuint byte count, bytes (UTF-8) |
| Nullable value types | Like the value type; the header bit means not null |
| All others | varuint byte count, UTF-8 JSON |

### 6.10 Text framing

With framing `Text`, every record is a line of UTF-8 text (`LogTextRecordFraming`), for debugging with an editor, `grep`, `tail` or `jq`. Everything outside the `.log` is the same as with `Binary`.

| Mode | Record |
|---|---|
| `Full`, `FullReadable` (identical) | `<timestamp> <length> <crc> <meta>` + tab + `<payload>` + newline |
| `Minimal` | `<length> <crc> <payload>` + newline |
| `None` | `<payload>` + newline (with JSON payloads: NDJSON) |

```
2024-01-01T00:00:00.0000000Z 60 bb76949c [error] type=7 level=5 path="/a/b" user="Jörg"	{"msg":"hi"}
12 c10f4f3a {"msg":"hi"}
{"msg":"hi"}
```

- **Timestamp**: UTC, always 28 characters (`yyyy-MM-ddTHH:mm:ss.fffffffZ`).
- **Length**: decimal without leading zeros; number of bytes between the space after the CRC and the final newline (at most 2,147,483,647). The record length is therefore known from the first 49 bytes (`Full`) or 20 bytes (`Minimal`).
- **CRC-32C**: 8 lowercase hex digits; `Full`: over the timestamp and the counted bytes, `Minimal`: over the payload. A missing final newline makes the record corrupt as well.
- **Meta**, items separated by one space, always complete and in this order:
  - Flags: `[name|name]` in bit order, `[]` if none. Reserved flags: `*deleted`, `*dropped`; bits without a name: `*bit<n>`.
  - `type=<id>` (omitted if the type id size is 0).
  - All fields in schema order: `Hash` / `Handle` as `name="source"` with JSON escapes for `"`, `\` and control characters (null is written as empty); other kinds as `name=<decimal>`. Values are written as supplied, also if they exceed the field size.
  - Control characters, whitespace and ``" \ = | [ ] *`` in flag and field names are written as `\u00XX`.
- **Payload**: starts after the first tab of the meta and is stored unchanged. Records are delimited by the length and the index, not by newlines: payloads with newlines or binary data work, but the file is then not line-based or not readable as text.
- **Cleared records** (secure delete and compaction, [§6.6](#66-zeroed-records-secure-delete)): all bytes become spaces instead of zeros, except the length, the separators around it and the final newline (`None`: except the newline).
- **Recovery** ([§12](#12-write-order-and-recovery)): the last record must also end with a newline. This makes a torn last record detectable with `None`, in contrast to `Binary`; segment data without index record still can't be told apart from the last record there.
- Editing a segment file by hand breaks lengths, positions and checksums.

## 7. `.idx` – index file

File header followed by fixed-size index records, one per segment record and in the same order. The record count is `(file length − header size) / record size`; a trailing partial record is ignored. A compressed index ([§7.3](#73-compressed-index-closed-segments)) stores the records in blocks instead and holds its record count in the descriptor.

### 7.1 Header (`LogIndexFileHeader`, version 2)

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLIX"` |
| 4 | 2 | u16 version = 2 (CRC-32C segment records, compact `Full` header) |
| 6 | 4 | u32 header size in bytes (including the CRC; at most 16 MiB) |
| 10 | 2 | u16 settings: bit 0 = secure delete (records of deleted entries are zeroed, [§6.6](#66-zeroed-records-secure-delete)); bit 1 = compressed records ([§7.3](#73-compressed-index-closed-segments)). Unknown bits are rejected. |
| 12 | 16 | Log id |
| 28 | 4 | u32 segment sequence |
| 32 | 8 | i64 base time ticks (UTC) |
| 40 | var | Schema of the segment ([§3](#3-schema-encoding)) |
| size − 4 | 4 | CRC-32 over all preceding header bytes |

The base time is the timestamp of the segment's first entry: the header is created with the creation time and rewritten in place (same size) before the first record is written. A reader that opened the segment before must therefore read the header again once a record exists.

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

### 7.3 Compressed index (closed segments)

Optional (`LogMaintenancePolicy.CompressIndex`, or `LogCompressedIndex.CompressIndex`); never for the last segment. Pays off for many small entries, whose index records can outweigh their compressed payloads. The compressed file replaces the index under the same name (temp file `.idx.tmp`, flushed to disk, verified, then atomic replace). Layout:

| Part | Content |
|---|---|
| Header | Index header of [§7.1](#71-header-logindexfileheader-version-2), same size, settings bit 1 set |
| Descriptor (48 bytes) | see below |
| Deleted bitmap | `ceil(count / 8)` bytes, bit `i & 7` of byte `i >> 3` = record `i` deleted |
| Blocks | compressed blocks, back to back |
| Block table | per block: u32 compressed size + the block's first record (unencoded, record size bytes) |

Descriptor:

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | Magic `"FLXC"` |
| 4 | 1 | Version = 1 |
| 5 | 1 | Reserved (0) |
| 6 | 2 | u16 codec id ([§6.7](#67-loggz--compressed-segment-file)) |
| 8 | 4 | u32 records per block (power of two, at most 2^20; default: as many as fit 16 KiB) |
| 12 | 4 | u32 block count |
| 16 | 8 | u64 record count |
| 24 | 8 | u64 file offset of the block table |
| 32 | 4 | u32 block table length |
| 36 | 4 | CRC-32C over the block table |
| 40 | 4 | Reserved (0) |
| 44 | 4 | CRC-32C over bytes 0–43 |

Blocks: each block holds `records per block` records (the last one fewer), encoded before compression with the codec's block format: time offsets and positions delta-encoded (each minus its predecessor in the block, wrapping, the first unchanged), then the bytes shuffled (byte `b` of record `i` at `b · n + i`). Blocks start right after the bitmap and follow each other in table order.

Rules:
- The records keep the `Deleted` flags they had when compressed; later deletes only set bitmap bits (in place). A record is deleted if its flag or its bitmap bit is set. With secure delete, the segment record is zeroed as in [§6.6](#66-zeroed-records-secure-delete).
- The block table makes binary searches by time and monotonic fields decode only one block.
- The segment remains readable in all other respects; record order, entry ids and the zone map are unchanged.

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
- A summary is only valid while sequence, start time and index file length match the segment's index file. Any later change of the index length (append, recovery truncation) invalidates it. After an index compression ([§7.3](#73-compressed-index-closed-segments)) the writer appends a copy of the summary with the new index length.
- The last valid entry per sequence wins. Loading stops at the first torn or corrupt entry; the writer truncates such a tail.
- An entry is appended before the next segment is created, so readers that see the new segment also see the summary of the closed one.
- The file is deleted when a new log starts in an empty folder (sequences restart at 1).
- Entries of segments removed by retention are ignored. When they outnumber the live entries, the writer rewrites the file with the live entries only and a new file id (temp file `segments.sum.tmp`, then atomic replace); readers detect the new file id and reload.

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

## 11. Key state files

Only with `LogStorageOptions.KeyState` (`LogKeyStatePolicy`). They let `LogReader.QueryLatestAsync` find the latest entry per key at a time T without scanning all segments. A **key** is the payload type id (if `IncludeTypeInKey`) plus the handles of 1–4 `Handle` index fields (by name); an entry without all key fields set (handle 0) has no key. Values are never copied: the files only reference entries (ids are hints; readers check the deleted flag and time in the index and fall back to scans).

All three files are whole-file structures, rewritten as a whole (temp file + atomic replace) and protected by a trailing CRC-32C over all preceding bytes. A file with a bad CRC, magic, version, log id or another key layout is ignored (key file: rebuilt from the index; state: rebuilt by the maintenance; retired table: discarded).

### 11.1 Common parts

Header (all files):

| Size | Content |
|---|---|
| 4 | Magic: `"FLKF"` (key file), `"FLKS"` (state), `"FLKR"` (retired values) |
| 1 | u8 version = 1 |
| 1 | u8 flags (key file: bit 0 = linked; others: 0) |
| 16 | Log id |

**Key layout** (in every file, before the key count):

```
u8 flags (bit 0: type id in key) | u8 key field count (1..4) | per field: u8 stored width (1..8) | u16 name length | UTF-8 field name
```

The stored width is the number of bytes needed for the largest handle of that field in the file. **Key**: `[u16 type id]` (if bit 0) + per field its handle as little-endian unsigned integer of the stored width. Entries are sorted by key (type, then handles). **Entry id**: u32 segment sequence + u32 entry index.

### 11.2 `.key` – key file

Per closed segment: the keys that occur in it (entries deleted before the file was written or rebuilt may be left out; later deletes don't change it).

```
header | u32 segment sequence | key layout | u32 key count
per key: key | u32 first entry index | i64 first index ticks | u32 last entry index | i64 last index ticks | u32 previous segment
u32 CRC-32C
```

- Ticks are the entry's index timestamp (`LogIndexFileHeader.FromTimeOffset`).
- `previous segment`: the sequence of the newest older segment containing the key (0 = none). Only valid if the linked flag is set: the writer writes the file unlinked at rollover (not flushed to disk); the maintenance merge sets the links and rewrites it durably.
- It belongs to its segment: retention removes or archives it, snapshots copy it.

### 11.3 `keys.state` – key state file

```
header | u32 covered sequence | i64 max age ticks | key layout | u32 key count
per key: key | id oldest entry | i64 oldest ticks | id newest entry | i64 newest ticks
u32 CRC-32C
```

- Merges all key files up to `covered sequence`. Newer segments (incl. the active one) are read from their key files or, if missing, by scanning their index.
- `max age ticks`: `LogKeyStatePolicy.MaxAge` (0 = none), so readers apply the key expiry. The writer rewrites the file on open if the option changed.
- Written by the maintenance merge (never on the append path). The writer creates an empty one (covered 0) on open if it is missing. If no key state is configured, the writer uses the key configuration and max age stored here (or the key configuration of `keys.retired` if this file is missing or damaged). Another key configuration replaces the file by an empty one and deletes `keys.retired`; disabling the key state (`LogKeyStatePolicy.Enabled` = false) deletes both files. These changes require `LogStorageOptions.UpdateExistingLog`.
- After retention removed segments, the entries whose newest entry was in a removed segment are purged (readers answer them from `keys.retired`). A key that gets new entries later is added again with its link pointing to no segment (0).

### 11.4 `keys.retired` – retired values

Before retention removes a segment, the latest undeleted value of each of its keys is copied here, replacing the key's older retired value. If that value is a drop entry (`KeyDropped`), the key's retired value is removed instead. With a max age, retired values older than the segment's newest keyed entry (capped at now) minus the max age are removed, too. With `LogKeyStatePolicy.MaxRetiredValues`, the excess is removed last: deleted values first, then the ones with the lowest entry ids. The limit is not stored in the file.

```
header | u16 schema count | schemas (encoding of §3) | key layout | u32 count
per key: key | id original entry | i64 index ticks | u16 schema index | u8 deleted | index record (record size of the schema)
         | u32 record length | framed segment record (as in the segment, uncompressed)
u32 CRC-32C
```

- Deleting a retired value (by its original id) sets the deleted byte and the `Deleted` flag in the index record and drops the record (length 0). With secure delete, the old file is overwritten with zeros before it is replaced.
- The file can hold values of a segment that still exists (removal failed or interrupted after its values were retired, or segment moved back from the archive). Deletes in such a segment also delete the copy, before the entry is marked in the index. Retiring the segment again keeps values of newer segments. The older retired values of its keys are already gone, so latest-value queries at times within that segment (or after deleting the key's entries in it) can miss keys, as they do before the oldest entry once the segment is removed.

## 12. Write order and recovery

Ordering guarantees the writer relies on:

| Step | Order |
|---|---|
| New segment | `.log` created → `.zmp` header written and flushed → `.idx` created with header and fsynced |
| New payload type | `types.map` created or the new entries appended before the first record with the new id |
| Schema change | `schema.def` replaced when the writer is constructed, before segments are opened; a schema differing from the active segment's starts a new segment (if the active segment is empty, `types.map` is created first) |
| Append | segment record is written before its index record (after a new `handles.tbl` entry, if any), also within large batches: the segment data is flushed to the file before a full index buffer is. Otherwise readers see an entry whose record is missing, skip it as unreadable and never return to it. Zone map entry when a block completes |
| Rollover | `handles.tbl` fsync → buffered segment data, then buffered index records written to their files (both fsynced with `FlushToDisk`) → final partial zone map entry → `segments.sum` entry → next segment: empty `.log` → `.zmp` with its header → `.idx.tmp` with the complete header, flushed to disk → renamed to `.idx`, which makes the segment visible. An explicit rollover of an empty active segment does nothing, so closed segments always have entries (except after a schema change, see above). |
| Delete | `Deleted` flag set in the index (bitmap bit in a compressed index); with secure delete: `zeroing.jnl` entry → flag → zeroed record → journal deleted ([§6.6](#66-zeroed-records-secure-delete)); without, in a compressed closed segment: flag → `compaction.jnl` entry |
| Recompaction | Under the maintenance lock: per segment reaching the threshold, compressed file rewritten (temp flushed to disk + replace) → `compaction.jnl` rewritten without the processed ids (not atomic; a torn journal only loses hints) |
| Index compression | Under the maintenance lock (closed-segment deletes take it too): `.idx.tmp` written, flushed to disk and verified → atomic replace of the `.idx` → `segments.sum` entry with the new index length ([§7.3](#73-compressed-index-closed-segments)) |
| Retention | Oldest closed segments first, one after another: `.idx` deleted first (readers list index files) → all other files of the sequence (`.zmp`, `.log` / `.log.gz` / `.log.zst`, temp files). Files are deleted, not overwritten, also with secure delete. The active segment is never removed. The free disk space safeguard (`MinFreeDiskSpace`) only adds segments to the removed prefix. |
| Retention with archive | Once per pass before the first segment: archive folder created, its `schema.def` checked (another log id fails the pass), then `schema.def`, `types.map` and `handles.tbl` (up to the written end) copied into it (temp file → atomic replace; unchanged files are skipped). Per segment as above, but `.idx` and the other files are moved into the archive (replacing existing targets); temp files are deleted. |
| Snapshot | Under the maintenance and delete locks (no compression, retention or deletes; appends continue): active segment ends and metadata captured under the write lock → closed segment files copied → active segment prefixes copied → `types.map`, `handles.tbl`, `segments.sum`, `keys.state`, `keys.retired`, `schema.def` written last. Target files are flushed to disk. |
| Key file | At rollover, before the next segment: `.key.tmp` written (not flushed to disk) → replace. Failures only log a warning. |
| Key state merge | Under the maintenance lock: per unmerged closed segment its key file linked and rewritten durably (temp flushed to disk + replace) → once per pass `keys.state` rewritten (temp flushed to disk + replace) with the new covered sequence. A crash in between leaves linked key files above the covered sequence; their links are still valid. |
| Retention with key state | Per segment, before its files are removed: `keys.retired` rewritten (temp flushed to disk + replace). A segment not yet merged into `keys.state` is kept (retried by the next pass). A crash in between leaves retired values whose segment still exists ([§11.4](#114-keysretired--retired-values)); the next pass removes the segment. After the pass, under the maintenance lock: `keys.state` rewritten without the entries of removed segments; if that fails or is interrupted, the stale entries still resolve to the retired values. |

Recovery of the active (last) segment on open:
1. Walk the index records backwards and keep the last one whose segment record is complete. Its length is read from the record prefix; with `None`, the position must be within the segment file. With `Text` framing, the record must also end with a newline.
2. With a full record header: compare that index record with its segment record and append index records for the complete segment records behind it (the end of the index file was lost). Flush the index if it changed.
3. Truncate the index file after the last record and the segment file after the end of its record.
4. Zone map: keep valid entries of complete blocks within the recovered index, truncate the rest and rebuild missing entries from the index. If the header is missing, foreign or invalid, recreate the zone map.
5. Lookup table: repair as described in [§10](#10-handlestbl--lookup-table-file).
6. Pending-zeroing journal: replayed as described in [§6.6](#66-zeroed-records-secure-delete); this may also zero records of closed segments.

Interrupted segment creation: the files of the sequence after the last `.idx` are deleted on open if they are only an empty `.log`, a `.zmp` and an `.idx.tmp`; the previous segment becomes the active one again. A last `.idx` that ends within its header (older versions, copied folders) is deleted too if its `.log` exists and is empty; with data in the `.log`, the index is rebuilt (see below), and opening fails if that isn't possible.

**Index rebuild**: a missing or damaged `.idx` is recreated from the segment file on open, before the active segment is recovered. Requires a full record header (`Full`, `FullReadable`); entry ids stay the same.
- Checked on every open: missing `.idx` files, the header of the last index, and for closed segments, from the newest one down to the first intact one, the header and whether the last index record matches the last segment record. Other damage (e.g. a changed byte in the middle) is only found with `LogStorageOptions.VerifyIndexes`, which compares all segments completely.
- Order: `.idx` copied to `.idx.damaged` → `.idx.tmp` written → `.key` files of this and later sequences, `keys.state.tmp` and `keys.state` deleted (rebuilt by the next merge) → `.zmp` replaced → `segments.sum` entry → `handles.tbl` fsync → `.idx.tmp` flushed to disk and renamed to `.idx`. The rebuilt index is never compressed.
- Existing index records are used where their position matches the segment record. They are the only source of the `Deleted` flag: without them, normally deleted entries reappear, while zeroed ones (secure delete, compaction) stay deleted. A damaged segment record followed by readable ones becomes a deleted entry.
- An index file is kept (with a warning) if later segment records can't be reached or none is readable. Files with an unsupported version or setting are never replaced.
- A lost header is recreated with the schema that fits most of the first records (candidates: `segments.sum`, neighbor segments, `schema.def`, configured schema); its base time is the time of the first readable record, but not before the end of the previous segment.

Interrupted retention: files of a sequence below the oldest remaining `.idx` can only be leftovers of a removal and are deleted on open (and in each retention pass). Files of later sequences without an `.idx` are kept (except for an interrupted segment creation, see above), and their index is rebuilt. Without configured retention limits and archive folder, a segment below the oldest `.idx` isn't treated as a leftover, so its index is rebuilt, too.
With an archive folder configured, such leftovers are moved into the archive if it holds the sequence's `.idx` (an interrupted move), deleted if it doesn't, and kept while the archive folder is missing (e.g. an unavailable volume).

Left-behind `.log.gz.tmp`, `.log.zst.tmp` and `.idx.tmp` files of interrupted compressions and `segments.sum.tmp` are deleted on open; the original files stay valid until their atomic replace.

Key state: missing or invalid key files are rebuilt from the index by the next merge (readers scan the index meanwhile). The writer rebuilds its in-memory keys of the active segment from the active index on open.

Apart from step 6, index rebuilds and retention leftovers, closed segments are not modified by recovery.

### Single writer, concurrent readers

- The writer holds `writer.lock` open with exclusive sharing (`FileShare.None`; on Unix an advisory `flock`) for its lifetime; a second writer, in the same or another process, fails to open the log. The OS releases the lock when the process ends, so a left-behind file never blocks a new writer.
- Readers open all files with read/write/delete sharing and never write. They may run in other processes on the same machine; network shares are not supported for concurrent use (locking and change visibility depend on the share).
- Readers resolve type ids by name from `types.map` and reload it when it grew. A missing `types.map` is only accepted for a log without entries (a single segment without records).
- Readers find segments created by other processes by the folder's last-write time and by probing for the file of the segment following the newest known one (on Windows the folder time may be updated lazily).
- Segments removed by retention: a reader that has the files open keeps reading them (delete sharing; Unix unlink and NTFS POSIX delete semantics) until it closes them; new queries no longer list them. A segment removed between listing and opening is skipped.
- Archive readers see newly archived segments like new segments of a live log (same-process readers are notified at once).
- Rebuilt index replacing an open index: same-process readers reopen the segment. Readers in other processes notice it by a changed file length, otherwise only when they reopen the segment.
- Compressed index replacing an open index: same-process readers reopen the segment at once (notified by the writer). Readers in other processes keep reading the replaced (unlinked) file until their next segment-list refresh; deletes made in the meantime are not visible to them.

## 13. Changes

No format changes are planned. Any format change must bump the version of the affected file and keep readers compatible with older versions (see `plans/storage-revamp/overview.md`).

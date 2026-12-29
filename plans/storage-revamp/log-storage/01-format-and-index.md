# Log Storage – Format and index

Parent: [log-storage.md](../log-storage.md)

Implemented byte-level formats: [FileFormats.md](../../../FeatureLoom.Core/LogStorage/docs/FileFormats.md). This file holds the design concept.

## Concept
- **Segments**: append-only files (`<name>.<seq>.<yyyyMMddHHmmss>.log`, see Archiving) with framed records: header (timestamp, flags, custom field source values, payload length, checksum) + payload.
- **Record framing** (per log, in schema): `Binary` (default) or `Text`, selected by `LogIndexSchema.Framing`. Details of `Text`: [25-text-framing.md](25-text-framing.md).
  - `Binary`: compact length-prefixed header.
  - `Text` (human/tool friendly): one line per record: `<timestamp> <length> <crc> [<flags>] type=<id> <field>=<value> ...\t<payload>\n`. With compact JSON payloads (no raw newlines), segments are readable in any editor and usable with `grep`, `cut -f2 | jq`, etc. Readers still use index offsets + length, so payload newlines don't break parsing; tool-friendliness just requires single-line payloads.
  - Only the segment records depend on the framing; all other files are the same. Compressed segments remain readable via `gzip -dc`.
  - **Header mode** (per log, in schema): `Full` (default; time, flags, type id, field values, Hash/Handle sources, length, checksum; compact layout with schema-sized values and varint lengths), `FullReadable` (same content, fixed-width layout for inspection), `Minimal` (length + checksum only), `None` (payload only; with `Text` framing + single-line JSON the segment is plain NDJSON). Record checksums are CRC-32C (hardware-accelerated on net8+). Details: [07-crc-and-full-header.md](07-crc-and-full-header.md).
    - What the header provides and the fallback without it: index rebuild (→ only via field extractors `Func<T, value>` on the payload, write time lost); `Hash` match verification and overflow-handle verification (→ extractor, otherwise not allowed); corruption detection (→ lost with `None`); tail recovery after crash (→ `Minimal` keeps it; `None` only with newline-delimited text framing).
    - Schema validation rejects combinations that can't work (e.g. `Hash` field + `None` without extractor).
- **Codec**: `ILogEntryCodec<T>` turns T into a payload and back. Built-in codecs: `JsonObjectCodec<T>`, `TextCodec`, `BytesCodec`.
- **Index**: one sidecar file per segment (`.idx`), one **fixed-size record per entry**, written in batches together with the segment.
  - **Index schema** (`LogIndexSchema`, defined at log creation, stored in each `.idx` header with version + checksum; may only change at rollover, readers handle per-segment schema). Record size and field offsets are computed once from the schema; no padding by default.
    - Time: 4-byte offset to a reference time in the header, configurable resolution, **default 100 µs** (range 2^32 × 100 µs ≈ 4.97 days; 1 ms ≈ 49 days, 1 s ≈ 136 years). `MaxSegmentAge` is validated against the range (default cap ≈ 4.5 days, i.e. range minus safety margin); the range itself remains a hard rotation trigger as a safety net.
    - Position: 4-byte start offset → entry start must be < 4 GiB. Config validation keeps the soft limit safe: `MaxSegmentSize + MaxEntrySize ≤ 4 GiB` (defaults e.g. 3.5 GiB soft max, 256 MiB max entry). Hard check before each append as safety net: rotate first if the start would overflow. Optional 8-byte mode for huge entries/segments. Length is not stored: derived from next record's offset (last record: segment end).
    - Flags: bit field, 1 bit per predefined flag; bit 0 reserved = deleted. Width 1/2/4/8 bytes chosen from flag count.
    - Predefined tags: as bits (filter by mask).
    - **Custom fields**: N fields defined in the schema, each 1–8 bytes, with a kind:
      - `Raw`: caller-supplied value (id, enum, counter). Exact; supports equality, set and range filters.
      - `Hash`: hash of a caller value. Matches verified against the full value in the segment record header (false positives only cost a read).
      - `Handle`: value interned via a built-in **lookup table** (value ↔ handle). Exact, no verification needed.
    - **Lookup tables** (built-in, **strictly per log**, stored in the log's folder): append-only file of `handle → value`; in-memory dictionary for value → handle on write. Queries can filter the table first (e.g. path prefix/pattern) to get a handle set, then scan the index with set membership. Handle size limits table capacity (1 B = 254, 2 B = 65 534, ...; 0 = empty, all-ones = overflow). When full, new values get a reserved **overflow handle**; matches on it are verified against the full value in the segment record header. Table entry must be flushed before any index record referencing it (crash consistency). Handles are never reused; no table compaction in v1. Details: [11-handle-fields.md](11-handle-fields.md).
  - Entry N lives at `HeaderSize + N * RecordSize` → O(1) access by sequence number, in-place flag updates.
  - Index timestamp = write time, forced monotonic per log (`max(last, now)`) → binary search works directly on the index file. Caller-supplied timestamps (event time) are stored as custom fields (e.g. 8 bytes): `Ascending` (order enforced, binary searched) or `Raw` (range scan, zone maps).
  - Filters = sequential scan of fixed records within the timestamp range (cache friendly). Secondary inverted lists only if benchmarks demand it.
  - Rebuilt from the segment if missing or corrupt (requires the segment record header to carry timestamp, flags, custom field source values).

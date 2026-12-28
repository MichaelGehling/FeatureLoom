# LogStorage: `Text` record framing

Sub-plan of [log-storage.md](../log-storage.md), step 1. Status: done.

Goal: segment files that can be read with an editor, `grep`, `tail` or `jq`, for debugging and for logs where size and speed matter less. Everything else (queries, recovery, index rebuild, deletes, compression, retention, key state) works as with `Binary`.

## Layout

One record is one line (as long as the payload contains no newline):

```
Full, FullReadable:  <timestamp> <length> <crc> [<flags>] type=<id> <field>=<value> ...<TAB><payload>\n
Minimal:             <length> <crc> <payload>\n
None:                <payload>\n
```

```
2024-01-01T00:00:00.0000000Z 60 bb76949c [error] type=7 level=5 path="/a/b" user="Jörg"	{"msg":"hi"}
```

## Decisions

- **Timestamp first** (UTC, 28 characters, full tick precision), so lines sort by time and log viewers recognize them. The old draft had this order, too.
- **One length** (decimal, no padding): number of bytes between the space after the CRC and the final newline. The metadata needs no own length: tabs are escaped in it, so the first tab ends it. Together with the fixed-size timestamp, the record length is known from the first 49 bytes.
- **CRC-32C as 8 hex digits**: `Full` over timestamp and content, `Minimal` over the payload.
- **Names from the schema**: flags as `[error|audit]`, fields as `name=value`. The reader compares them with the expected bytes instead of parsing them. Reserved flags are written as `*deleted` / `*dropped`, bits without a name as `*bit<n>`; special characters in names as `\u00XX`.
- **`Hash` / `Handle` sources as JSON strings** (`"`, `\` and control characters escaped).
- **`Full` and `FullReadable` are the same** in this framing.
- **Cleared records** (secure delete, compaction) are overwritten with spaces instead of zeros, and the length and the final newline stay. The file remains a text file.
- **Payloads are written unchanged.** Readers use the index and the length, so newlines and binary data in payloads work, but the file is then not line-based or not readable anymore. The default JSON codec writes no newlines.
- **`None` ends with a newline**: with JSON payloads the segment is NDJSON. In contrast to `Binary`, a torn last record is recognized by the missing newline.
- **Recovery checks the final newline** in all header modes. Zeros behind an intact length (power loss) are therefore removed on open, while `Binary` keeps such a record as unreadable.
- **Dispatch by schema** (`LogRecordFramer`, internal): one check of `LogIndexSchema.Framing` per record; `LogBinaryRecordFraming` stays unchanged. General number, hex and timestamp formatting: `FeatureLoom.Helpers.Utf8Format`.

## Steps

1. ✅ `Utf8Format` with tests (`Utf8FormatTests`).
2. ✅ `LogTextRecordFraming`, `LogRecordFramer`; all call sites use the framer.
3. ✅ Tests: `LogTextFramingTests` (layout, writer / reader, torn tails, compaction, key state), parameter `framing` in the secure delete and index rebuild tests, `Text` as random option of the crash tests (run once with 500 seeds) and in two of the four maintenance crash configurations.
4. ✅ Size and speed compared to `Binary` (below).
5. ✅ Docs: FileFormats.md §6.10, XML docs, skill file, helper README.

## Results

`LogTextFramingBenchmark`, .NET 11, small JSON payload, one flag, one or two fields; time per entry:

| | `Minimal` Binary | `Minimal` Text | `Full` Binary | `Full` Text |
|---|---|---|---|---|
| Record size | 72 B | 77 B | 90 B | 138 B |
| `AppendMany` | 237 ns | 278 ns | 323 ns | 465 ns |
| `QueryAll` | 335 ns | 366 ns | 379 ns | 431 ns |

- No additional allocations in the writer and reader.
- `Binary` compared to the commit before (`2c1b253`), `AppendMany`, `QueryAll` and `QuerySource`: no difference beyond the variation between runs.

## Limits

- Segment data behind the last index record can't be told apart from the last record with `None` (as with `Binary`).
- Segments must not be edited by hand: lengths, positions and checksums would no longer match.

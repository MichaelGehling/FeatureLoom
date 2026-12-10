# LogStorage – CRC speed-up and Full header split

Parent: [log-storage.md](../log-storage.md)

## Goals
1. Speed up record checksums (software CRC-32 was ~0.9 ns/B, the largest framing cost).
2. Split the `Full` record header into a compact variant (same capabilities) and the existing readable fixed-width variant.

## Decisions
- New general helper `FeatureLoom.Helpers.Crc32C` (Castagnoli, `0x82F63B78`). Hardware (`BitOperations.Crc32C`, SSE4.2 / ARM CRC) on .NET 6+ when supported, slicing-by-8 software fallback on netstandard and without hardware support.
- Segment records use CRC-32C. Index file format version 1 → 2, so old files fail with a clear version error. Cold files (`.idx` header, `schema.def`, `types.map`) keep CRC-32 (IEEE): not performance relevant, no format churn.
- `LogHeaderMode` (persisted value in parentheses):
  - `Full` (0, default): compact. `u32 payload length | u32 CRC-32C(meta + payload) | varint meta length | meta | payload`. Meta: `i64 ticks | flags (schema FlagSize) | type id (schema TypeIdSize) | per field: numeric = field size, Hash/Handle = varint length + UTF-8`.
  - `FullReadable` (3): the previous fixed-width layout (`u16` meta length, 8 B flags/values, `u16` type id, `u16` source lengths); easy to inspect with hex viewers or simple external parsers. Sources limited to 64 KiB (compact `Full` has no such limit).
  - Both provide index rebuild data, Hash verification, corruption detection and tail recovery. `LogIndexSchema.HasFullHeader` covers both.
  - Compact `Full` stores numeric field values with the schema field size, i.e. exactly what the index holds.
- New general helper `FeatureLoom.Helpers.VarUInt` (unsigned LEB128) for the compact header.
- `LogBinaryRecordFraming.TryGetRecordLength` (public) parses the length prefix of all modes; used by writer tail recovery.

## Steps
1. `Crc32C` + tests (check value, incremental, bitwise reference over lengths/offsets).
2. `VarUInt` + tests.
3. Framing: compact `Full`, `FullReadable`, shared record-length parsing for writer recovery; schema validation; index version 2.
4. Tests: framing round trip / corruption for all modes, sizes, reader queries per mode, recovery with torn record.
5. Benchmark `HeaderMode` params incl. `FullReadable`; measure.

## Results (net10, x64 with SSE4.2)
- `CrcBenchmark` (short job): 16 B 10.7 → 1.0 ns, 64 B 33.5 → 3.0 ns, 97 B 54 → 5.8 ns, 1 KiB 551 → 89 ns (CRC-32 software → CRC-32C hardware). CRC-32C software fallback ≈ CRC-32.
- Framing (Stopwatch, uncached public path, 64 B payload, benchmark schema): Minimal write 24 / read 12 ns (was ~60 ns write); Full header 26 B, write 73 / read 57 ns; FullReadable header 43 B, write 70 / read 56 ns (was 142 ns write).
- `LogWriterAppendBenchmark` (default job): `AppendMany` Full 428 → 318 ns, Minimal 301 → 251 ns, FullReadable 342 ns.

## Next levers
- Done (follow-up): `LittleEndian` uses unaligned word access (`Unsafe.Read/WriteUnaligned`) on little-endian platforms instead of per-byte loops; reads of odd sizes load 8 bytes and mask when the buffer allows, writes never touch bytes outside the range. `LittleEndianBenchmark` (8 values): write 27.4 → 12.8 ns, read 34.0 → 12.4 ns, fixed-size methods 9.5 → 2.3 ns. `AppendMany` Full 318 → 302 ns, Minimal 251 → 225 ns, FullReadable 342 → 296 ns; `CpuOnly` 223 / 209 / 222 → 207 / 152 / 201 ns.
- CRC-32C over > 1 KiB records could interleave 3 streams; irrelevant for typical record sizes.
- Done (follow-up): Minimal record framing 21 → 10.5 ns (slim `Write`, `Buffer.BlockCopy`, CRC over the source payload); see CPU breakdown in [05-performance.md](05-performance.md).

## Status
- Done: steps 1–5; LogStorage + helper tests pass on net10/net9/net8/net48.

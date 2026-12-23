# Log Storage – Performance and benchmarks

Parent: [log-storage.md](../log-storage.md)

## Performance & allocations
Primary design goal: high throughput, minimal allocations on append and query hot paths (see `optimization` skill).
- Steady-state append: zero allocations per entry beyond what the codec inherently needs (reused write buffers, no per-entry `Task`/closure/LINQ).
- Index records are encoded/decoded via precomputed field offsets on spans (`BinaryPrimitives`); `#if NETSTANDARD2_0` fallbacks only where needed, without degrading newer targets.
- Batched IO: entries and index records are written in batches per flush; index reads in large blocks, scanned in place.
- Query filters compiled once per query into a fixed-record matcher (no per-record virtual dispatch/boxing where avoidable); handle sets as compact structures (bit set / sorted array).
- Lookup table: value → handle lookup without allocation for existing values (`ByteSegment` keys with cached hash; strings decoded via `Utf8StringCache`).
- Codecs write into a reused buffer: `JsonSerializer.Serialize(Stream, T)` into a writer-owned reusable `MemoryStream`; deserialize from `ByteSegment`.
- Async APIs avoid allocation where possible (`ValueTask` on targets that support it; sync fast path when data is buffered).
- Acceptance: BenchmarkDotNet benchmarks with `MemoryDiagnoser` for append, query and multi-log merge; allocations per op tracked and kept stable.

### Append baseline (`LogWriterAppendBenchmark`, 2026-12-05, per entry, Full / Minimal header)
- `AppendMany` 428 / 301 ns, `AppendManyAsync` 481 / 367 ns, `SinkPost` 463 / 395 ns; all ≤ 9 B per entry (amortized batch allocations).
- `AppendAsync` 736 / 600 ns, 179 B per entry: one `Task<LogEntryId>` per entry is inherent to that API; batch APIs avoid it.
- `Append` (sync, single) ~10.7–10.9 µs: dominated by the per-call flush, not CPU.
- CPU without IO (`CpuOnly`) 293 / 222 ns. Remaining 80–135 ns per entry is stream/IO overhead. CPU parts: framing incl. CRC and hashing 169 / 114 ns, JSON encoding ~140 ns, extraction ~45 ns. The part benchmarks don't add up exactly to `CpuOnly`.
- Source encoding cache hit (`AppendManyRepeatedSource`) vs. miss (`AppendMany`): no measurable difference with short sources (5 chars). Kept because the miss path doesn't allocate either and longer sources (e.g. logger names) may benefit; not proven.
- Next levers if needed: faster payload codec (JSON encode), `Full` header cost (+55 ns vs. `Minimal`; benchmark schema has 1 Raw + 1 Hash field). That cost covers the meta block (ticks, flags, type id, field values, source strings), the CRC over it and the hash (only ~6 ns, see below); hashing only happens for fields declared as `Hash`.
- Part measurements (Stopwatch, best of 5, rough, 2026-12-05): FNV-1a hash of 5 chars 5.7 ns; CRC32 64 B 58 ns, 97 B 75 ns; index record write ~35 ns; framing None 9 / Minimal 60 / Full 142 ns (uncached); extraction 11–19 ns; JSON encode ~84 ns.
- Optimization candidates found:
  - Done: software CRC32 (~0.9 ns/B) dominated framing → record checksums switched to hardware CRC-32C (see [07-crc-and-full-header.md](07-crc-and-full-header.md)).
  - Done: the Full meta stored ticks, flags and every numeric field as fixed 8 B → compact `Full` (26 B instead of 43 B in the benchmark schema); the old layout stays available as `FullReadable`.
  - Index record write: per-field generic `LittleEndian.Write` (done: word-based access). Now measured ~8–10 ns incl. validation; `ToTimeOffset` ~1.3 ns. No further lever.

### After CRC-32C + compact `Full` (`LogWriterAppendBenchmark`, default job, per entry, Full / Minimal / FullReadable)
- `AppendMany` 318 / 251 / 342 ns (baseline Full 428, Minimal 301), `AppendManyRepeatedSource` 295 / 240 / 302 ns, `CpuOnly` 223 / 209 / 222 ns; allocations unchanged (≤ 9 B).
- Record header 26 B (`Full`) vs. 43 B (`FullReadable`) in the benchmark schema; total per entry incl. index 105 vs. 122 B.
- With word-based `LittleEndian`: `AppendMany` 302 / 225 / 296 ns, `CpuOnly` 207 / 152 / 201 ns (details in [07-crc-and-full-header.md](07-crc-and-full-header.md)).

### CPU breakdown (`LogWriterCpuBenchmark`, default job, per entry, Full / Minimal)
- The CPU benchmarks moved out of `LogWriterAppendBenchmark` into `LogWriterCpuBenchmark` (no file IO, `GlobalSetup` only). In the old class the per-iteration file setup inflated them: `CpuFraming` measured ~2× the sum of its parts, `CpuExtract` 36 instead of 14 ns. The `Cpu*` numbers above are affected by this.
- `CpuOnly` 161 / 126 ns = JSON encode 80 / 82 + extract 14 / 11 + framing 66 / 32 ns.
- Framing parts: field values incl. hash 7 / 2.5 ns, `ToTimeOffset` 1.3 ns, index record 10 / 7.6 ns, record framing 48 / 21 ns (public uncached path).
- Minimal record framing 21 → 10.5 ns: slim `Write` path (full-header code moved into a separate method), `Buffer.BlockCopy`, CRC over the source payload instead of the just-written copy (falls back to the copy if the payload lies in the target buffer). `CpuOnly` Minimal 126 → 115 ns; in `AppendMany` the gain is within IO noise.
- Remaining: JSON encode (~80 ns) and IO (~100–150 ns) dominate. Full meta (~37 ns over Minimal, uncached): source `GetByteCount` 4 ns + `GetBytes` 7 ns, rest spread over small per-field steps.
- Full run 2026-12-05 (Full / Minimal / FullReadable): `CpuOnly` 164 / 113 / 176 ns, `CpuFraming` 66 / 25 / 64 ns; `AppendMany` 347 / 263 / 323 ns, `AppendManyAsync` 388 / 316 / 387 ns, `SinkPost` 371 / 341 / 433 ns, `AppendAsync` 632 / 560 / 647 ns (179 B). Compared to the baseline, `AppendMany` is down about 13–19 %, `AppendAsync` 7–14 % and `SinkPost` 14–20 %.
- IO-bound benchmarks vary by ~10–15 % between runs: `AppendMany` Full measured 300–347 ns in different runs, and Minimal `AppendMany` vs. `AppendManyRepeatedSource` (identical work) differ by 6 %. Differences between modes below ~30 ns aren't meaningful there; use `LogWriterCpuBenchmark` for CPU comparisons.

### Read path (`LogReaderQueryBenchmark`, 10,000 entries, short job, per returned entry unless noted; Full / Minimal / FullReadable similar)
- Baseline: `QueryAll` ~3.1 µs, `QueryField` (1 in 5 matches) ~3.2 µs, `QuerySource` (Hash + source verification, 1 in 10) ~6.1 µs, `Latest100` 390–434 µs per call (81 KB), `TryRead` 7.7–8.1 µs per call. `QueryInfoAll` 63 ns, `CountAll` 19 ns (index only). JSON decode alone ~165 ns: every matching record cost one segment file read (~2.8 µs per `RandomAccess.Read` on the test machine).
- Done:
  - Payload read-ahead window: on a miss the cursor reads one contiguous block (≤ 64 KB) covering the current record and the following matching records of the loaded index chunk (gaps ≤ 8 KB are read along, limited by the remaining `Limit`). The window covers only indexed (immutable) records, except the segment's last record.
  - Index chunks start at `Limit + 1` records (min 16) and double per load, so "latest N" doesn't read and allocate 64 KB of index.
  - The reader reuses one cursor (index chunk + window buffers) across queries; concurrent queries create their own; buffers > 1 MB are dropped.
  - `TryRead` reads the index record and its successor in one call instead of querying the index length first; the segment list check dropped its separate `Directory.Exists` call.
- After: `QueryAll` 330–345 ns (~9×), `QueryField` 420–470 ns, `QuerySource` ~700 ns, `Latest100` ~78 µs per call (15 KB), `TryRead` ~6.4 µs, `CountAll` 17 ns, `QueryInfoAll` 57 ns.
- Breakdown (`LogReaderCpuBenchmark`, per entry): JSON decode ~170 ns, framing read 17 / 7 / 25 ns (source strings +17 / – / +4 ns), index access ~9 ns. `StreamAll` ~300 ns, so ~100 ns are iterator/async-stream plumbing; `QueryAll` adds ~30–50 ns for the result list (grows on the LOH for large results; streaming avoids it).
- Fixed cost per query was ~50 µs (`Latest1`): `Directory.GetLastWriteTimeUtc` (segment list freshness) alone ~30 µs on the test machine (path-based; handle-based `GetLength` 1.8 µs, small `Read` 2.8 µs).
- Done (decided): segment list refresh without per-query folder check. Writers bump a process-wide per-folder change counter (`LogSegmentListChanges`, normalized full path, case-insensitive) when creating a segment; readers rescan when it changed. Other processes' segments are found by the throttled folder check (`LogReader.SegmentListRefreshInterval`, default 1 s; `Zero` = every query, `InfiniteTimeSpan` = never); missing segments still force a rescan. New entries in existing segments stay immediately visible.
- After: `Latest1` ~9.8 µs (was ~50 µs; rest is segment length + index chunk + payload read), `Latest100` ~38 µs (was ~78 µs), `TryRead` ~5.9 µs.
- Further levers: JSON decode (largest per-entry part, belongs to `JsonDeserializer`), `TryRead` is two file reads (index + segment) and only gets cheaper with index caching.

### Zone maps (`LogReaderZoneMapBenchmark`, 100,000 entries in one segment, Minimal header, per call; see [08-zone-maps.md](08-zone-maps.md))
| Query | Without zone map | Block size 1024 |
|---|---|---|
| `QueryBatch` (clustered field, 1 % match, payloads) | 1,376 µs | 356 µs |
| `CountBatchRange` (range filter, 3 %, index only) | 1,211 µs | 84 µs |
| `QueryRareFlag` (flag in one burst, 0.05 %) | 592 µs | 40 µs |
| `LatestOfOldBatch` (reverse, limit 1) | 1,107 µs | 41 µs |
| `CountSpreadField` (uniform field, no block skippable) | 1,356 µs | 1,345 µs |
- No measurable overhead where nothing can be skipped (`CountSpreadField`; a first run showing +20 % was noise). `LogReaderQueryBenchmark` (uniform data, zone maps on by default) unchanged: `Latest1` 9.4–10.3 µs, `Latest100` 35–37 µs, `TryRead` 5.6 µs. Write path unchanged: `AppendMany` 337 / 258 / 328 ns (Full / Minimal / FullReadable).

### Monotonic fields (`LogReaderZoneMapBenchmark`, `BatchKind` = `Raw` / `Ascending`, same data, per call)
| Query | Raw, no zone map | Ascending, no zone map | Raw, zone map 1024 | Ascending, zone map 1024 |
|---|---|---|---|---|
| `QueryBatch` | 1,363 µs | 370 µs | 311 µs | 315 µs |
| `CountBatchRange` | 1,085 µs | 136 µs | 71 µs | 71 µs |
| `LatestOfOldBatch` | 1,115 µs | 100 µs | 33 µs | 34 µs |
- Binary search needs ~2 × 17 probes, each a positioned file read (~2 µs). A first version probed also with zone maps and was slower than zone map skipping alone (`CountBatchRange` 135 vs. 74 µs, `LatestOfOldBatch` 97 vs. 34 µs), so probes now only cover records without zone map summary, and ranges within one 64 KB index chunk aren't probed at all.

### Segment summaries (`LogReaderSegmentSummaryBenchmark`, 100 segments × 1,000 entries, Minimal header, zone map block 64, per call; see [09-segment-summaries.md](09-segment-summaries.md))
| Query | Without `segments.sum` | With `segments.sum` |
|---|---|---|
| `CountBatch` (clustered field, 1 segment matches, index only) | 257 µs / 30 KB | 29 µs / 1.3 KB |
| `QueryBatch` (same, 1,000 payloads) | 484 µs | 251 µs |
| `CountTimeRange` (100 ms inside an old segment) | 1,291 µs | 64 µs |
| `LatestOfOldBatch` (reverse, limit 1) | 243 µs | 22 µs |
| `ColdCountBatch` (new reader + registry per call) | 148.7 ms / 1.4 MB | 4.4 ms / 633 KB |
- Without summaries a warm reader still checks every segment (cached handles + zone maps, ~2.5 µs/segment); a cold reader has to open all of them (~1.4 ms/segment: four file opens of ~0.16 ms each, header parse, zone map load, time binary search).
- Cold remainder (probe, net10): ~0.6 ms / 463 KB is the `LogPayloadTypeRegistry` with the default `JsonLogEntryCodec` (one `JsonSerializer` + one `JsonDeserializer` per payload type, LOH buffers); the rest is opening the matching and the active segment.
- Cold-open levers done: `SegmentHandle.TryOpen` opens the index file once (header read through the read handle, 1 KB first read, second read only for larger headers); `JsonLogEntryCodec` creates serializer / deserializer lazily (settings are compiled on first use, not in the constructor). `ColdCountBatch` (net10, short job) before -> after: Summaries=False 140.5 ms / 1,353 KB -> 106.1 ms / 557 KB; Summaries=True 4.03 ms / 619 KB -> 3.23 ms / 158 KB.

### Time / monotonic field search (uncompressed index, net11, short job, A/B with the interpolation phase disabled)
Searches (`SegmentHandle.TrySearch`) compare integer keys (time offset threshold computed once), probe the last record of the range first (a bound beyond the segment costs one read), then read one 4 KB window around the position interpolated from the keys at both ends (two misses → bisection), and finish any range of ≤ 4 KB with one read searched in memory.

| Query | Bisection + 4 KB tail | + end probe and interpolation |
|---|---|---|
| `LogReaderIndexCompressionBenchmark.CountTimeWindow` (1M entries, 1000-entry window) | 110 µs | 42 µs |
| `LogReaderIndexCompressionBenchmark.Latest100` (reverse, `To` = last time) | 65 µs | 28 µs |
| `LogReaderSegmentSummaryBenchmark.CountTimeRange`, without `segments.sum` | 439 µs | 189 µs |
- Before the 4 KB tail read (plain bisection): `CountTimeWindow` ~147 µs. With `segments.sum`, `CountTimeRange` stays 22 µs (segments are skipped before any search). Compressed indexes skip the interpolation phase (probes are copies from a decoded block).

### Buffer / pooling tool choice (FeatureLoom first)
If a needed helper is missing (e.g. pooled `MemoryStream`, bit set, span-based binary field reader/writer, large-buffer pool), build it as a **general reusable helper** in the fitting FeatureLoom namespace (`FeatureLoom.Helpers`, `FeatureLoom.Collections`, `FeatureLoom.Extensions`), with its own XML docs and tests; not as storage-internal code.
| Need | Tool | Why |
|---|---|---|
| Writer batch buffer (entries + index records until flush) | Writer-owned reusable `byte[]` (grow on demand) | Single long-lived owner; no pool needed. |
| Small transient slices (record header encoding, filter scratch) | `SlicedBuffer<byte>` (`Shared` per thread) | LIFO bump allocation, no per-slice alloc; slices must not be held long (pin whole buffer). |
| Reusable objects (query contexts, `LogBatch<T>`, matchers, `MemoryStream`s) | `Pool<T>` per log/reader; `SharedPool<T>` for cross-thread reuse | Existing, low contention; avoid `ArrayPool`-style ad hoc reuse. |
| Rarely used members (overflow verification sets, optional schema parts, per-handle caches) | `LazyValue<T>`, `LazyList<T>`, `LazyDictionary<K,V>` | No allocation when feature is unused. |
| Payload / value views | `ByteSegment` (`TextSegment` for text codec) | Non-allocating views with optional cached hash. |
| Large transient read buffers (index block reads, decompression) | `ArrayPool<byte>.Shared` | Only gap not covered by FeatureLoom tools (large, non-LIFO, cross-call); re-evaluate during implementation. |
| Binary field encode/decode | `BinaryPrimitives` on spans | Not yet used in Core (`NumberConversionExtensions` uses `BitConverter`); verify availability on netstandard2.0 via existing `System.Memory` reference. |

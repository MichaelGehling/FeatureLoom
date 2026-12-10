# Log Storage – Block-wise segment compression (sub-plan)

Parent: [log-storage.md](../log-storage.md)

## Goal
Compressed (archived) segments stay queryable with cheap random access: a payload read decompresses one block, not the whole segment. Compressed files stay readable with standard tools (`gzip -dc`, 7-Zip). The segment size stays independent of compression (driven by rotation / retention granularity).

## Decisions
- **Scope**: only the segment (`.log`) file of closed segments is compressed. Index (`.idx`), zone map (`.zmp`), `segments.sum`, schema and type map stay uncompressed, so index-only queries, zone maps, segment summaries and in-place delete flags work unchanged. Index compression is a separate idea (see [08-zone-maps.md](08-zone-maps.md)).
- **Blocks (record-aligned)**: the uncompressed `.log` byte stream (including its header) is split into blocks that end at the first record boundary at or after the target size `B` (default 256 KB, configurable); a record larger than `B` becomes one oversized block. Each block is compressed independently and holds only whole records, so a record read decompresses exactly one block (no stitching across blocks), blocks can be decoded and parsed standalone (salvage of damaged files, parallel scans later) and record CRCs are checked directly in the decompressed block. Record boundaries come from the index records (record offsets); the segment file header is part of the first block. Index offsets stay offsets into the uncompressed stream; the reader finds the block by binary search over the cached table (~12 comparisons for 4,000 blocks). Fixed-size blocks were rejected: only ~0.1 % of reads would span two blocks (300 B records, 256 KB blocks), but spanning complicates the reader and large records would span many blocks.
- **Self-contained file**: no sidecar. The block table and a fixed-size footer are embedded at the end of the compressed file in a way the standard tools ignore. Reasons: the table is required for reading (it can't live in optional accelerator files like `.zmp` / `segments.sum`), data and table are swapped atomically together, archive copies stay self-contained.
- **GZip container** (default, `System.IO.Compression`, all targets, no dependency), file `segment.<seq>.log.gz`:
  - Each block is one gzip member (RFC 1952 allows concatenated members; `gzip -dc` / 7-Zip output the original `.log`).
  - Block table: varint pairs (uncompressed size, compressed size) per block (~6 bytes per block, ~24 KB per GB at 256 KB), stored in one or more trailing **empty gzip members** (empty final deflate block, CRC 0, ISIZE 0) whose header `FEXTRA` field carries the data (subfield `'F','T'`; `XLEN` ≤ 65,535 bytes per member, so large tables use several members).
  - Footer: one last empty member with fixed size and subfield `'F','F'`: magic `"FLCB"` u32 | u16 version | u16 codec id | u32 target block size | u32 max block size (buffer size) | i64 uncompressed length | u32 block count | i64 table offset | u32 table length | u32 table CRC-32C | u32 CRC-32C of the footer data. The reader reads the last fixed number of bytes once per handle and checks gzip framing, magic and CRCs.
- **Zstandard container** (optional package `FeatureLoom.LogStorage.Zstd`, e.g. ZstdSharp; Core stays dependency free), file `segment.<seq>.log.zst`: one zstd frame per block, table and footer in skippable frames (valid for `zstd -dc`). Faster decompression; option for a trained dictionary per log later.
- **Codec abstraction**: public `ILogSegmentCompression` (public so optional packages can implement it: file extension, codec id, compress block, decompress block, write table/footer container, read footer). Writer side (maintenance) gets the codec from `LogMaintenancePolicy.Compression` (default GZip) with `CompressionLevel` and `CompressionBlockSize`. Reader side resolves the codec by file extension from a codec registry (GZip built in, Zstd package registers itself).
- **Detection on open**: a reader opens `.log` if present, else a compressed file with a known extension. If both exist (crash between rename and delete), both are complete and equal; the reader prefers `.log`, recovery deletes it once the compressed file's footer validates.
- **Maintenance job**: runs in the background on closed segments matching `CompressAfter` (and later a segment-count trigger, D9); compaction runs first if enabled (`CompactClosedSegments`, also handles secure delete for compressed segments). Writes `.log.gz.tmp`, flushes, validates the footer, renames to `.log.gz`, then deletes `.log`. Readers holding the old `.log` keep reading it (`FileShare.Delete`, Unix unlink semantics). Never blocks appends.
- **Reader**: `SegmentHandle` reads payloads through a data source abstraction: uncompressed (positioned reads as today) or compressed (block table cached with the handle, last decompressed block(s) cached in pooled buffers; read-ahead windows map to blocks). Payload CRC verification is unchanged (on uncompressed record bytes).
- **Readability**: content readability depends on the header mode (`FullReadable` + JSON payloads give readable text after `gzip -dc`), not on the compression.

## Steps
1. ✅ Sub-plan.
2. ⬜ Codec abstraction + GZip container: block writer, table/footer members, footer reader, block decoder (incl. multi-member table, net48).
3. ⬜ Reader: data source abstraction in `SegmentHandle`, block lookup (binary search) and block cache, detection by extension.
4. ⬜ Maintenance: compression job (temp file, validate, rename, delete), recovery of crash states, options (`Compression`, `CompressionLevel`, `CompressionBlockSize`), interplay with compaction and retention.
5. ⬜ Tests: query results equal before/after compression (reference); blocks end at record boundaries, records larger than the target block size (oversized block); every block decodes standalone to whole records; `GZipStream` decompresses the whole file to the original `.log`; corrupt footer/table; crash states (tmp left, both files, missing `.log` with invalid footer); reader holding `.log` during compression; delete flags after compression; all targets.
6. ⬜ Benchmarks: point reads and queries compressed vs. uncompressed, compression throughput, ratio and read latency for block sizes 64 KB / 256 KB / 1 MB.
7. ⬜ Optional package `FeatureLoom.LogStorage.Zstd` (zstd container, codec registration).

## Results

## Open
- Codec registry: static registration vs. reader options.
- Segment-count trigger (`CompressAfterSegmentCount`, D9) in addition to `CompressAfter`.
- Zstd dictionary training per log (better ratio for small blocks).
- Optional uncompressed block cache size per reader (more than the last block).

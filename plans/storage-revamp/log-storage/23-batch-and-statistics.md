# LogStorage: batch queries and statistics

Sub-plan of [log-storage.md](../log-storage.md), step 5. Status: done.

## Batch queries (D10)

- `ReadBatchAsync<T>(query, continuation)` in `ILogReader` / `LogReader`; `query.Limit` is the batch size (default 1000). Returns `LogBatch<T>` with `Entries`, `Continuation` and `HasMore`. The continuation is a plain `LogEntryId`, so it can be persisted.
- Forward: the continuation is the next id to read. The end of the log is taken before the scan, so ranges without matches aren't scanned again, and following the log works with `WaitForEntriesAsync`.
- Reverse: the continuation is an exclusive upper bound. Entries appended after the first batch are never returned.
- `HasMore` can be true although the next batch is empty.
- `MultiLogReader.ReadBatchAsync<T>` returns `MultiLogBatch<T>` with one position per log. Entries read but not used are read again by the next call. An entry appended later with an older timestamp appears in a later batch, so the order is only guaranteed within a batch in that case.
- Unreadable entries don't count towards `Limit` (all query methods). Before, `MessageLogReader` took a batch shortened by an unreadable entry as the end of the log and skipped the entries after it.

## Statistics (`LogReader` only)

- `CountByFieldAsync(fieldIndex, query)`: entries per field value, most frequent first; also serves as distinct-value API.
  - `Raw`, `Ascending`, `Descending`: numeric value from the index.
  - `Handle`: source string via the lookup table; only overflow handles and handles missing in the table read the record header.
  - `Hash`: source string from the record header, so every matching record is read.
  - Segments without the field are skipped. A field that is numeric in some segments and source-based in others throws `InvalidOperationException`.
- `CountByTimeAsync(bucketSize, query)`: entries per time bucket, ascending, without empty buckets. Buckets are aligned to multiples of the size since 0001-01-01 UTC (7-day buckets start on Monday).

## Not done

- No statistics for `MultiLogReader` and no batches of index data only: add when needed.
- The statistics and single-log batches are not benchmarked.

## Benchmark: multi-log merge (`MultiLogReaderBenchmark`)

32,000 small entries (`Minimal` header) in the OS file cache, net11, short job (3 iterations, so differences below about 10 % mean nothing).
Even = round robin; one busy = 90 % of the entries in one log. Time per entry:

| Logs | Distribution | Separate, no merge | `QueryStreamAsync` | `ReadBatchAsync` (1000) |
|---|---|---|---|---|
| 2 | even / one busy | 293 / 288 ns | 367 / 343 ns | 340 / 451 ns |
| 8 | even / one busy | 283 / 301 ns | 419 / 393 ns | 528 / 728 ns |
| 32 | even / one busy | 303 / 337 ns | 553 / 490 ns | 1,487 / 1,510 ns |

Newest 100 entries per call: `QueryAsync` 61 / 139 / 454 µs and `ReadBatchAsync` 66 / 143 / 585 µs with 2 / 8 / 32 logs (even), so about 14 µs per log.

- The merge itself costs 55 to 250 ns per entry; the linear selection is fine for these numbers of logs.
- `ReadBatchAsync` pays the start of a scan per log and batch. With many logs, larger batches help.
- Tried and reverted: 16 extra entries in the first chunk of each log and doubled chunks for each further read. 24 % faster with 32 even logs, but within noise
  or slower with 2 and 8 logs, 18 % slower for the newest 100 of 8 logs, and up to 47 % more allocations. One lazy scan per log wouldn't avoid the start
  of the scans either (estimated gain at most 30 % with 32 logs), so it isn't worth a second read path.

## Tests

`LogReaderBatchTests`, `LogReaderAggregationTests`, `MessageLogStorageTests.Reader_UnreadableEntryInAFullBatch_DoesNotSkipTheFollowingEntries`; the randomized `LogCrashRecoveryTests` also compare batches and counts with the expected entries.

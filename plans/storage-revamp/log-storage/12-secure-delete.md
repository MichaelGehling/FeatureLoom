# Sub-plan: Secure delete zeroing

Parent: [log-storage.md](../log-storage.md)

Goal: with `LogMaintenancePolicy.SecureDelete`, deleting an entry overwrites its segment record bytes with zeros in place (uncompressed segments). Compressed segments are later handled by compaction ([10-compression.md](10-compression.md)).

## Design (decided)
- **Per segment setting**: the index header bit (`LogIndexFileHeader.SecureDelete`) decides, not the option alone. Once set, it stays set (deletes in such a segment always zero, even if the option is later disabled).
- **What is zeroed**: everything of the segment record except the length information, so record lengths stay parseable (tail recovery, `TryGetRecordLength`):
  - `None`: the whole record.
  - `Minimal`: CRC and payload (payload length kept).
  - `Full` / `FullReadable`: CRC, meta and payload (payload length and meta length kept).
  - The CRC is zeroed too: for small payloads it could leak the content (brute force).
  - Not zeroed: the index record (time, flags, type id, field values, hashes, handles). Time and `Ascending` / `Descending` values must stay ordered for binary search. Handle table entries are shared by all entries and stay.
- **Readers**: a deleted entry of a secure-delete segment is never decoded (`IndexCursor.TryReadRecord` returns false), so queries that include deleted entries (`ExcludedFlags = 0`) skip it instead of decoding zeros. Index-only counts still include it.
- **Crash safety via a pending-zeroing journal** (`zeroing.jnl`, u64 entry ids) instead of scanning all deleted entries on open:
  1. Append the entry id to the journal (fsync with `FlushToDisk`).
  2. Set the `Deleted` flag, flush the index.
  3. Zero the record, flush the segment.
  4. Delete the journal.
  - On open, the writer re-zeroes every journaled entry that is flagged deleted in a secure-delete segment (idempotent), then deletes the journal. Entries not flagged (crash before step 2) are left alone: the delete didn't happen.
  - Torn or foreign journal content is harmless: only entries that are deleted in a secure-delete segment are zeroed, and those must be zero anyway.
- **Enabling for an existing closed segment**: the first delete in a closed segment without the header bit while the option is on zeroes all already deleted entries of the segment, flushes, then sets the header bit. A crash in between leaves the bit unset; the next delete repeats the upgrade.
- **Active segment**: its header always matches the option (a mismatch on open starts a new segment, unchanged).

## Steps
1. ✅ Sub-plan.
2. ✅ `LogBinaryRecordFraming`: internal prefix size helper.
3. ✅ `LogWriter.SecureDelete.cs`: zeroing, journal, closed segment upgrade, replay on open; `TryDelete` uses it.
4. ✅ `LogReader`: skip deleted entries of secure-delete segments when reading records.
5. ✅ Docs: `FileFormats.md`, `LogReservedFlags.Deleted`, `LogMaintenancePolicy.SecureDelete`, writer remarks.
6. ✅ Tests: `LogSecureDeleteTests` (all header modes, active and closed segments, recovery after the length prefix, journal replay, closed segment upgrade, non-secure unchanged, include-deleted queries).
7. ✅ Batch delete `LogWriter.TryDeleteManyAsync` (secure or not): one pass per segment, single deletes use the same code. Active segment first, then closed segments one by one with the locks released in between, then retired values. Not atomic across segments.
8. ✅ Fixed: a delete that failed after setting its flags leaves its journal, but the next successful delete removed it, so the record was never zeroed. Now the journal is kept until the next open. The replay works per segment and still zeroes records in intact blocks if another block is damaged.

## Results
- 15 tests in `LogSecureDeleteTests`. Mutation check: 12 of 12 mutations caught (reader skip, kept length bytes, CRC zeroing, journal replay and its guards for active and closed segments, closed segment upgrade incl. its last record, zeroing in active and closed segments).
- Delete cost (net11, three repetitions, 100 of 20,000 entries of one closed segment, single calls / one batch): not secure 0.9 to 1.1 s / 2 to 3 ms, secure 1.1 s / 5 ms, secure and compressed 2.4 s / 26 to 41 ms.
- Tests for the batch delete and the journal: `LogDeleteManyTests`; `LogCrashRecoveryTests` deletes in batches as well.

## Limitations
- Readers that cached a closed segment's header before its upgrade still see the old setting; in `None` mode they could decode zeros when deleted entries are explicitly included. Only relevant for queries with `ExcludedFlags` not containing `Deleted`.
- Deleted entries of closed segments that were deleted before the option was enabled are only zeroed when another entry of the same segment is deleted (no background pass yet; later maintenance/compaction).
- Backups and archives are not reached.

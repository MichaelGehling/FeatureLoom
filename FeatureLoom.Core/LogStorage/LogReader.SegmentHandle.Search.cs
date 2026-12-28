using System;

namespace FeatureLoom.LogStorage;

// Binary searches in the index of a segment.
public sealed partial class LogReader
{
    private sealed partial class SegmentHandle
    {
        /// <summary>
        /// Binary searches the first entry with timestamp &gt;= <paramref name="time"/> (or <paramref name="count"/> if none).
        /// Relies on non-decreasing timestamps within a segment, which the writer guarantees.
        /// </summary>
        public bool TryFindFirstAtOrAfter(DateTime time, uint count, byte[] probeBuffer, out uint index)
        {
            index = 0;
            if (time <= header.BaseTime) return true;
            // FromTimeOffset(o) < time  <=>  o * resolution < delta  <=>  o < ceil(delta / resolution).
            long delta = time.Ticks - header.BaseTime.Ticks;
            ulong threshold = (ulong)((delta - 1) / header.Schema.TimeResolution.Ticks + 1);
            return TrySearch(0, count, -1, false, threshold, probeBuffer, out index);
        }

        /// <summary>
        /// Binary searches the first entry in [<paramref name="lo"/>, <paramref name="hi"/>) whose field value is &gt;= <paramref name="threshold"/>
        /// (&lt;= for <paramref name="descending"/> fields), or <paramref name="hi"/> if none. Relies on the order the writer enforces
        /// for <see cref="LogFieldKind.Ascending"/> / <see cref="LogFieldKind.Descending"/> fields.
        /// </summary>
        public bool TryFindFirstField(int fieldIndex, ulong threshold, bool descending, uint lo, uint hi, byte[] probeBuffer, out uint index) =>
            TrySearch(lo, hi, fieldIndex, descending, descending ? ~threshold : threshold, probeBuffer, out index);

        /// <summary>
        /// Size of the probe buffer binary searches should get: once the remaining range fits into it (at most <see cref="SearchTailBytes"/>),
        /// it is read at once and searched in memory.
        /// </summary>
        public int SearchBufferSize => Math.Max(header.Schema.RecordSize, SearchTailBytes);

        // A positioned read of a few KB costs about as much as one of a single record, so the last ~8 probes of a search are replaced by one read.
        internal const int SearchTailBytes = 4 * 1024;

        // Ascending search key of a record: the time offset (fieldIndex < 0), the field value, or its complement for descending fields.
        private ulong ReadSearchKey(byte[] records, int offset, int fieldIndex, bool descending)
        {
            if (fieldIndex < 0) return LogIndexRecordCodec.ReadTimeOffset(records, offset);
            ulong value = LogIndexRecordCodec.ReadField(header.Schema, records, offset, fieldIndex);
            return descending ? ~value : value;
        }

        // Finds the first record in [lo, hi) whose search key is >= threshold (hi if none).
        private bool TrySearch(uint lo, uint hi, int fieldIndex, bool descending, ulong threshold, byte[] probeBuffer, out uint index)
        {
            index = lo;
            if (lo >= hi) return true;
            int recordSize = header.Schema.RecordSize;
            NarrowToBlock(ref lo, ref hi, fieldIndex, descending, threshold);
            uint window = (uint)Math.Max(1, Math.Min(probeBuffer.Length, SearchTailBytes) / recordSize);
            // Compressed index probes are copies from a decoded block; only file reads are worth saving.
            if (compressedIndex == null && hi - lo > window && !TryInterpolate(ref lo, ref hi, fieldIndex, descending, threshold, probeBuffer, window)) return false;
            while (hi - lo > window)
            {
                uint mid = lo + (hi - lo) / 2;
                if (!ReadIndex(headerSize + (long)mid * recordSize, probeBuffer, recordSize)) return false;
                if (ReadSearchKey(probeBuffer, 0, fieldIndex, descending) < threshold) lo = mid + 1;
                else hi = mid;
            }
            if (lo < hi)
            {
                if (!ReadIndex(headerSize + (long)lo * recordSize, probeBuffer, (int)(hi - lo) * recordSize)) return false;
                lo += (uint)FindFirstInBuffer(probeBuffer, 0, (int)(hi - lo), fieldIndex, descending, threshold);
            }
            index = lo;
            return true;
        }

        // First record in [a, z) of the buffer whose key is >= threshold (z if none).
        private int FindFirstInBuffer(byte[] records, int a, int z, int fieldIndex, bool descending, ulong threshold)
        {
            int recordSize = header.Schema.RecordSize;
            while (a < z)
            {
                int mid = a + (z - a) / 2;
                if (ReadSearchKey(records, mid * recordSize, fieldIndex, descending) < threshold) a = mid + 1;
                else z = mid;
            }
            return a;
        }

        /// <summary>
        /// Narrows [<paramref name="lo"/>, <paramref name="hi"/>) of an uncompressed index with few reads (sets lo = hi when the result is found).
        /// The last record is probed first, so a bound beyond the range (e.g. the end of a time window after the segment) costs one read.
        /// Then a window of records is read around the position interpolated from the keys at both ends: log keys (time, sequence numbers)
        /// usually grow about linearly, so the window mostly contains the result. After two misses (skewed keys), bisection takes over.
        /// </summary>
        private bool TryInterpolate(ref uint lo, ref uint hi, int fieldIndex, bool descending, ulong threshold, byte[] buffer, uint window)
        {
            int recordSize = header.Schema.RecordSize;
            if (!ReadIndex(headerSize + (long)(hi - 1) * recordSize, buffer, recordSize)) return false;
            ulong keyHi = ReadSearchKey(buffer, 0, fieldIndex, descending);
            if (keyHi < threshold)
            {
                lo = hi;
                return true;
            }
            hi--;
            if (!ReadIndex(headerSize + (long)lo * recordSize, buffer, recordSize)) return false;
            ulong keyLo = ReadSearchKey(buffer, 0, fieldIndex, descending);
            if (keyLo >= threshold)
            {
                hi = lo;
                return true;
            }
            lo++;
            // Invariant: the key of record lo - 1 (keyLo) is below the threshold, the key of record hi (keyHi) is not; the result lies in [lo, hi].
            for (int attempt = 0; attempt < 2 && hi - lo > window; attempt++)
            {
                double fraction = (double)(threshold - keyLo) / (keyHi - keyLo);
                long estimate = lo - 1L + (long)Math.Ceiling(fraction * (hi - lo + 1L));
                uint start = (uint)Math.Max(lo, Math.Min(estimate - window / 2, (long)hi - window));
                if (!ReadIndex(headerSize + (long)start * recordSize, buffer, (int)window * recordSize)) return false;
                ulong first = ReadSearchKey(buffer, 0, fieldIndex, descending);
                if (first >= threshold)
                {
                    hi = start;
                    keyHi = first;
                    continue;
                }
                ulong last = ReadSearchKey(buffer, (int)(window - 1) * recordSize, fieldIndex, descending);
                if (last < threshold)
                {
                    lo = start + window;
                    keyLo = last;
                    continue;
                }
                // first < threshold <= last: the result is in the window, after its first record.
                lo = hi = start + (uint)FindFirstInBuffer(buffer, 1, (int)window - 1, fieldIndex, descending, threshold);
                return true;
            }
            return true;
        }

        // Binary searches of a compressed index first narrow [lo, hi) to one block by the block keys (the blocks' first records), so only that block is decoded.
        // The search keys are ascending (see ReadSearchKey); the result lies in (start(b), start(b + 1)] for the last block b whose key is below the threshold.
        private void NarrowToBlock(ref uint lo, ref uint hi, int fieldIndex, bool descending, ulong threshold)
        {
            if (compressedIndex == null || lo >= hi) return;
            var keys = compressedIndex.Keys;
            int recordSize = header.Schema.RecordSize;
            int bLo = compressedIndex.GetBlock(lo), bHi = compressedIndex.GetBlock(hi - 1);
            if (bLo == bHi) return;
            // First block in (bLo, bHi] whose key is not below the threshold.
            int a = bLo + 1, z = bHi + 1;
            while (a < z)
            {
                int mid = a + (z - a) / 2;
                if (ReadSearchKey(keys, mid * recordSize, fieldIndex, descending) < threshold) a = mid + 1;
                else z = mid;
            }
            int block = a - 1;
            lo = (uint)Math.Max(lo, compressedIndex.GetBlockStart(block));
            hi = (uint)Math.Min(hi, compressedIndex.GetBlockStart(block + 1));
        }
    }
}

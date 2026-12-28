using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Threading;

namespace FeatureLoom.LogStorage;

// Loading of the zone map of a segment.
public sealed partial class LogReader
{
    /// <summary>
    /// Zone map entries of a segment loaded so far. Immutable view: entries [0, EntryCount) of <see cref="Data"/> are never changed,
    /// so it can be used without locks while later loads publish new snapshots.
    /// </summary>
    private sealed class ZoneMapSnapshot
    {
        public ZoneMapSnapshot(LogZoneMapLayout layout, int blockSize, byte[] data, int entryCount, long coveredRecords, bool complete)
        {
            Layout = layout;
            BlockSize = blockSize;
            Data = data;
            EntryCount = entryCount;
            CoveredRecords = coveredRecords;
            Complete = complete;
        }

        public LogZoneMapLayout Layout { get; }
        public int BlockSize { get; }
        public byte[] Data { get; }
        public int EntryCount { get; }
        /// <summary>Index records [0, CoveredRecords) are summarized; entry i covers [i * BlockSize, (i + 1) * BlockSize).</summary>
        public long CoveredRecords { get; }
        /// <summary>The final (partial) block of a closed segment is loaded; no further entries follow.</summary>
        public bool Complete { get; }
    }

    private sealed partial class SegmentHandle
    {
        private readonly MicroLock zoneMapLock = new MicroLock();
        private readonly string zoneMapPath;
        // Only used under zoneMapLock (and by the final close).
        private LogReadFile zoneMapFile;
        private ZoneMapSnapshot zoneMap;
        private uint zoneMapAttemptCount = uint.MaxValue;
        private bool zoneMapIgnored;

        /// <summary>
        /// Returns the zone map entries loaded so far (null if there is no usable zone map), loading new entries first if the
        /// index has grown by a block since the last attempt. <paramref name="mayBeActive"/> is false for segments known to be closed,
        /// whose final partial block is summarized too. Load attempts are only repeated when <paramref name="count"/> changes.
        /// </summary>
        public ZoneMapSnapshot GetZoneMap(uint count, bool mayBeActive)
        {
            var snapshot = Volatile.Read(ref zoneMap);
            if (!NeedsZoneMapLoad(snapshot, count, mayBeActive)) return snapshot;
            using (zoneMapLock.Lock())
            {
                snapshot = zoneMap;
                if (!NeedsZoneMapLoad(snapshot, count, mayBeActive)) return snapshot;
                zoneMapAttemptCount = count;
                try
                {
                    if (snapshot == null)
                    {
                        if (!TryOpenZoneMap()) return null;
                        var headerBytes = new byte[LogZoneMap.HeaderSize];
                        // A shorter file is still being created; retry later.
                        if (zoneMapFile.ReadAtMost(0, headerBytes, 0, headerBytes.Length) < headerBytes.Length) return null;
                        if (!LogZoneMap.TryParseHeader(headerBytes, headerBytes.Length, header, out int blockSize))
                        {
                            zoneMapIgnored = true;
                            CloseZoneMapFile();
                            return null;
                        }
                        snapshot = new ZoneMapSnapshot(new LogZoneMapLayout(header.Schema), blockSize, Array.Empty<byte>(), 0, 0, false);
                    }
                    snapshot = LoadZoneMapEntries(snapshot);
                }
                catch (IOException)
                {
                    // Optional accelerator: keep what was loaded so far and retry later.
                }
                Volatile.Write(ref zoneMap, snapshot);
                return snapshot;
            }
        }

        private bool NeedsZoneMapLoad(ZoneMapSnapshot snapshot, uint count, bool mayBeActive)
        {
            if (zoneMapIgnored || count == Volatile.Read(ref zoneMapAttemptCount)) return false;
            if (snapshot == null) return true;
            if (snapshot.Complete) return false;
            long uncovered = (long)count - snapshot.CoveredRecords;
            // The active segment only gets entries for complete blocks.
            return mayBeActive ? uncovered >= snapshot.BlockSize : uncovered > 0;
        }

        // Entries are immutable once written: new ones are appended to the data array (or a grown copy), so older snapshots stay valid.
        private ZoneMapSnapshot LoadZoneMapEntries(ZoneMapSnapshot snapshot)
        {
            int entrySize = snapshot.Layout.EntrySize;
            long offset = LogZoneMap.HeaderSize + (long)snapshot.EntryCount * entrySize;
            long available = (zoneMapFile.GetLength() - offset) / entrySize;
            if (available <= 0) return snapshot;
            // Bounds a corrupt file length; a segment can't have more blocks than records.
            available = Math.Min(available, (uint.MaxValue / snapshot.BlockSize) + 1 - snapshot.EntryCount);
            long required = ((long)snapshot.EntryCount + available) * entrySize;
            if (required > int.MaxValue) return snapshot;
            var data = snapshot.Data;
            if (data.Length < required)
            {
                var grown = new byte[Math.Max(required, Math.Min(int.MaxValue, data.Length * 2L))];
                Buffer.BlockCopy(data, 0, grown, 0, snapshot.EntryCount * entrySize);
                data = grown;
            }
            int dataOffset = snapshot.EntryCount * entrySize;
            int read = zoneMapFile.ReadAtMost(offset, data, dataOffset, (int)(available * entrySize));

            int entryCount = snapshot.EntryCount;
            long covered = snapshot.CoveredRecords;
            bool complete = false;
            // Stops at the first torn (concurrently written) or invalid entry; a torn one is completed by a later load.
            for (int pos = dataOffset; pos + entrySize <= dataOffset + read; pos += entrySize)
            {
                if (!LogZoneMap.IsValidEntry(data, pos, entrySize)) break;
                uint records = LittleEndian.ReadUInt32(data, pos);
                if (records == 0 || records > snapshot.BlockSize) break;
                entryCount++;
                covered += records;
                // Only the final entry of a closed segment summarizes a partial block.
                if (records < snapshot.BlockSize)
                {
                    complete = true;
                    break;
                }
            }
            if (entryCount == snapshot.EntryCount) return snapshot;
            return new ZoneMapSnapshot(snapshot.Layout, snapshot.BlockSize, data, entryCount, covered, complete);
        }

        private bool TryOpenZoneMap()
        {
            if (zoneMapFile != null) return true;
            try
            {
                zoneMapFile = new LogReadFile(zoneMapPath);
                return true;
            }
            catch (FileNotFoundException)
            {
                // Zone maps disabled or a segment written before they existed; retried when the segment grows.
                return false;
            }
        }

        private void CloseZoneMapFile()
        {
            zoneMapFile?.Dispose();
            zoneMapFile = null;
        }
    }
}

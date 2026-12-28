using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;

namespace FeatureLoom.LogStorage;

// Repair of lost or damaged index files from the segment records on open (see LogIndexRebuilder). Always checked, because it is cheap:
// missing index files, the header of the last index, the tail of the active index (Recover, RollForward) and the end of the last closed
// ones (a power loss can hit them, too: a rollover doesn't fsync). Everything else needs a full scan (LogStorageOptions.VerifyIndexes).
public sealed partial class LogWriter
{
    // Records tried per schema if the header of an index and thus the schema of its segment is lost.
    private const int SchemaProbeRecords = 100;

    private enum IndexState { Intact, Suspicious, Unusable }

    /// <summary>
    /// Rebuilds index files before the active segment is opened. Never throws because of damaged or inaccessible segments: they are left as they
    /// are, and opening the active segment fails later if its own index can't be used.
    /// </summary>
    private void RepairIndexes(LogIndexSchema storedSchema)
    {
        var segments = ListSegmentFileSets();
        if (segments.Count == 0) return;
        var suspicious = FindSuspiciousIndexes(segments);
        if (suspicious.Count == 0) return;

        // Rebuilt records may need new handles, so all handles in use must be known: the table is only checked with the active segment.
        int last = segments.FindLastIndex(s => s.IndexFile != null);
        OpenHandleTable(last >= 0 ? segments[last].IndexFile : null);
        bool changed = false;
        // Ascending: a segment continues the times and monotonic values of the previous one.
        foreach (int i in suspicious)
        {
            try
            {
                changed |= TryRepairIndex(segments, i, storedSchema);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                OptLog.WARNING()?.Build($"Rebuilding the index of log segment {segments[i].Sequence} in '{directory}' failed.", e);
            }
        }
        ResetHandleCache();
        if (changed) segmentListChanges.NotifyReplaced();
    }

    /// <summary>List positions of the segments whose index is missing, damaged or has to be verified.</summary>
    private List<int> FindSuspiciousIndexes(List<SegmentFileSet> segments)
    {
        var result = new List<int>();
        int first = segments.FindIndex(s => s.IndexFile != null);
        int last = segments.FindLastIndex(s => s.IndexFile != null);

        // Segments below the oldest index are leftovers of an interrupted retention, which deletes the index file first (see RemoveLeftovers).
        // Without any index file they can't be, because the active segment is never removed.
        bool leftovers = first > 0 && MayHaveLeftovers;
        for (int i = leftovers ? first : 0; i < segments.Count; i++)
        {
            if (segments[i].IndexFile == null && HasLostIndex(segments, i)) result.Add(i);
        }
        if (last < 0) return result;

        if (options.VerifyIndexes || CheckIndexFile(segments[last].IndexFile, true) == IndexState.Suspicious) result.Add(last);
        for (int i = last - 1; i >= 0; i--)
        {
            if (segments[i].IndexFile == null) continue;
            if (options.VerifyIndexes) result.Add(i);
            else if (CheckIndexFile(segments[i].IndexFile, false) == IndexState.Suspicious) result.Add(i);
            else break;
        }
        result.Sort();
        return result;
    }

    // An index file is only published after its segment file was created, so an empty segment file is no lost segment.
    private bool HasLostIndex(List<SegmentFileSet> segments, int position)
    {
        string segmentFile = FindSegmentFile(segments[position]);
        if (segmentFile == null) return false;
        if (File.Exists(segmentFile)) return new FileInfo(segmentFile).Length != 0;
        // The last segment becomes the active one, which can't be compressed.
        for (int i = position + 1; i < segments.Count; i++)
        {
            if (segments[i].IndexFile != null) return true;
            string later = FindSegmentFile(segments[i]);
            if (later != null && File.Exists(later) && new FileInfo(later).Length != 0) return true;
        }
        return false;
    }

    /// <summary>Path of the (uncompressed) segment file; only its compressed file may exist. Null if there is none or if it is ambiguous.</summary>
    private static string FindSegmentFile(SegmentFileSet segment)
    {
        if (segment.IndexFile != null) return Path.ChangeExtension(segment.IndexFile, LogSegmentFiles.SegmentExtension);
        string result = null;
        foreach (var file in segment.Files)
        {
            if (file.EndsWith(AtomicFile.TempExtension, StringComparison.Ordinal)) continue;
            // segment.<sequence>.<start time>.log[.<codec>]
            var parts = Path.GetFileName(file).Split('.');
            if (parts.Length < 4 || "." + parts[3] != LogSegmentFiles.SegmentExtension) continue;
            string segmentFile = Path.Combine(Path.GetDirectoryName(file), string.Join(".", parts, 0, 4));
            if (result != null && result != segmentFile) return null;
            result = segmentFile;
        }
        return result;
    }

    /// <summary>Quick check: the header and, for closed segments, that the last index record matches the last segment record.</summary>
    private static IndexState CheckIndexFile(string indexFile, bool active)
    {
        try
        {
            using (var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (LogIndexFileHeader.IsDamaged(stream)) return IndexState.Suspicious;
            }
            if (active) return IndexState.Intact;

            LogIndexFile index;
            try
            {
                index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (InvalidDataException)
            {
                // Not supported or a damaged block table of a compressed index.
                return HasValidHeader(indexFile) ? IndexState.Suspicious : IndexState.Unusable;
            }
            using (index)
            {
                // A compressed index is only published when it is complete and flushed.
                if (index.IsCompressed || !index.Schema.HasFullHeader) return IndexState.Intact;
                using var segment = OpenClosedSegmentForRead(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension));
                long segmentLength = segment.Length;
                if (index.Count == 0) return segmentLength == 0 ? IndexState.Intact : IndexState.Suspicious;
                return IsLastRecordIntact(index, segment) ? IndexState.Intact : IndexState.Suspicious;
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            return IndexState.Unusable;
        }
    }

    // A power loss can also zero only the end of the last record, so its content is compared with the segment record. False positives are
    // possible (e.g. values clamped to 0), but harmless: the index is verified then and only replaced if it is wrong.
    private static bool IsLastRecordIntact(LogIndexFile index, Stream segment)
    {
        long last = index.Count - 1;
        var record = new byte[index.Schema.RecordSize];
        var rebuilder = new LogIndexRebuilder(index.Schema, segment)
        {
            BaseTime = index.Header.BaseTime,
            TrustExistingTimes = true,
            ReadExisting = (i, buffer) =>
            {
                if (i != last) return false;
                Buffer.BlockCopy(record, 0, buffer, 0, record.Length);
                return true;
            }
        };
        if (last > 0)
        {
            index.ReadRecord(last - 1, record);
            rebuilder.LastOffset = LogIndexRecordCodec.ReadTimeOffset(record, 0);
            SetLastValues(rebuilder, index.Schema, index.Schema, record);
        }
        index.ReadRecord(last, record);
        long position = (long)LogIndexRecordCodec.ReadPosition(index.Schema, record, 0);
        if (position < 0 || position >= segment.Length) return false;
        rebuilder.Run(position, last, null, long.MaxValue, CancellationToken.None);
        return !rebuilder.Changed && rebuilder.Count == index.Count && rebuilder.End == segment.Length;
    }

    private static bool HasValidHeader(string indexFile)
    {
        try
        {
            ReadHeader(indexFile);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static LogIndexFileHeader ReadHeader(string indexFile)
    {
        using var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return LogIndexFileHeader.Read(stream);
    }

    /// <summary>Rebuilds the index of one segment and replaces its index file, unless the existing one is correct. True if it was replaced.</summary>
    private bool TryRepairIndex(List<SegmentFileSet> segments, int position, LogIndexSchema storedSchema)
    {
        uint sequence = segments[position].Sequence;
        string segmentFile = FindSegmentFile(segments[position]);
        string indexFile = Path.ChangeExtension(segmentFile, LogSegmentFiles.IndexExtension);
        bool exists = File.Exists(indexFile);

        LogIndexFileHeader header = null;
        if (exists)
        {
            using (var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (!LogIndexFileHeader.IsDamaged(stream))
                {
                    // Throws if the version or a setting isn't supported: never replace what a newer version wrote.
                    stream.Position = 0;
                    header = LogIndexFileHeader.Read(stream);
                }
            }
        }

        using var segment = OpenClosedSegmentForRead(segmentFile);
        if (segment.Length == 0) return false;
        var segmentSchema = header != null ? header.Schema : FindLostSchema(segments, position, segment, storedSchema);
        if (segmentSchema?.HasFullHeader != true)
        {
            if (header == null) OptLog.WARNING()?.Build($"Log segment {sequence} in '{directory}' has no usable index and it can't be rebuilt from the segment file.");
            return false;
        }

        using var handles = new LogHandleTableCache(Path.Combine(directory, LogHandleTableFile.FileName));
        if (header != null)
        {
            // First without writing: usually nothing is damaged.
            using var current = ExistingIndexRecords.TryOpen(indexFile, segmentSchema, header);
            var check = CreateRebuilder(segments, position, segment, segmentSchema, header, current, handles);
            check.Run(0, 0, null, long.MaxValue, CancellationToken.None);
            if (!check.Changed && current.Records != null) return false;
            if (check.IsIncomplete || check.ReadableRecords + check.ZeroedRecords == 0)
            {
                OptLog.WARNING()?.Build($"The index of log segment {sequence} in '{directory}' is damaged, but it can't be rebuilt completely; it is kept.");
                return false;
            }
        }

        // The existing records are read from the copy, so the original can be replaced meanwhile.
        string damagedFile = null;
        if (exists)
        {
            damagedFile = indexFile + LogSegmentFiles.DamagedExtension;
            File.Copy(indexFile, damagedFile, true);
        }
        using var existing = ExistingIndexRecords.TryOpen(damagedFile, segmentSchema, header);
        var rebuilder = CreateRebuilder(segments, position, segment, segmentSchema, header, existing, handles);
        WriteRebuiltIndex(indexFile, sequence, rebuilder, segmentSchema, header);
        OptLog.WARNING()?.Build($"The index of log segment {sequence} in '{directory}' was {(exists ? "damaged" : "missing")} and has been rebuilt: {rebuilder.Count} entries, {rebuilder.LostRecords} of them unreadable.");
        return true;
    }

    /// <summary>Writes the index with its zone map and summary.</summary>
    private void WriteRebuiltIndex(string indexFile, uint sequence, LogIndexRebuilder rebuilder, LogIndexSchema segmentSchema, LogIndexFileHeader oldHeader)
    {
        var layout = new LogZoneMapLayout(segmentSchema);
        int blockSize = options.ZoneMapBlockSize;
        var blocks = new MemoryStream();
        var block = new LogZoneMapBuilder(layout);
        var summary = new LogZoneMapBuilder(layout);
        var entry = new byte[layout.EntrySize];
        void WriteBlock()
        {
            block.WriteEntry(entry, 0);
            block.Reset();
            summary.AddEntry(entry, 0);
            blocks.Write(entry, 0, entry.Length);
        }
        LogIndexFileHeader CreateHeader(bool secureDelete) =>
            new LogIndexFileHeader(segmentSchema, sequence, rebuilder.BaseTime, secureDelete, oldHeader?.LogId ?? logId);

        AtomicFile.Write(indexFile, output =>
        {
            var header = CreateHeader(false).ToBytes();
            output.Write(header, 0, header.Length);
            rebuilder.Run(0, 0, record =>
            {
                output.Write(record, 0, record.Length);
                if (blockSize == 0) return;
                block.AddRecord(record, 0);
                if (block.Count == blockSize) WriteBlock();
            }, long.MaxValue, CancellationToken.None);
            if (block.Count > 0) WriteBlock();

            // Without the old header: a secure-delete segment has no deleted records with content.
            bool secureDelete = oldHeader?.SecureDelete ?? (!rebuilder.HasUnzeroedDeletes && (rebuilder.ZeroedRecords > 0 || options.Maintenance.SecureDelete));
            header = CreateHeader(secureDelete).ToBytes();
            long length = output.Length;
            output.Position = 0;
            output.Write(header, 0, header.Length);

            // Everything derived from the old index is replaced before the new index becomes visible.
            InvalidateKeyState(sequence);
            var last = CreateHeader(secureDelete).FromTimeOffset(rebuilder.LastOffset);
            WriteRebuiltZoneMap(indexFile, sequence, oldHeader?.LogId ?? logId, layout, blocks, summary, output.Length, rebuilder.BaseTime, last);
            SyncHandleTable();
        });
    }

    private void WriteRebuiltZoneMap(string indexFile, uint sequence, Guid headerLogId, LogZoneMapLayout layout, MemoryStream blocks, LogZoneMapBuilder summary, long indexLength, DateTime firstTime, DateTime lastTime)
    {
        string zoneMapFile = Path.ChangeExtension(indexFile, LogSegmentFiles.ZoneMapExtension);
        if (options.ZoneMapBlockSize == 0)
        {
            File.Delete(zoneMapFile);
            return;
        }
        AtomicFile.Write(zoneMapFile, output =>
        {
            var header = LogZoneMap.CreateHeader(headerLogId, sequence, options.ZoneMapBlockSize, layout.EntrySize);
            output.Write(header, 0, header.Length);
            blocks.WriteTo(output);
        });
        if (!LogSegmentFiles.TryParseStartTime(Path.GetFileName(indexFile), out var startTime)) return;
        var entry = new byte[layout.EntrySize];
        summary.WriteEntry(entry, 0);
        WriteSegmentSummaryEntry(LogSegmentSummaryFile.CreateEntry(sequence, startTime, indexLength, firstTime, lastTime, layout.Schema, entry));
    }

    // Key files refer to entries of older segments and the state refers to the newest ones: both are rebuilt by the maintenance.
    private void InvalidateKeyState(uint sequence)
    {
        foreach (var file in System.IO.Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*" + LogSegmentFiles.KeyFileExtension))
        {
            if (LogSegmentFiles.TryParseSequence(Path.GetFileName(file), out uint keySequence) && keySequence >= sequence) File.Delete(file);
        }
        File.Delete(KeyStatePath + LogCompressedSegment.TempExtension);
        File.Delete(KeyStatePath);
    }

    private LogIndexRebuilder CreateRebuilder(List<SegmentFileSet> segments, int position, Stream segment, LogIndexSchema segmentSchema, LogIndexFileHeader header, ExistingIndexRecords existing, LogHandleTableCache handles)
    {
        var rebuilder = new LogIndexRebuilder(segmentSchema, segment)
        {
            ReadExisting = existing.TryRead,
            ResolveHandle = CreateHandleResolver(segmentSchema, handles)
        };
        var previousTime = DateTime.MinValue;
        for (int i = position - 1; i >= 0; i--)
        {
            if (segments[i].Sequence >= segments[position].Sequence) continue;
            string file = LogSegmentFiles.FindIndexFile(directory, segments[i].Sequence);
            if (file == null || !TryReadLastRecord(file, out var previousHeader, out var record)) continue;
            previousTime = previousHeader.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(record, 0));
            SetLastValues(rebuilder, segmentSchema, previousHeader.Schema, record);
            break;
        }
        SetBaseTime(rebuilder, segmentSchema, header, previousTime);
        return rebuilder;
    }

    /// <summary>
    /// Base time of a segment that is indexed from its first record on. The existing one is only wrong if the header was lost, or if a power
    /// loss reverted it to the creation time (it is rewritten by the first append).
    /// </summary>
    private static void SetBaseTime(LogIndexRebuilder rebuilder, LogIndexSchema segmentSchema, LogIndexFileHeader header, DateTime previousTime)
    {
        bool found = rebuilder.TryFindFirstTime(0, CancellationToken.None, out var firstTime, out long firstIndex);
        // Without any known time (MinValue) only deleted entries are affected; the next append starts a new segment then.
        var baseTime = found && firstTime > previousTime ? firstTime : previousTime;
        if (header != null && (!found || IsHeaderTimeValid()))
        {
            rebuilder.BaseTime = header.BaseTime;
            rebuilder.TrustExistingTimes = true;
        }
        else rebuilder.BaseTime = baseTime;

        bool IsHeaderTimeValid()
        {
            if (IsClose(baseTime) || firstIndex == 0 && IsClose(firstTime)) return true;
            // The header can't be checked if the first record is unreadable or was clamped to the time of a removed segment.
            if (firstIndex == 0 && header.BaseTime < firstTime) return false;
            var record = new byte[segmentSchema.RecordSize];
            return rebuilder.ReadExisting(0, record) && !Array.TrueForAll(record, b => b == 0);
        }
        bool IsClose(DateTime time) => Math.Abs(time.Ticks - header.BaseTime.Ticks) < segmentSchema.TimeResolution.Ticks;
    }

    private static bool TryReadLastRecord(string indexFile, out LogIndexFileHeader header, out byte[] record)
    {
        header = null;
        record = null;
        try
        {
            using var index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (index.Count == 0) return false;
            header = index.Header;
            record = new byte[index.Schema.RecordSize];
            index.ReadRecord(index.Count - 1, record);
            return true;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            return false;
        }
    }

    // Continues the values of monotonic fields, mapped by name and kind like RestoreMonotonicValues.
    private static void SetLastValues(LogIndexRebuilder rebuilder, LogIndexSchema segmentSchema, LogIndexSchema recordSchema, byte[] record)
    {
        for (int i = 0; i < segmentSchema.Fields.Count; i++)
        {
            var field = segmentSchema.Fields[i];
            if (!IsMonotonic(field.Kind)) continue;
            if (!recordSchema.TryGetFieldIndex(field.Name, out int index) || recordSchema.Fields[index].Kind != field.Kind) continue;
            rebuilder.SetLastValue(i, Math.Min(field.MaxValue, LogIndexRecordCodec.ReadField(recordSchema, record, 0, index)));
        }
    }

    // Unknown sources get a new handle: key fields must not get the overflow handle.
    private Func<int, string, ulong?> CreateHandleResolver(LogIndexSchema segmentSchema, LogHandleTableCache handles)
    {
        ResetHandleCache();
        var mapped = new int[segmentSchema.Fields.Count];
        for (int i = 0; i < mapped.Length; i++)
        {
            mapped[i] = schema.TryGetFieldIndex(segmentSchema.Fields[i].Name, out int index) && schema.Fields[index].Kind == LogFieldKind.Handle ? index : -1;
        }
        return (field, source) =>
        {
            ulong max = segmentSchema.Fields[field].MaxValue;
            if (mapped[field] >= 0) return GetHandle(mapped[field], source, max);
            // A field the current schema doesn't have anymore.
            return handles.TryGetHandle(segmentSchema.Fields[field].Name, source, out ulong handle) ? Math.Min(handle, max) : (ulong?)null;
        };
    }

    // The cached handles are limited to the field size of the segment they were stored in.
    private void ResetHandleCache()
    {
        if (lastHandleSources != null) Array.Clear(lastHandleSources, 0, lastHandleSources.Length);
    }

    /// <summary>
    /// Schema of a segment whose index header is lost: the known schema that can read most of its first records. Null if none can.
    /// </summary>
    private LogIndexSchema FindLostSchema(List<SegmentFileSet> segments, int position, Stream segment, LogIndexSchema storedSchema)
    {
        var candidates = new List<LogIndexSchema>();
        void Add(LogIndexSchema candidate)
        {
            if (candidate != null && candidate.HasFullHeader && candidate.Framing == LogRecordFraming.Binary && !candidates.Exists(c => LogIndexSchemaCodec.AreEqual(c, candidate))) candidates.Add(candidate);
        }

        var summaries = new LogSegmentSummaryCache(SummaryFilePath, new LogSchemaCache());
        summaries.Refresh();
        Add(summaries.Get(segments[position].Sequence)?.Layout.Schema);
        // The schema rarely changes, so the neighbors usually have it.
        for (int i = position - 1; i >= 0; i--) if (TryAddSchemaOf(segments[i].Sequence)) break;
        for (int i = position + 1; i < segments.Count; i++) if (TryAddSchemaOf(segments[i].Sequence)) break;
        Add(storedSchema);
        Add(schema);

        bool TryAddSchemaOf(uint sequence)
        {
            string file = LogSegmentFiles.FindIndexFile(directory, sequence);
            if (file == null) return false;
            try
            {
                Add(ReadHeader(file).Schema);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                return false;
            }
        }

        LogIndexSchema best = null;
        long bestCount = 0;
        foreach (var candidate in candidates)
        {
            var probe = new LogIndexRebuilder(candidate, segment);
            probe.Run(0, 0, null, SchemaProbeRecords, CancellationToken.None);
            // Zeroed records only have plausible lengths, so they just decide if there is nothing else (all entries were securely deleted).
            long count = probe.ReadableRecords * (SchemaProbeRecords + 1) + probe.ZeroedRecords;
            if (count <= bestCount) continue;
            best = candidate;
            bestCount = count;
        }
        return best;
    }

    /// <summary>
    /// Completes the index of the active segment with segment records that have no index record (a crash or power loss lost the end of the
    /// index file), and truncates the segment file behind the last complete record. Called by <see cref="OpenActiveSegment"/> after
    /// <see cref="Recover"/>. Returns the number of index records that are unchanged.
    /// </summary>
    private long RollForward()
    {
        long kept = entryCount;
        var segmentSchema = activeHeader.Schema;
        if (segmentSchema.HasFullHeader && segmentStream.Length > 0)
        {
            int recordSize = segmentSchema.RecordSize;
            // The last index record may be partially lost, so it is checked, too.
            byte[] last = null;
            if (kept > 0)
            {
                last = new byte[recordSize];
                ReadIndexRecord(indexStream, indexHeaderSize, recordSize, --kept, last);
            }
            long position = last != null ? (long)LogIndexRecordCodec.ReadPosition(segmentSchema, last, 0) : 0;

            using var handles = new LogHandleTableCache(Path.Combine(directory, LogHandleTableFile.FileName));
            var rebuilder = new LogIndexRebuilder(segmentSchema, segmentStream)
            {
                ReadExisting = (index, buffer) =>
                {
                    if (last == null || index != kept) return false;
                    Buffer.BlockCopy(last, 0, buffer, 0, recordSize);
                    return true;
                },
                ResolveHandle = CreateHandleResolver(segmentSchema, handles)
            };
            if (kept > 0)
            {
                var previous = new byte[recordSize];
                ReadIndexRecord(indexStream, indexHeaderSize, recordSize, kept - 1, previous);
                rebuilder.LastOffset = LogIndexRecordCodec.ReadTimeOffset(previous, 0);
                SetLastValues(rebuilder, segmentSchema, segmentSchema, previous);
                rebuilder.BaseTime = activeHeader.BaseTime;
                rebuilder.TrustExistingTimes = true;
            }
            else
            {
                var previousTime = DateTime.MinValue;
                string previousFile = activeHeader.SegmentSequence > 1 ? LogSegmentFiles.FindIndexFile(directory, activeHeader.SegmentSequence - 1) : null;
                if (previousFile != null && TryReadLastRecord(previousFile, out var previousHeader, out var previous))
                {
                    previousTime = previousHeader.FromTimeOffset(LogIndexRecordCodec.ReadTimeOffset(previous, 0));
                    SetLastValues(rebuilder, segmentSchema, previousHeader.Schema, previous);
                }
                SetBaseTime(rebuilder, segmentSchema, activeHeader, previousTime);
                if (rebuilder.BaseTime != activeHeader.BaseTime) RewriteHeader(rebuilder.BaseTime);
            }

            uint before = entryCount;
            indexStream.Position = indexHeaderSize + kept * recordSize;
            rebuilder.Run(position, kept, record => indexStream.Write(record, 0, record.Length), long.MaxValue, CancellationToken.None);
            // The segment file is only truncated after its records are indexed.
            if (rebuilder.Changed)
            {
                SyncHandleTable();
                indexStream.Flush(true);
            }
            else kept = entryCount;
            entryCount = (uint)rebuilder.Count;
            indexEnd = indexHeaderSize + rebuilder.Count * recordSize;
            segmentEnd = rebuilder.End;
            indexStream.Position = indexEnd;
            ResetHandleCache();
            if (entryCount != before)
                OptLog.WARNING()?.Build($"The end of the index of log segment {activeHeader.SegmentSequence} in '{directory}' was lost; {entryCount - before} entries have been restored from the segment file.");
        }
        if (segmentStream.Length != segmentEnd) segmentStream.SetLength(segmentEnd);
        segmentStream.Position = segmentEnd;
        RestoreLastTimestamp();
        return kept;
    }

    /// <summary>Records of an index file that may be damaged; unreadable ones are treated as missing.</summary>
    private sealed class ExistingIndexRecords : IDisposable
    {
        private const int ChunkRecords = 1024;

        private readonly int recordSize;
        private FileStream stream;
        private long start;
        private long count;
        private byte[] chunk;
        private long chunkStart;
        private int chunkCount;

        private ExistingIndexRecords(int recordSize) => this.recordSize = recordSize;

        /// <summary>The index file, null if it is missing or its header or block table is damaged.</summary>
        public LogIndexFile Records { get; private set; }

        /// <param name="indexFile">Index file to read; null: no records.</param>
        /// <param name="schema">Schema of the segment.</param>
        /// <param name="header">Header of the index file. Null if it is damaged: uncompressed records of the schema are assumed then.</param>
        public static ExistingIndexRecords TryOpen(string indexFile, LogIndexSchema schema, LogIndexFileHeader header)
        {
            var result = new ExistingIndexRecords(schema.RecordSize);
            if (indexFile == null) return result;
            try
            {
                result.Records = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                result.count = result.Records.Count;
                return result;
            }
            catch (InvalidDataException)
            {
                if (header != null) return result;
            }
            result.stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            result.start = new LogIndexFileHeader(schema, 1, DateTime.MinValue, false).ToBytes().Length;
            result.count = Math.Max(0, (result.stream.Length - result.start) / schema.RecordSize);
            return result;
        }

        public bool TryRead(long index, byte[] record)
        {
            if (index >= count) return false;
            if (index < chunkStart || index >= chunkStart + chunkCount)
            {
                chunk ??= new byte[ChunkRecords * recordSize];
                int records = (int)Math.Min(ChunkRecords, count - index);
                if (!TryReadChunk(index, records) && !TryReadChunk(index, 1)) return false;
            }
            Buffer.BlockCopy(chunk, (int)(index - chunkStart) * recordSize, record, 0, recordSize);
            return true;
        }

        private bool TryReadChunk(long first, int records)
        {
            chunkCount = 0;
            try
            {
                if (Records != null) Records.ReadRecords(first, records, chunk);
                else
                {
                    stream.Position = start + first * recordSize;
                    if (!LogFileIO.TryReadExactly(stream, chunk, records * recordSize)) return false;
                }
            }
            catch (InvalidDataException)
            {
                return false;
            }
            chunkStart = first;
            chunkCount = records;
            return true;
        }

        public void Dispose()
        {
            Records?.Dispose();
            stream?.Dispose();
        }
    }
}

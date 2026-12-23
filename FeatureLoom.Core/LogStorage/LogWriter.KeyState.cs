using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

// Key state (see LogKeyStatePolicy): tracking of the keys of the active segment, key files of closed segments, the merged state
// (keys.state) and the retired values (keys.retired). Formats: LogKeyState.cs and FileFormats.md.
public sealed partial class LogWriter
{
    // Null if the key state is disabled.
    private LogKeyConfig keyConfig;
    // Key extraction for the writer's schema; null if it lacks a key field (validated, so only for older segments).
    private LogKeyMapping writerKeyMapping;
    // Keys of the active segment (memory only; written as key file at rollover). Guarded by writeLock.
    private Dictionary<LogKey, LogKeyRange> activeKeys;
    // Covered sequence of keys.state. Guarded by maintenanceLock.
    private uint keyStateCovered;
    // LogKeyStatePolicy.MaxAge in ticks (0 = none).
    private long keyMaxAgeTicks;

    private string KeyStatePath => Path.Combine(directory, LogKeyStateFiles.StateFileName);
    private string RetiredValuesPath => Path.Combine(directory, LogKeyStateFiles.RetiredFileName);

    private void InitKeyState()
    {
        keyConfig = LogKeyConfig.FromPolicy(options.KeyState);
        if (keyConfig == null) return;
        keyConfig.Validate(schema);
        var maxAge = options.KeyState.MaxAge;
        if (maxAge.HasValue && maxAge.Value <= TimeSpan.Zero) throw new ArgumentException($"{nameof(LogKeyStatePolicy)}.{nameof(LogKeyStatePolicy.MaxAge)} must be positive.", "options");
        keyMaxAgeTicks = maxAge?.Ticks ?? 0;
        writerKeyMapping = LogKeyMapping.TryCreate(schema, keyConfig);
        activeKeys = new Dictionary<LogKey, LogKeyRange>();
    }

    /// <summary>
    /// Drops the key of <paramref name="payload"/> from the key state: appends the payload as an entry flagged
    /// <see cref="LogReservedFlags.KeyDropped"/>. Latest-value queries omit the key from the entry's timestamp on, until a newer entry
    /// of the key is appended. Normal and series queries return the entry like any other (see <see cref="LogEntryInfo.IsKeyDropped"/>).
    /// </summary>
    /// <remarks>
    /// Deleting the entry makes the previous value current again. Once retention removed the entry's segment, the key is removed from
    /// the key state files; its handles stay in the lookup table.
    /// </remarks>
    /// <param name="payload">Payload defining the key (all key fields set); stored as the entry's payload.</param>
    /// <returns>Id of the appended entry.</returns>
    /// <exception cref="InvalidOperationException">The log has no key state (<see cref="LogStorageOptions.KeyState"/> not set).</exception>
    /// <exception cref="ArgumentException">The payload has no key.</exception>
    public LogEntryId DropKey<T>(T payload)
    {
        using (writeLock.Lock())
        {
            CheckNotDisposed();
            if (keyConfig == null) throw new InvalidOperationException($"The log has no key state (see {nameof(LogStorageOptions)}.{nameof(LogStorageOptions.KeyState)}).");
            return AppendLocked(payload, true, ResolvePayloadType<T>(), DateTime.UtcNow, LogReservedFlags.KeyDropped);
        }
    }

    /// <summary>Asynchronous variant of <see cref="DropKey{T}(T)"/>.</summary>
    /// <remarks>Waits for queued asynchronous appends first, so the drop entry follows them; cancellation applies to that wait.</remarks>
    public async Task<LogEntryId> DropKeyAsync<T>(T payload, CancellationToken cancellationToken = default)
    {
        await DrainAsync(cancellationToken).ConfiguredAwait();
        cancellationToken.ThrowIfCancellationRequested();
        return DropKey(payload);
    }

    /// <summary>Rebuilds the keys of the active segment from its index (called on open, before a schema change rolls it over).</summary>
    private void RestoreActiveKeys(string indexFile)
    {
        if (keyConfig != null) activeKeys = LogKeyRange.ScanIndexFile(indexFile, keyConfig);
    }

    /// <summary>
    /// Key of the entry being appended; throws before anything is written if a key field got the overflow handle.
    /// Must be called under writeLock after the field values were computed.
    /// </summary>
    private bool TryGetAppendKey(out LogKey key)
    {
        if (writerKeyMapping == null)
        {
            key = default;
            return false;
        }
        return writerKeyMapping.TryGetKey(metadata.TypeId, fieldValues, out key);
    }

    /// <summary>Remembers an appended keyed entry (under writeLock, after it was written).</summary>
    private void TrackAppendedKey(in LogKey key, uint entryIndex, DateTime timestamp)
    {
        // The ticks readers see: the index stores the time offset in the schema's resolution.
        long ticks = activeHeader.FromTimeOffset(activeHeader.ToTimeOffset(timestamp)).Ticks;
        LogKeyRange.Track(activeKeys, key, entryIndex, ticks);
    }

    /// <summary>
    /// Writes the key file of the active segment before it is closed (under writeLock). Best effort and not flushed to disk: a missing or
    /// damaged key file is rebuilt from the index by the next merge, and readers scan the index meanwhile.
    /// </summary>
    private void WriteActiveKeyFile()
    {
        if (keyConfig == null) return;
        var file = new LogKeyFile { LogId = logId, Sequence = activeHeader.SegmentSequence, Config = keyConfig, Entries = activeKeys };
        try
        {
            WriteKeyFile(LogKeyStateFiles.GetKeyFilePath(indexStream.Name), file.ToBytes(), false);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            OptLog.WARNING()?.Build($"Writing the key file of log segment {file.Sequence} in '{directory}' failed; it is rebuilt by the maintenance.", e);
        }
        activeKeys = new Dictionary<LogKey, LogKeyRange>();
    }

    private static void WriteKeyFile(string path, byte[] data, bool toDisk)
    {
        string tempFile = path + LogCompressedSegment.TempExtension;
        try
        {
            using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                output.Write(data, 0, data.Length);
                output.Flush(toDisk);
            }
            if (File.Exists(path)) File.Replace(tempFile, path, null);
            else File.Move(tempFile, path);
        }
        catch
        {
            LogKeyStateFiles.TryDelete(tempFile);
            throw;
        }
    }

    /// <summary>
    /// On open: completes or discards interrupted file replacements, creates <c>keys.state</c> (empty) if it is missing or has another
    /// key configuration (rebuilt by the maintenance), or deletes the state files if the key state is disabled.
    /// </summary>
    private void OpenKeyState()
    {
        string statePath = KeyStatePath;
        string retiredPath = RetiredValuesPath;
        RecoverKeyStateTemp(statePath, data => LogKeyStateFile.TryParse(data) != null);
        RecoverKeyStateTemp(retiredPath, data => LogRetiredValuesFile.TryParse(data) != null);
        foreach (var tempFile in System.IO.Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*" + LogSegmentFiles.KeyFileExtension + LogCompressedSegment.TempExtension))
        {
            LogKeyStateFiles.TryDelete(tempFile);
        }

        if (keyConfig == null)
        {
            // Key files stay: they belong to their segments and are reused if the same configuration is enabled again.
            if (File.Exists(statePath)) File.Delete(statePath);
            if (File.Exists(retiredPath)) File.Delete(retiredPath);
            return;
        }

        var state = LogKeyStateFile.TryParse(LogKeyStateFiles.TryReadShared(statePath));
        if (state != null && state.LogId == logId && keyConfig.Equals(state.Config))
        {
            keyStateCovered = state.Covered;
            if (state.MaxAgeTicks != keyMaxAgeTicks)
            {
                state.MaxAgeTicks = keyMaxAgeTicks;
                LogKeyStateFiles.WriteAtomic(statePath, state.ToBytes());
            }
            return;
        }
        var retired = LogRetiredValuesFile.TryParse(LogKeyStateFiles.TryReadShared(retiredPath));
        if (File.Exists(retiredPath) && (retired == null || retired.LogId != logId || !keyConfig.Equals(retired.Config))) File.Delete(retiredPath);
        LogKeyStateFiles.WriteAtomic(statePath, new LogKeyStateFile { LogId = logId, Config = keyConfig, MaxAgeTicks = keyMaxAgeTicks }.ToBytes());
        keyStateCovered = 0;
    }

    // The temp file is complete (flushed) before the original is touched, so a valid temp file is the newest intended content.
    private static void RecoverKeyStateTemp(string path, Func<byte[], bool> isValid)
    {
        string tempFile = path + LogCompressedSegment.TempExtension;
        if (!File.Exists(tempFile)) return;
        if (isValid(LogKeyStateFiles.TryReadShared(tempFile)) && !isValid(LogKeyStateFiles.TryReadShared(path)))
        {
            if (File.Exists(path)) File.Replace(tempFile, path, null);
            else File.Move(tempFile, path);
        }
        else LogKeyStateFiles.TryDelete(tempFile);
    }

    /// <summary>
    /// Merges the key files of the closed segments above the covered sequence into <c>keys.state</c>, linking each key file to the
    /// previous segment of its keys first. Missing or damaged key files are rebuilt from the index. Returns the number of merged segments.
    /// </summary>
    private int MergeKeyState(uint active, CancellationToken token)
    {
        using (maintenanceLock.Lock())
        {
            if (disposed) throw new OperationCanceledException("The log writer was disposed.");
            var segments = ListSegments();
            uint covered = keyStateCovered;
            if (!segments.Exists(s => s.Sequence > covered && s.Sequence < active)) return 0;

            var state = LogKeyStateFile.TryParse(LogKeyStateFiles.TryReadShared(KeyStatePath));
            if (state == null || state.LogId != logId || !keyConfig.Equals(state.Config)) state = new LogKeyStateFile { LogId = logId, Config = keyConfig };
            state.MaxAgeTicks = keyMaxAgeTicks;
            int merged = 0;
            var keys = new List<LogKey>();
            foreach (var segment in segments)
            {
                uint sequence = segment.Sequence;
                if (sequence <= state.Covered) continue;
                if (sequence >= active) break;
                token.ThrowIfCancellationRequested();

                string keyPath = LogKeyStateFiles.GetKeyFilePath(segment.IndexFile);
                var file = LogKeyFile.TryLoad(keyPath);
                if (file == null || file.Sequence != sequence || file.LogId != logId || !keyConfig.Equals(file.Config))
                {
                    file = new LogKeyFile { LogId = logId, Sequence = sequence, Config = keyConfig, Entries = LogKeyRange.ScanIndexFile(segment.IndexFile, keyConfig) };
                }
                keys.Clear();
                keys.AddRange(file.Entries.Keys);
                if (!file.Linked)
                {
                    foreach (var key in keys)
                    {
                        var range = file.Entries[key];
                        range.Previous = state.Entries.TryGetValue(key, out var previous) ? previous.Newest.SegmentSequence : 0;
                        file.Entries[key] = range;
                    }
                    file.Linked = true;
                    WriteKeyFile(keyPath, file.ToBytes(), true);
                }
                foreach (var key in keys)
                {
                    var range = file.Entries[key];
                    var newest = new LogEntryId(sequence, range.LastIndex);
                    if (state.Entries.TryGetValue(key, out var entry))
                    {
                        entry.Newest = newest;
                        entry.NewestTicks = range.LastTicks;
                    }
                    else entry = new LogKeyStateEntry { Oldest = new LogEntryId(sequence, range.FirstIndex), OldestTicks = range.FirstTicks, Newest = newest, NewestTicks = range.LastTicks };
                    state.Entries[key] = entry;
                }
                state.Covered = sequence;
                merged++;
            }
            LogKeyStateFiles.WriteAtomic(KeyStatePath, state.ToBytes());
            keyStateCovered = state.Covered;
            return merged;
        }
    }

    private void MergeKeyStateInPass(uint active, CancellationToken token, bool automatic, ref TimeSpan? nextDue)
    {
        try
        {
            MergeKeyState(active, token);
        }
        catch (Exception e) when (automatic && (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException))
        {
            // Retention keeps unmerged segments meanwhile (see RetireKeyValues).
            OptLog.ERROR()?.Build($"Merging the key state of the log in '{directory}' failed; retrying in {MaintenanceRetryWait}.", e);
            if (nextDue == null || MaintenanceRetryWait < nextDue.Value) nextDue = MaintenanceRetryWait;
        }
    }

    /// <summary>
    /// Copies the latest undeleted value of each key of a closed segment into <c>keys.retired</c> before retention removes the segment.
    /// Keys whose latest value is a drop entry lose their retired value instead; with <see cref="LogKeyStatePolicy.MaxAge"/>, retired
    /// values expired for every time after the segment are removed. Must be called under maintenanceLock and deleteLock.
    /// </summary>
    /// <exception cref="InvalidOperationException">The segment is not merged into the key state yet (the merge failed); it is kept.</exception>
    private void RetireKeyValues(SegmentFileSet segment)
    {
        if (segment.Sequence > keyStateCovered) throw new InvalidOperationException($"Log segment {segment.Sequence} is not merged into the key state yet.");
        var keys = LogKeyRange.ScanIndexFile(segment.IndexFile, keyConfig);
        if (keys.Count == 0) return;

        var retired = LogRetiredValuesFile.TryParse(LogKeyStateFiles.TryReadShared(RetiredValuesPath));
        if (retired == null || retired.LogId != logId || !keyConfig.Equals(retired.Config)) retired = new LogRetiredValuesFile { LogId = logId, Config = keyConfig };
        // Newest keyed entry of the segment: all entries of the remaining log are at least as new.
        long boundary = 0;
        using (var index = LogIndexFile.Open(segment.IndexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
        using (var data = OpenClosedSegmentForRead(Path.ChangeExtension(segment.IndexFile, LogSegmentFiles.SegmentExtension)))
        {
            var segmentSchema = index.Schema;
            int recordSize = segmentSchema.RecordSize;
            var records = new byte[2 * recordSize];
            long dataLength = data.Length;
            foreach (var pair in keys)
            {
                boundary = Math.Max(boundary, pair.Value.LastTicks);
                uint entryIndex = pair.Value.LastIndex;
                bool hasNext = entryIndex + 1 < index.Count;
                index.ReadRecords(entryIndex, hasNext ? 2 : 1, records);
                if ((LogIndexRecordCodec.ReadFlags(segmentSchema, records, 0) & LogReservedFlags.KeyDropped) != 0)
                {
                    retired.Entries.Remove(pair.Key);
                    continue;
                }
                long position = (long)LogIndexRecordCodec.ReadPosition(segmentSchema, records, 0);
                long end = hasNext ? (long)LogIndexRecordCodec.ReadPosition(segmentSchema, records, recordSize) : dataLength;
                if (position < 0 || end < position || end > dataLength || end - position > int.MaxValue) throw new InvalidDataException($"Index of log segment {segment.Sequence} is damaged.");
                var record = new byte[end - position];
                data.Position = position;
                if (!ReadExactly(data, record, record.Length)) throw new InvalidDataException($"Log segment {segment.Sequence} is truncated.");
                var indexRecord = new byte[recordSize];
                Buffer.BlockCopy(records, 0, indexRecord, 0, recordSize);
                retired.Entries[pair.Key] = new LogRetiredValue
                {
                    Id = new LogEntryId(segment.Sequence, entryIndex),
                    Ticks = pair.Value.LastTicks,
                    Schema = segmentSchema,
                    IndexRecord = indexRecord,
                    Record = record
                };
            }
        }
        if (keyMaxAgeTicks > 0)
        {
            // Expired at every time of the remaining log (queries before it are best effort anyway); future timestamps don't count.
            long limit = Math.Min(boundary, DateTime.UtcNow.Ticks) - keyMaxAgeTicks;
            var expired = new List<LogKey>();
            foreach (var pair in retired.Entries)
            {
                if (pair.Value.Ticks < limit) expired.Add(pair.Key);
            }
            foreach (var key in expired) retired.Entries.Remove(key);
        }
        LogKeyStateFiles.WriteAtomic(RetiredValuesPath, retired.ToBytes());
    }

    /// <summary>
    /// Removes the state entries whose newest entry is in a removed segment (below <paramref name="firstKept"/>): readers answer them from
    /// the retired values, so the state only holds keys of the remaining segments. Optional: failures only leave stale entries.
    /// </summary>
    private void PurgeKeyState(uint firstKept)
    {
        try
        {
            using (maintenanceLock.Lock())
            {
                if (disposed) return;
                var state = LogKeyStateFile.TryParse(LogKeyStateFiles.TryReadShared(KeyStatePath));
                if (state == null || state.LogId != logId || !keyConfig.Equals(state.Config)) return;
                var stale = new List<LogKey>();
                foreach (var pair in state.Entries)
                {
                    if (pair.Value.Newest.SegmentSequence < firstKept) stale.Add(pair.Key);
                }
                if (stale.Count == 0) return;
                foreach (var key in stale) state.Entries.Remove(key);
                LogKeyStateFiles.WriteAtomic(KeyStatePath, state.ToBytes());
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            OptLog.WARNING()?.Build($"Purging the key state of the log in '{directory}' failed; retried after the next retention.", e);
        }
    }

    /// <summary>
    /// Deletes a retired value by its original id (its segment was removed by retention): marks it deleted and drops its record.
    /// With secure delete, the old file is overwritten with zeros before it is replaced. Must be called under maintenanceLock and deleteLock.
    /// </summary>
    private bool TryDeleteRetiredValue(LogEntryId id)
    {
        if (keyConfig == null) return false;
        string path = RetiredValuesPath;
        var retired = LogRetiredValuesFile.TryParse(LogKeyStateFiles.TryReadShared(path));
        if (retired == null) return false;
        LogRetiredValue value = null;
        foreach (var candidate in retired.Entries.Values)
        {
            if (candidate.Id == id && !candidate.Deleted)
            {
                value = candidate;
                break;
            }
        }
        if (value == null) return false;
        value.Deleted = true;
        value.Record = Array.Empty<byte>();
        ulong flags = LogIndexRecordCodec.ReadFlags(value.Schema, value.IndexRecord, 0);
        LogIndexRecordCodec.WriteFlags(value.Schema, value.IndexRecord, 0, flags | LogReservedFlags.Deleted);
        var data = retired.ToBytes();
        if (!options.Maintenance.SecureDelete)
        {
            LogKeyStateFiles.WriteAtomic(path, data);
            return true;
        }
        // The temp file is complete before the old file is zeroed; an interrupted replacement is completed on open (RecoverKeyStateTemp).
        string tempFile = path + LogCompressedSegment.TempExtension;
        using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 1))
        {
            output.Write(data, 0, data.Length);
            output.Flush(true);
        }
        using (var old = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1))
        {
            long remaining = old.Length;
            while (remaining > 0)
            {
                int n = (int)Math.Min(remaining, ZeroBlockSize);
                old.Write(zeroBlock, 0, n);
                remaining -= n;
            }
            old.Flush(true);
        }
        File.Replace(tempFile, path, null);
        return true;
    }
}

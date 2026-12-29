using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace FeatureLoom.LogStorage;

// Options: validation, comparison with an existing log on open, and the policies that can be changed while the log is open.
// The writer works on its own copy of the options. Policies in it are only replaced as a whole and never modified, so code without a lock
// sees either the old or the new one; code that needs several values of a policy to match reads the policy once.
// The change actions run without a lock, so they can use the writer. If another change was faster, the action is repeated on its result.
public sealed partial class LogWriter
{
    /// <summary>Changes when segments are rolled over, e.g. <c>ChangeRotation(r => r.MaxSegmentSize = 1024 * 1024)</c>; applies from the next append.</summary>
    /// <param name="change">
    /// Changes a copy of the current policy; values it doesn't set stay as they are. Called again if another thread changes the policy meanwhile.
    /// </param>
    /// <exception cref="ObjectDisposedException">The writer is disposed.</exception>
    public void ChangeRotation(Action<LogRotationPolicy> change)
    {
        if (change == null) throw new ArgumentNullException(nameof(change));
        while (true)
        {
            var current = options.Rotation;
            // Without policy there is no rotation, so that must stay the case for values that aren't set.
            var changed = current?.Copy() ?? new LogRotationPolicy { MaxSegmentSize = null, MaxSegmentAge = null };
            change(changed);
            // Copied again, because the action could have kept the object.
            changed = changed.Copy();
            using (writeLock.Lock())
            {
                CheckNotDisposed();
                if (options.Rotation != current) continue;
                options.Rotation = changed;
            }
            return;
        }
    }

    /// <summary>Changes batching and flushing; applies from the next write. A running <see cref="LogFlushPolicy.MaxBufferDelay"/> ends early.</summary>
    /// <param name="change">
    /// Changes a copy of the current policy; values it doesn't set stay as they are. Called again if another thread changes the policy meanwhile.
    /// </param>
    /// <exception cref="ObjectDisposedException">The writer is disposed.</exception>
    public void ChangeFlush(Action<LogFlushPolicy> change)
    {
        if (change == null) throw new ArgumentNullException(nameof(change));
        while (true)
        {
            var current = options.Flush;
            var changed = current.Copy();
            change(changed);
            changed = changed.Copy();
            using (writeLock.Lock()) CheckNotDisposed();
            TaskCompletionSource<bool> signal;
            using (queueLock.Lock())
            {
                if (options.Flush != current) continue;
                options.Flush = changed;
                signal = batchFullSignal;
                batchFullSignal = null;
            }
            signal?.TrySetResult(true);
            return;
        }
    }

    /// <summary>
    /// Changes when closed segments are removed or archived. The automatic maintenance applies it right away (see
    /// <see cref="LogMaintenancePolicy.AutoRun"/>), otherwise the next <see cref="RunMaintenanceAsync"/>; a running pass may still use the
    /// former policy.
    /// </summary>
    /// <remarks>
    /// Before <see cref="LogRetentionPolicy.ArchiveDirectory"/> is changed, all earlier moves to the former folder should be complete: files left
    /// behind by a failed move are not moved there anymore.
    /// </remarks>
    /// <param name="change">
    /// Changes a copy of the current policy; values it doesn't set stay as they are, null removes a limit. Called again if another thread changes
    /// the policy meanwhile.
    /// </param>
    /// <exception cref="ArgumentException">The changed policy is invalid, or the archive folder holds another log. The former policy stays active.</exception>
    /// <exception cref="ObjectDisposedException">The writer is disposed.</exception>
    public void ChangeRetention(Action<LogRetentionPolicy> change)
    {
        if (change == null) throw new ArgumentNullException(nameof(change));
        while (true)
        {
            var current = options.Retention;
            var changed = current.Copy();
            change(changed);
            changed = changed.Copy();
            ValidateRetention(changed, nameof(change));
            CheckArchiveBelongsToLog(changed, nameof(change));
            using (writeLock.Lock())
            {
                CheckNotDisposed();
                if (options.Retention != current) continue;
                options.Retention = changed;
                freeSpaceWarningLogged = false;
            }
            ApplyMaintenanceChange();
            return;
        }
    }

    /// <summary>
    /// Changes how closed segments are processed. The automatic maintenance applies it right away (see <see cref="LogMaintenancePolicy.AutoRun"/>),
    /// otherwise the next <see cref="RunMaintenanceAsync"/>; a running pass may still use the former policy.
    /// </summary>
    /// <remarks>
    /// A changed <see cref="LogMaintenancePolicy.SecureDelete"/> starts a new segment, because it is a setting of the segment. Already compressed
    /// segments are not compressed again.
    /// </remarks>
    /// <param name="change">
    /// Changes a copy of the current policy; values it doesn't set stay as they are. Called again if another thread changes the policy meanwhile.
    /// </param>
    /// <exception cref="ArgumentException">The changed policy is invalid; the former policy stays active.</exception>
    /// <exception cref="IOException">The new segment can't be created; the former policy stays active.</exception>
    /// <exception cref="ObjectDisposedException">The writer is disposed.</exception>
    public void ChangeMaintenance(Action<LogMaintenancePolicy> change)
    {
        if (change == null) throw new ArgumentNullException(nameof(change));
        while (true)
        {
            var current = options.Maintenance;
            var changed = current.Copy();
            change(changed);
            changed = changed.Copy();
            ValidateMaintenance(changed, nameof(change));
            // deleteLock: a running delete must see the same SecureDelete setting throughout.
            using (deleteLock.Lock())
            using (writeLock.Lock())
            {
                CheckNotDisposed();
                if (options.Maintenance != current) continue;
                options.Maintenance = changed;
                try
                {
                    StartNewSegmentIfSettingsChanged();
                }
                catch
                {
                    options.Maintenance = current;
                    throw;
                }
                retryFailedCompressions = true;
            }
            ApplyMaintenanceChange();
            return;
        }
    }

    private void ApplyMaintenanceChange()
    {
        StartMaintenance();
        maintenanceSignal.Set();
    }

    private static void ValidateMaintenance(LogMaintenancePolicy maintenance, string paramName)
    {
        int blockSize = maintenance.CompressionBlockSize;
        if (blockSize <= 0 || blockSize > LogCompressedSegment.MaxTargetBlockSize)
            throw new ArgumentException($"{nameof(LogMaintenancePolicy.CompressionBlockSize)} must be in 1..{LogCompressedSegment.MaxTargetBlockSize}.", paramName);
        if (maintenance.CompressAfter < TimeSpan.Zero)
            throw new ArgumentException($"{nameof(LogMaintenancePolicy.CompressAfter)} must not be negative.", paramName);
        if (maintenance.RecompactThreshold is double threshold && !(threshold >= 0 && threshold <= 1))
            throw new ArgumentException($"{nameof(LogMaintenancePolicy.RecompactThreshold)} must be between 0 and 1.", paramName);
    }

    private void ValidateRetention(LogRetentionPolicy retention, string paramName)
    {
        if (retention.MaxAge < TimeSpan.Zero) throw new ArgumentException($"{nameof(LogRetentionPolicy.MaxAge)} must not be negative.", paramName);
        if (retention.MaxSegmentCount < 0) throw new ArgumentException($"{nameof(LogRetentionPolicy.MaxSegmentCount)} must not be negative.", paramName);
        if (retention.MaxTotalSize < 0) throw new ArgumentException($"{nameof(LogRetentionPolicy.MaxTotalSize)} must not be negative.", paramName);
        if (retention.MinFreeDiskSpace < 0) throw new ArgumentException($"{nameof(LogRetentionPolicy.MinFreeDiskSpace)} must not be negative.", paramName);
        if (retention.FreeDiskSpaceCheckInterval <= TimeSpan.Zero)
            throw new ArgumentException($"{nameof(LogRetentionPolicy.FreeDiskSpaceCheckInterval)} must be positive.", paramName);
        if (retention.ArchiveDirectory != null &&
            (string.IsNullOrWhiteSpace(retention.ArchiveDirectory) || IsSameDirectory(ResolveArchiveDirectory(retention), directory)))
            throw new ArgumentException($"{nameof(LogRetentionPolicy.ArchiveDirectory)} must be a folder other than the log folder.", paramName);
    }

    // Maintenance checks it again before moving segments (see PrepareArchive), so an archive that can't be read now is no error.
    private void CheckArchiveBelongsToLog(LogRetentionPolicy retention, string paramName)
    {
        string archive = ResolveArchiveDirectory(retention);
        if (archive == null || !File.Exists(Path.Combine(archive, LogSchemaFile.FileName))) return;
        Guid archiveLogId;
        try
        {
            if (!LogSchemaFile.TryLoad(archive, out _, out archiveLogId)) return;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
        {
            return;
        }
        if (archiveLogId != logId) throw new ArgumentException($"The archive folder '{archive}' holds another log (log id {archiveLogId} instead of {logId}).", paramName);
    }

    /// <summary>On open, before anything is changed: rejects a schema other than the stored one, unless the update is allowed.</summary>
    private void CheckSchemaMatchesLog(LogIndexSchema configured, LogIndexSchema stored)
    {
        if (options.UpdateExistingLog || configured == null || stored == null || LogIndexSchemaCodec.AreEqual(configured, stored)) return;
        throw new ArgumentException($"The log in '{directory}' has another schema than the options (different: {DescribeDifferences(configured, stored)}). " +
            $"Don't set {nameof(LogStorageOptions.Schema)} to keep the schema of the log, or set {nameof(LogStorageOptions.UpdateExistingLog)} to continue it with the new one.", nameof(options));
    }

    private static string DescribeDifferences(LogIndexSchema a, LogIndexSchema b)
    {
        var parts = new List<string>();
        if (string.Join("\n", a.FlagNames) != string.Join("\n", b.FlagNames)) parts.Add("flags");
        if (DescribeFields(a) != DescribeFields(b)) parts.Add("fields");
        if (a.TypeIdSize != b.TypeIdSize) parts.Add("type id size");
        if (a.HeaderMode != b.HeaderMode) parts.Add("header mode");
        if (a.Framing != b.Framing) parts.Add("framing");
        if (a.TimeResolution != b.TimeResolution) parts.Add("time resolution");
        if (a.PositionSize != b.PositionSize) parts.Add("position size");
        return string.Join(", ", parts);
    }

    private static string DescribeFields(LogIndexSchema schema)
    {
        var fields = new List<string>();
        foreach (var field in schema.Fields) fields.Add($"{field.Name}:{field.Kind}:{field.Size}");
        return string.Join("\n", fields);
    }

    /// <summary>
    /// On open, before anything is changed: without configured key state, the options take over the one of the log. Another key than the
    /// stored one (or disabling it) is rejected, unless the update is allowed: the retired values would be lost.
    /// </summary>
    private void ResolveKeyState()
    {
        RecoverKeyStateTemp(KeyStatePath, data => LogKeyStateFile.TryParse(data) != null);
        RecoverKeyStateTemp(RetiredValuesPath, data => LogRetiredValuesFile.TryParse(data) != null);
        var state = LogKeyStateFile.TryParse(LogFileIO.TryReadShared(KeyStatePath));
        if (state != null && state.LogId != logId) state = null;
        var stored = state?.Config;
        if (stored == null)
        {
            // keys.state is lost or damaged and will be rebuilt, but the retired values can't be.
            var retired = LogRetiredValuesFile.TryParse(LogFileIO.TryReadShared(RetiredValuesPath));
            if (retired != null && retired.LogId == logId) stored = retired.Config;
        }
        if (stored == null) return;

        if (options.KeyState == null)
        {
            options.KeyState = new LogKeyStatePolicy
            {
                KeyFields = stored.Fields,
                IncludeTypeInKey = stored.IncludeType,
                MaxAge = state != null && state.MaxAgeTicks > 0 ? TimeSpan.FromTicks(state.MaxAgeTicks) : (TimeSpan?)null
            };
        }
        else if (!options.UpdateExistingLog && !stored.Equals(LogKeyConfig.FromPolicy(options.KeyState)))
        {
            throw new ArgumentException($"The key state of the log in '{directory}' has another key than the options (key fields: {string.Join(", ", stored.Fields)}; " +
                $"payload type included: {stored.IncludeType}). Don't set {nameof(LogStorageOptions.KeyState)} to keep it, or set {nameof(LogStorageOptions.UpdateExistingLog)} to " +
                "change or remove it; the values kept of removed segments are deleted then.", nameof(options));
        }
    }
}

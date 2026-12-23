using System;
using System.Collections.Generic;

namespace FeatureLoom.LogStorage;

/// <summary>Kind of a <see cref="LogSegmentEvent"/>.</summary>
public enum LogSegmentEventKind
{
    /// <summary>The segment file of a closed segment was compressed (see <see cref="LogMaintenancePolicy.CompressAfter"/>).</summary>
    Compressed,

    /// <summary>The index file of a closed segment was compressed (see <see cref="LogMaintenancePolicy.CompressIndex"/>).</summary>
    IndexCompressed,

    /// <summary>A compressed segment was rewritten with the records of deleted entries zeroed (see <see cref="LogMaintenancePolicy.RecompactThreshold"/>).</summary>
    Recompacted,

    /// <summary>Retention deleted the segment (see <see cref="LogRetentionPolicy"/>); <see cref="LogSegmentEvent.Files"/> no longer exist.</summary>
    Deleted,

    /// <summary>Retention moved the segment into <see cref="LogRetentionPolicy.ArchiveDirectory"/>.</summary>
    Archived
}

/// <summary>
/// Notification about a maintenance operation on a closed segment, sent by <see cref="LogWriter.SegmentEvents"/> after the operation completed.
/// </summary>
public sealed class LogSegmentEvent
{
    /// <summary>Creates an event.</summary>
    public LogSegmentEvent(LogSegmentEventKind kind, uint segmentSequence, string logDirectory, string directory, IReadOnlyList<string> files, DateTime time)
    {
        Kind = kind;
        SegmentSequence = segmentSequence;
        LogDirectory = logDirectory;
        Directory = directory;
        Files = files ?? Array.Empty<string>();
        Time = time;
    }

    /// <summary>What happened.</summary>
    public LogSegmentEventKind Kind { get; }

    /// <summary>Sequence of the segment (see <see cref="LogEntryId.SegmentSequence"/>).</summary>
    public uint SegmentSequence { get; }

    /// <summary>Folder of the log.</summary>
    public string LogDirectory { get; }

    /// <summary>
    /// Folder holding the segment's files after the operation: the archive folder for <see cref="LogSegmentEventKind.Archived"/>, the log
    /// folder otherwise.
    /// </summary>
    public string Directory { get; }

    /// <summary>
    /// Full paths of the segment's files in <see cref="Directory"/> after the operation (index, segment or compressed segment, zone map, key file);
    /// for <see cref="LogSegmentEventKind.Deleted"/> the deleted files.
    /// </summary>
    public IReadOnlyList<string> Files { get; }

    /// <summary>Time (UTC) the operation completed.</summary>
    public DateTime Time { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{Kind} segment {SegmentSequence} ({Files.Count} files in '{Directory}')";
}

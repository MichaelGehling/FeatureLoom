namespace FeatureLoom.LogStorage;

/// <summary>Outcome of a maintenance pass (see <see cref="LogWriter.RunMaintenanceAsync"/>).</summary>
public readonly struct LogMaintenanceResult
{
    /// <summary>Creates a result.</summary>
    /// <param name="compressedSegments">Number of segments compressed.</param>
    /// <param name="removedSegments">Number of segments removed (deleted or archived) by retention.</param>
    public LogMaintenanceResult(int compressedSegments, int removedSegments)
        : this(compressedSegments, removedSegments, 0)
    {
    }

    /// <summary>Creates a result.</summary>
    /// <param name="compressedSegments">Number of segments compressed.</param>
    /// <param name="removedSegments">Number of segments removed (deleted or archived) by retention.</param>
    /// <param name="compressedIndexes">Number of segment indexes compressed.</param>
    public LogMaintenanceResult(int compressedSegments, int removedSegments, int compressedIndexes)
        : this(compressedSegments, removedSegments, compressedIndexes, 0)
    {
    }

    /// <summary>Creates a result.</summary>
    /// <param name="compressedSegments">Number of segments compressed.</param>
    /// <param name="removedSegments">Number of segments removed (deleted or archived) by retention.</param>
    /// <param name="compressedIndexes">Number of segment indexes compressed.</param>
    /// <param name="recompactedSegments">Number of compressed segments recompacted.</param>
    public LogMaintenanceResult(int compressedSegments, int removedSegments, int compressedIndexes, int recompactedSegments)
    {
        CompressedSegments = compressedSegments;
        RemovedSegments = removedSegments;
        CompressedIndexes = compressedIndexes;
        RecompactedSegments = recompactedSegments;
    }

    /// <summary>Number of closed segments compressed (see <see cref="LogMaintenancePolicy.CompressAfter"/>).</summary>
    public int CompressedSegments { get; }

    /// <summary>Number of closed segment indexes compressed (see <see cref="LogMaintenancePolicy.CompressIndex"/>).</summary>
    public int CompressedIndexes { get; }

    /// <summary>
    /// Number of closed segments removed from the log folder by retention (see <see cref="LogRetentionPolicy"/>): deleted, or moved to
    /// <see cref="LogRetentionPolicy.ArchiveDirectory"/> if set.
    /// </summary>
    public int RemovedSegments { get; }

    /// <summary>
    /// Number of compressed segments rewritten to zero the records of entries deleted after their compaction (see
    /// <see cref="LogMaintenancePolicy.RecompactThreshold"/>).
    /// </summary>
    public int RecompactedSegments { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"Compressed: {CompressedSegments}, compressed indexes: {CompressedIndexes}, removed: {RemovedSegments}, recompacted: {RecompactedSegments}";
}

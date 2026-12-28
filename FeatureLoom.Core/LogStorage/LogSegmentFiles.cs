using System;
using System.Globalization;
using System.IO;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Naming of segment (.log) and index (.idx) files: <c>segment.&lt;seq:D10&gt;.&lt;yyyyMMddHHmmss&gt;.(log|idx)</c>.
/// Sequence and start time in the name keep files of different times unique when archives are combined.
/// </summary>
public static class LogSegmentFiles
{
    /// <summary>Common prefix of segment and index files.</summary>
    public const string Prefix = "segment";

    /// <summary>Extension of segment files.</summary>
    public const string SegmentExtension = ".log";

    /// <summary>Extension of index files.</summary>
    public const string IndexExtension = ".idx";

    /// <summary>
    /// Extension appended to the name of a damaged index file that was kept as a copy when the <see cref="LogWriter"/> rebuilt the index.
    /// It isn't used anymore and may be deleted.
    /// </summary>
    public const string DamagedExtension = ".damaged";

    /// <summary>Extension of the optional zone map files (block summaries of the index, see <see cref="LogZoneMap"/>).</summary>
    public const string ZoneMapExtension = ".zmp";

    /// <summary>Extension of the key files of closed segments (keys changed in the segment, see <see cref="LogKeyStatePolicy"/>).</summary>
    public const string KeyFileExtension = ".key";

    /// <summary>Search pattern matching all index files of a log folder.</summary>
    public const string IndexSearchPattern = Prefix + ".*" + IndexExtension;

    /// <summary>Returns the file name without extension for a segment.</summary>
    public static string GetBaseName(uint segmentSequence, DateTime startTime) =>
        Prefix + "." + segmentSequence.ToString("D10", CultureInfo.InvariantCulture) + "." +
        startTime.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    /// <summary>Search pattern matching the index file of one segment.</summary>
    public static string GetIndexSearchPattern(uint segmentSequence) =>
        Prefix + "." + segmentSequence.ToString("D10", CultureInfo.InvariantCulture) + ".*" + IndexExtension;

    /// <summary>Returns the path of the index file of a segment; null if there is none or if it is ambiguous. The folder must exist.</summary>
    internal static string FindIndexFile(string directory, uint segmentSequence)
    {
        var files = Directory.GetFiles(directory, GetIndexSearchPattern(segmentSequence));
        return files.Length == 1 ? files[0] : null;
    }

    /// <summary>Search pattern matching all files of all segments (data, index, zone map, compressed and temporary files).</summary>
    internal const string AllFilesSearchPattern = Prefix + ".*";

    /// <summary>Search pattern matching all files of one segment.</summary>
    internal static string GetAllFilesSearchPattern(uint segmentSequence) =>
        Prefix + "." + segmentSequence.ToString("D10", CultureInfo.InvariantCulture) + ".*";

    private const int SequenceDigits = 10;

    /// <summary>
    /// Parses the segment sequence from the name of any file of a segment (<c>segment.&lt;seq&gt;.&lt;rest&gt;</c>, e.g. also
    /// <c>.log.gz</c> or temporary files), unlike <see cref="TryParseSequence"/>, which only accepts exactly one extension.
    /// </summary>
    internal static bool TryParseAnySegmentFileSequence(string fileName, out uint segmentSequence)
    {
        segmentSequence = 0;
        int start = Prefix.Length + 1;
        if (fileName == null || fileName.Length <= start + SequenceDigits || fileName[start + SequenceDigits] != '.') return false;
        if (!fileName.StartsWith(Prefix + ".", StringComparison.Ordinal)) return false;
        return uint.TryParse(fileName.Substring(start, SequenceDigits), NumberStyles.None, CultureInfo.InvariantCulture, out segmentSequence);
    }

    /// <summary>Parses the segment creation time (UTC, second precision) from a segment or index file name.</summary>
    public static bool TryParseStartTime(string fileName, out DateTime startTime)
    {
        startTime = default;
        if (fileName == null) return false;
        var parts = fileName.Split('.');
        return parts.Length == 4 && parts[0] == Prefix &&
               DateTime.TryParseExact(parts[2], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out startTime);
    }

    /// <summary>Parses the segment sequence from a segment or index file name.</summary>
    public static bool TryParseSequence(string fileName, out uint segmentSequence)
    {
        segmentSequence = 0;
        if (fileName == null) return false;
        var parts = fileName.Split('.');
        return parts.Length == 4 && parts[0] == Prefix &&
               uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out segmentSequence);
    }
}

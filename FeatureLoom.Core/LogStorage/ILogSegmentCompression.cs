using System;
using System.IO;
using System.Threading;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Compression codec of closed segment files (see <see cref="LogCompressedSegment"/>). Implementations define how blocks are compressed and how
/// the block table and footer are embedded, so the compressed file stays valid for the codec's standard tool (e.g. <c>gzip -dc</c>), which
/// outputs the original segment file.
/// </summary>
/// <remarks>
/// Implementations must be thread-safe. Register codecs of optional packages with <see cref="LogSegmentCompressions.Register"/>,
/// so readers find them by <see cref="CodecId"/> and <see cref="FileExtension"/>.
/// </remarks>
public interface ILogSegmentCompression
{
    /// <summary>Extension appended to the segment file name, including the dot (e.g. <c>".gz"</c> for <c>segment.….log.gz</c>).</summary>
    string FileExtension { get; }

    /// <summary>Id of the codec, stored in the footer of compressed files. 1 = GZip, 2 = Zstandard; 0 is invalid.</summary>
    ushort CodecId { get; }

    /// <summary>Maximum number of data bytes of one metadata chunk (<see cref="WriteMetadata"/>).</summary>
    int MaxMetadataLength { get; }

    /// <summary>Number of bytes a metadata chunk adds to its data; constant, so fixed-size data gives a fixed-size chunk.</summary>
    int MetadataOverhead { get; }

    /// <summary>Compresses <paramref name="count"/> bytes into one self-contained compressed block (e.g. a gzip member) and writes it to <paramref name="output"/>.</summary>
    void WriteBlock(byte[] data, int offset, int count, Stream output);

    /// <summary>
    /// Decompresses one block written by <see cref="WriteBlock"/> into exactly <paramref name="length"/> bytes at <paramref name="destinationOffset"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The block is damaged, or its size or checksum doesn't match.</exception>
    void ReadBlock(byte[] compressed, int offset, int count, byte[] destination, int destinationOffset, int length);

    /// <summary>
    /// Writes a chunk carrying <paramref name="count"/> (at most <see cref="MaxMetadataLength"/>) bytes of data that the standard tool
    /// ignores, i.e. that decompresses to nothing (e.g. an empty gzip member with an extra field).
    /// </summary>
    void WriteMetadata(byte[] data, int offset, int count, Stream output);

    /// <summary>
    /// Parses a metadata chunk starting at <paramref name="offset"/>, using at most <paramref name="count"/> bytes.
    /// </summary>
    /// <param name="buffer">Bytes of the compressed file.</param>
    /// <param name="offset">Start of the chunk.</param>
    /// <param name="count">Available bytes.</param>
    /// <param name="dataOffset">Position of the chunk's data in <paramref name="buffer"/>.</param>
    /// <param name="dataLength">Length of the chunk's data.</param>
    /// <param name="chunkLength">Length of the whole chunk.</param>
    /// <returns>False if the bytes are no complete, valid metadata chunk.</returns>
    bool TryReadMetadata(byte[] buffer, int offset, int count, out int dataOffset, out int dataLength, out int chunkLength);
}

/// <summary>
/// Process-wide registry of segment compression codecs, used by readers to open compressed segments. <see cref="GZip"/> is built in on all
/// targets, Zstandard (<c>Zstd</c>) in the .NET 11+ build.
/// </summary>
public static class LogSegmentCompressions
{
    /// <summary>The built-in GZip codec (default compression level).</summary>
    public static GZipLogSegmentCompression GZip { get; } = new GZipLogSegmentCompression();

#if NET11_0_OR_GREATER
    /// <summary>The built-in Zstandard codec (default quality); only in the .NET 11+ build.</summary>
    public static ZstdLogSegmentCompression Zstd { get; } = new ZstdLogSegmentCompression();

    /// <summary>
    /// Codec used when none is configured: <c>Zstd</c> in the .NET 11+ build, <see cref="GZip"/> otherwise. Segments compressed by a
    /// .NET 11+ writer with the default can only be read on .NET 11+; configure <see cref="GZip"/> explicitly if older runtimes must read the log.
    /// </summary>
    public static ILogSegmentCompression Default => Zstd;
#else
    /// <summary>
    /// Codec used when none is configured: <see cref="GZip"/> in this build, Zstandard in the .NET 11+ build. Segments compressed by a
    /// .NET 11+ writer with the default can only be read on .NET 11+.
    /// </summary>
    public static ILogSegmentCompression Default => GZip;
#endif

    private static readonly MicroLock registryLock = new MicroLock();
#if NET11_0_OR_GREATER
    private static ILogSegmentCompression[] codecs = { GZip, Zstd };
#else
    private static ILogSegmentCompression[] codecs = { GZip };
#endif

    /// <summary>All registered codecs.</summary>
    public static ILogSegmentCompression[] All => (ILogSegmentCompression[])Registered.Clone();

    // Current registry array; never modified (copy on write), so callers may enumerate it without copying.
    internal static ILogSegmentCompression[] Registered => Volatile.Read(ref codecs);

    /// <summary>Registers <paramref name="compression"/>, replacing a codec with the same id.</summary>
    /// <exception cref="ArgumentException">The id is 0, the extension is invalid, or another codec uses the extension.</exception>
    public static void Register(ILogSegmentCompression compression)
    {
        if (compression == null) throw new ArgumentNullException(nameof(compression));
        if (compression.CodecId == 0) throw new ArgumentException("Codec id 0 is invalid.", nameof(compression));
        string extension = compression.FileExtension;
        if (string.IsNullOrEmpty(extension) || extension[0] != '.' || extension.Length < 2 || extension.IndexOf('.', 1) >= 0)
            throw new ArgumentException($"Invalid file extension '{extension}'.", nameof(compression));
        using (registryLock.Lock())
        {
            var current = codecs;
            var list = new System.Collections.Generic.List<ILogSegmentCompression>(current.Length + 1);
            foreach (var codec in current)
            {
                if (codec.CodecId == compression.CodecId) continue;
                if (string.Equals(codec.FileExtension, extension, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Extension '{extension}' is already used by codec {codec.CodecId}.", nameof(compression));
                list.Add(codec);
            }
            list.Add(compression);
            Volatile.Write(ref codecs, list.ToArray());
        }
    }

    /// <summary>Finds the codec with id <paramref name="codecId"/>.</summary>
    public static bool TryGet(ushort codecId, out ILogSegmentCompression compression)
    {
        foreach (var codec in Volatile.Read(ref codecs))
        {
            if (codec.CodecId == codecId)
            {
                compression = codec;
                return true;
            }
        }
        compression = null;
        return false;
    }

    /// <summary>Finds the codec using file extension <paramref name="extension"/> (including the dot, case-insensitive).</summary>
    public static bool TryGetByExtension(string extension, out ILogSegmentCompression compression)
    {
        foreach (var codec in Volatile.Read(ref codecs))
        {
            if (string.Equals(codec.FileExtension, extension, StringComparison.OrdinalIgnoreCase))
            {
                compression = codec;
                return true;
            }
        }
        compression = null;
        return false;
    }
}

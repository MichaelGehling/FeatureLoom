using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Footer of a compressed segment file (see <see cref="LogCompressedSegment"/>): locates and checks the block table.
/// Stored as the data of the file's last metadata chunk.
/// </summary>
public sealed class LogCompressedSegmentFooter
{
    /// <summary>Size of the footer data in bytes.</summary>
    public const int Size = 48;

    /// <summary>Magic <c>"FLCB"</c> as little-endian u32.</summary>
    public const uint Magic = 0x42434C46;

    /// <summary>Current footer format version.</summary>
    public const byte CurrentVersion = 1;

    internal LogCompressedSegmentFooter(ushort codecId, int targetBlockSize, int maxBlockSize, long uncompressedLength, int blockCount, long tableOffset, int tableLength, uint tableCrc,
        LogCompressedSegmentFlags flags = LogCompressedSegmentFlags.None)
    {
        Flags = flags;
        CodecId = codecId;
        TargetBlockSize = targetBlockSize;
        MaxBlockSize = maxBlockSize;
        UncompressedLength = uncompressedLength;
        BlockCount = blockCount;
        TableOffset = tableOffset;
        TableLength = tableLength;
        TableCrc = tableCrc;
    }

    /// <summary>Properties of the content.</summary>
    public LogCompressedSegmentFlags Flags { get; }

    /// <summary>True if the records of deleted entries were zeroed during compression (see <see cref="LogCompressedSegmentFlags.Compacted"/>).</summary>
    public bool IsCompacted => (Flags & LogCompressedSegmentFlags.Compacted) != 0;

    /// <summary>Codec that compressed the blocks (<see cref="ILogSegmentCompression.CodecId"/>).</summary>
    public ushort CodecId { get; }

    /// <summary>Target uncompressed block size used for compression.</summary>
    public int TargetBlockSize { get; }

    /// <summary>Largest uncompressed block (larger than <see cref="TargetBlockSize"/> if a record is); the reader's buffer size.</summary>
    public int MaxBlockSize { get; }

    /// <summary>Length of the original (uncompressed) segment file.</summary>
    public long UncompressedLength { get; }

    /// <summary>Number of blocks.</summary>
    public int BlockCount { get; }

    /// <summary>Position of the first block table chunk in the compressed file; equals the total size of all blocks.</summary>
    public long TableOffset { get; }

    /// <summary>Size of all block table chunks in the compressed file; the footer chunk follows them.</summary>
    public int TableLength { get; }

    /// <summary>CRC-32C of the block table data.</summary>
    public uint TableCrc { get; }

    internal byte[] ToBytes()
    {
        var buffer = new byte[Size];
        LittleEndian.WriteUInt32(buffer, 0, Magic);
        buffer[4] = CurrentVersion;
        buffer[5] = (byte)Flags;
        LittleEndian.WriteUInt16(buffer, 6, CodecId);
        LittleEndian.WriteUInt32(buffer, 8, (uint)TargetBlockSize);
        LittleEndian.WriteUInt32(buffer, 12, (uint)MaxBlockSize);
        LittleEndian.WriteUInt64(buffer, 16, (ulong)UncompressedLength);
        LittleEndian.WriteUInt32(buffer, 24, (uint)BlockCount);
        LittleEndian.WriteUInt64(buffer, 28, (ulong)TableOffset);
        LittleEndian.WriteUInt32(buffer, 36, (uint)TableLength);
        LittleEndian.WriteUInt32(buffer, 40, TableCrc);
        LittleEndian.WriteUInt32(buffer, 44, Crc32C.Compute(buffer, 0, 44));
        return buffer;
    }

    internal static LogCompressedSegmentFooter Parse(byte[] buffer, int offset, int count)
    {
        if (count != Size) throw new InvalidDataException($"The footer has {count} bytes, expected {Size}.");
        if (LittleEndian.ReadUInt32(buffer, offset) != Magic) throw new InvalidDataException("Invalid compressed segment footer magic.");
        if (LittleEndian.ReadUInt32(buffer, offset + 44) != Crc32C.Compute(buffer, offset, 44)) throw new InvalidDataException("Checksum mismatch in the compressed segment footer.");
        byte version = buffer[offset + 4];
        if (version != CurrentVersion) throw new InvalidDataException($"Unsupported compressed segment version {version}.");
        var flags = (LogCompressedSegmentFlags)buffer[offset + 5];
        if ((flags & ~LogCompressedSegmentFlags.All) != 0) throw new InvalidDataException($"Unsupported compressed segment flags 0x{(byte)flags:X2}.");
        uint targetBlockSize = LittleEndian.ReadUInt32(buffer, offset + 8);
        uint maxBlockSize = LittleEndian.ReadUInt32(buffer, offset + 12);
        ulong uncompressedLength = LittleEndian.ReadUInt64(buffer, offset + 16);
        uint blockCount = LittleEndian.ReadUInt32(buffer, offset + 24);
        ulong tableOffset = LittleEndian.ReadUInt64(buffer, offset + 28);
        uint tableLength = LittleEndian.ReadUInt32(buffer, offset + 36);
        if (targetBlockSize == 0 || targetBlockSize > int.MaxValue || maxBlockSize > int.MaxValue || uncompressedLength > long.MaxValue ||
            blockCount > int.MaxValue || tableOffset > long.MaxValue || tableLength > int.MaxValue)
            throw new InvalidDataException("Invalid compressed segment footer values.");
        return new LogCompressedSegmentFooter(LittleEndian.ReadUInt16(buffer, offset + 6), (int)targetBlockSize, (int)maxBlockSize, (long)uncompressedLength,
            (int)blockCount, (long)tableOffset, (int)tableLength, LittleEndian.ReadUInt32(buffer, offset + 40), flags);
    }
}

/// <summary>Properties of a compressed segment file (<see cref="LogCompressedSegmentFooter.Flags"/>).</summary>
[Flags]
public enum LogCompressedSegmentFlags : byte
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>
    /// The records of entries that were deleted at compression time are zeroed like secure-deleted records (length information kept), see
    /// <see cref="LogMaintenancePolicy.CompactClosedSegments"/>. Readers never decode records of deleted entries of such a segment.
    /// </summary>
    Compacted = 1,

    /// <summary>All known flags; files with other bits set are rejected.</summary>
    All = Compacted,
}

/// <summary>
/// Block-wise compression of closed segment files that keeps them randomly readable (see <see cref="LogCompressedSegmentReader"/>).
/// </summary>
/// <remarks>
/// Layout: the uncompressed segment file is split into blocks at record boundaries; each block is compressed independently
/// (<see cref="ILogSegmentCompression.WriteBlock"/>), followed by the block table and the footer (<see cref="LogCompressedSegmentFooter"/>)
/// in metadata chunks that the codec's standard tool ignores. A block ends at the first record start at or after the target size,
/// so it holds only whole records and a record larger than the target size forms one oversized block.
/// The block table holds a varint pair (uncompressed size, compressed size) per block.
/// </remarks>
public static class LogCompressedSegment
{
    /// <summary>
    /// Default target uncompressed block size (64 KB). Measured with log-like ~150 B records: random point reads are ~3.5× faster
    /// than with 256 KB blocks (one block decode per read) at only ~0.4 percentage points worse ratio.
    /// </summary>
    public const int DefaultBlockSize = 64 * 1024;

    /// <summary>Largest allowed target block size (64 MB).</summary>
    public const int MaxTargetBlockSize = 64 * 1024 * 1024;

    /// <summary>
    /// Compresses a segment file: reads <paramref name="length"/> bytes sequentially from <paramref name="source"/> and writes the compressed file
    /// to <paramref name="output"/>.
    /// </summary>
    /// <param name="source">Uncompressed segment data, positioned at its start.</param>
    /// <param name="length">Length of the segment data.</param>
    /// <param name="recordStarts">Ascending start positions of the records (from the index); blocks only end at these positions or at the end.</param>
    /// <param name="output">Receives the compressed file.</param>
    /// <param name="compression">Codec.</param>
    /// <param name="targetBlockSize">Target uncompressed block size, at most <see cref="MaxTargetBlockSize"/>.</param>
    /// <param name="cancellationToken">Checked before each block.</param>
    /// <returns>The footer that was written.</returns>
    /// <exception cref="ArgumentException">The record starts are not ascending or exceed <paramref name="length"/>.</exception>
    /// <exception cref="EndOfStreamException"><paramref name="source"/> ends before <paramref name="length"/> bytes.</exception>
    public static LogCompressedSegmentFooter Compress(Stream source, long length, IEnumerable<long> recordStarts, Stream output, ILogSegmentCompression compression, int targetBlockSize = DefaultBlockSize, CancellationToken cancellationToken = default)
    {
        if (recordStarts == null) throw new ArgumentNullException(nameof(recordStarts));
        return Compress(source, length, AsRecords(recordStarts), null, output, compression, targetBlockSize, cancellationToken);
    }

    private static IEnumerable<(long Start, bool Deleted)> AsRecords(IEnumerable<long> recordStarts)
    {
        foreach (long start in recordStarts) yield return (start, false);
    }

    /// <summary>
    /// Compresses a segment file like <see cref="Compress(Stream, long, IEnumerable{long}, Stream, ILogSegmentCompression, int, CancellationToken)"/>;
    /// with <paramref name="compactMode"/> set, the records of deleted entries are zeroed in the output (see <see cref="LogCompressedSegmentFlags.Compacted"/>).
    /// </summary>
    /// <param name="records">Ascending record starts with their deleted state; a record ends where the next one starts (or at <paramref name="length"/>).</param>
    /// <param name="compactMode">Header mode of the records to compact; null compresses without compaction.</param>
    internal static LogCompressedSegmentFooter Compress(Stream source, long length, IEnumerable<(long Start, bool Deleted)> records, LogHeaderMode? compactMode, Stream output,
        ILogSegmentCompression compression, int targetBlockSize, CancellationToken cancellationToken)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (records == null) throw new ArgumentNullException(nameof(records));
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (compression == null) throw new ArgumentNullException(nameof(compression));
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (targetBlockSize <= 0 || targetBlockSize > MaxTargetBlockSize) throw new ArgumentOutOfRangeException(nameof(targetBlockSize));

        var table = new MemoryStream();
        var varint = new byte[2 * VarUInt.MaxSize];
        var chunk = new MemoryStream();
        byte[] block = new byte[(int)Math.Min(targetBlockSize, Math.Max(length, 1))];
        long blockStart = 0, previous = 0, compressedLength = 0;
        int blockCount = 0, maxBlockSize = 0;
        // Deleted record ranges of the current block; blocks end at record starts, so a range never spans two blocks.
        List<long> zeroStarts = null, zeroEnds = null;
        long deletedStart = -1;

        void AddZeroRange(long end)
        {
            if (end > deletedStart)
            {
                zeroStarts ??= new List<long>();
                zeroEnds ??= new List<long>();
                zeroStarts.Add(deletedStart);
                zeroEnds.Add(end);
            }
            deletedStart = -1;
        }

        void WriteBlock(long end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long size = end - blockStart;
            if (size > int.MaxValue) throw new ArgumentException("A record exceeds the maximum block size.", nameof(records));
            if (block.Length < size) block = new byte[size];
            ReadExactly(source, block, (int)size);
            if (zeroStarts != null && zeroStarts.Count > 0)
            {
                for (int i = 0; i < zeroStarts.Count; i++) LogWriter.ZeroRecord(block, (int)(zeroStarts[i] - blockStart), (int)(zeroEnds[i] - zeroStarts[i]), compactMode.Value);
                zeroStarts.Clear();
                zeroEnds.Clear();
            }
            chunk.SetLength(0);
            compression.WriteBlock(block, 0, (int)size, chunk);
            chunk.Position = 0;
            chunk.CopyTo(output);
            int n = VarUInt.Write(varint, 0, (ulong)size);
            n += VarUInt.Write(varint, n, (ulong)chunk.Length);
            table.Write(varint, 0, n);
            compressedLength += chunk.Length;
            maxBlockSize = Math.Max(maxBlockSize, (int)size);
            blockCount++;
            blockStart = end;
        }

        foreach (var (start, deleted) in records)
        {
            if (start < previous || start > length) throw new ArgumentException("Record starts must be ascending and within the segment.", nameof(records));
            previous = start;
            if (deletedStart >= 0) AddZeroRange(start);
            if (start - blockStart >= targetBlockSize) WriteBlock(start);
            if (deleted && compactMode != null) deletedStart = start;
        }
        if (deletedStart >= 0) AddZeroRange(length);
        if (length > blockStart) WriteBlock(length);

        var flags = compactMode != null ? LogCompressedSegmentFlags.Compacted : LogCompressedSegmentFlags.None;
        return WriteTableAndFooter(compression, table.ToArray(), targetBlockSize, maxBlockSize, length, blockCount, compressedLength, flags, chunk, output);
    }

    private static LogCompressedSegmentFooter WriteTableAndFooter(ILogSegmentCompression compression, byte[] tableData, int targetBlockSize, int maxBlockSize,
        long length, int blockCount, long compressedLength, LogCompressedSegmentFlags flags, MemoryStream chunk, Stream output)
    {
        long tableLength = 0;
        for (int pos = 0; pos < tableData.Length; pos += compression.MaxMetadataLength)
        {
            tableLength += WriteMetadata(compression, tableData, pos, Math.Min(compression.MaxMetadataLength, tableData.Length - pos), chunk, output);
        }
        if (tableLength > int.MaxValue) throw new InvalidOperationException("The block table is too large.");

        var footer = new LogCompressedSegmentFooter(compression.CodecId, targetBlockSize, maxBlockSize, length, blockCount, compressedLength, (int)tableLength, Crc32C.Compute(tableData), flags);
        // Readers locate the footer by its fixed chunk size.
        if (WriteMetadata(compression, footer.ToBytes(), 0, LogCompressedSegmentFooter.Size, chunk, output) != compression.MetadataOverhead + LogCompressedSegmentFooter.Size)
            throw new InvalidOperationException($"Codec {compression.CodecId} does not write metadata chunks of constant overhead.");
        return footer;
    }

    /// <summary>Suffix of the temporary file a compressed segment is written to before it is renamed.</summary>
    public const string TempExtension = ".tmp";

    /// <summary>
    /// Replaces the segment file of a closed segment by its compressed version (<c>segment.*.log</c> to <c>segment.*.log.gz</c> for GZip):
    /// writes and flushes a temporary file, validates it, renames it and deletes the uncompressed file. Readers that hold the uncompressed
    /// file open keep reading it; readers opening the segment afterwards use the compressed file.
    /// </summary>
    /// <param name="indexFile">Index file of the segment; record starts are taken from it.</param>
    /// <param name="compression">Codec; null for <see cref="LogSegmentCompressions.Default"/> (Zstandard on .NET 11+, GZip otherwise).</param>
    /// <param name="targetBlockSize">Target uncompressed block size.</param>
    /// <param name="cancellationToken">Checked before each block; on cancellation the temporary file is deleted and the segment stays uncompressed.</param>
    /// <param name="compact">
    /// Zero the records of deleted entries in the compressed file, so they take almost no space (see <see cref="LogCompressedSegmentFlags.Compacted"/>
    /// and <see cref="LogMaintenancePolicy.CompactClosedSegments"/>). Entry ids and positions don't change.
    /// </param>
    /// <returns>Path of the compressed file.</returns>
    /// <remarks>
    /// Only for closed segments that are not modified concurrently. The last segment of the log is rejected: it is (or becomes, when a writer
    /// opens the log) the writer's active segment. The segment file is opened without write sharing, so this fails with an <see cref="IOException"/>
    /// while a writer holds it (on Windows; file sharing is advisory on Unix).
    /// A running <see cref="LogWriter"/> compresses its closed segments itself (see <see cref="LogMaintenancePolicy.CompressAfter"/>);
    /// calling this for a log with a running writer races with its secure deletes.
    /// </remarks>
    /// <exception cref="InvalidDataException">The index is damaged or doesn't match the segment file.</exception>
    /// <exception cref="InvalidOperationException">The segment is the last segment of the log.</exception>
    public static string CompressSegment(string indexFile, ILogSegmentCompression compression = null, int targetBlockSize = DefaultBlockSize, CancellationToken cancellationToken = default, bool compact = true)
    {
        if (indexFile == null) throw new ArgumentNullException(nameof(indexFile));
        compression ??= LogSegmentCompressions.Default;
        if (!HasLaterSegment(indexFile)) throw new InvalidOperationException($"'{indexFile}' is the last segment of the log; it can't be compressed because it is (or becomes) the writer's active segment.");
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        string compressedFile = segmentFile + compression.FileExtension;
        string tempFile = compressedFile + TempExtension;

        using (var index = LogIndexFile.Open(indexFile, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var segment = new FileStream(segmentFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan))
        {
            var header = index.Header;
            long length = segment.Length;
            try
            {
                using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024))
                {
                    try
                    {
                        Compress(segment, length, ReadRecords(index), compact ? header.Schema.HeaderMode : (LogHeaderMode?)null, output, compression, targetBlockSize, cancellationToken);
                    }
                    catch (ArgumentException e)
                    {
                        throw new InvalidDataException($"Index file '{indexFile}' doesn't match its segment file: {e.Message}", e);
                    }
                    output.Flush(true);
                    output.Position = 0;
                    using (var check = LogCompressedSegmentReader.Open(output, compression, leaveOpen: true))
                    {
                        if (check.Length != length) throw new InvalidDataException("The compressed segment has a wrong length.");
                    }
                }
                // A leftover compressed file (crash after a previous rename) is replaced; File.Replace works while readers hold it open.
                if (File.Exists(compressedFile)) File.Replace(tempFile, compressedFile, null);
                else File.Move(tempFile, compressedFile);
            }
            catch
            {
                TryDelete(tempFile);
                throw;
            }
        }
        File.Delete(segmentFile);
        return compressedFile;
    }

    internal static bool HasLaterSegment(string indexFile)
    {
        if (!LogSegmentFiles.TryParseSequence(Path.GetFileName(indexFile), out uint sequence)) throw new ArgumentException($"'{indexFile}' is not a segment index file.", nameof(indexFile));
        string directory = Path.GetDirectoryName(Path.GetFullPath(indexFile));
        foreach (var file in Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern))
        {
            if (LogSegmentFiles.TryParseSequence(Path.GetFileName(file), out uint other) && other > sequence) return true;
        }
        return false;
    }

    /// <summary>Returns the existing compressed file of <paramref name="segmentFile"/> (<c>.log</c> path) for any registered codec, or null.</summary>
    internal static string FindCompressedFile(string segmentFile)
    {
        foreach (var codec in LogSegmentCompressions.Registered)
        {
            string file = segmentFile + codec.FileExtension;
            if (File.Exists(file)) return file;
        }
        return null;
    }

    /// <summary>
    /// Opens the compressed file of <paramref name="segmentFile"/> (<c>.log</c> path) for any registered codec, sharing read, write and delete access.
    /// Returns null if none exists.
    /// </summary>
    /// <exception cref="InvalidDataException">The compressed file is damaged.</exception>
    internal static LogCompressedSegmentReader TryOpenFile(string segmentFile)
    {
        foreach (var codec in LogSegmentCompressions.Registered)
        {
            FileStream stream;
            try
            {
                // bufferSize 1: the reader reads exact-sized footer, table and blocks.
                stream = new FileStream(segmentFile + codec.FileExtension, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            try
            {
                return LogCompressedSegmentReader.Open(stream, codec);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        return null;
    }

    /// <summary>Modifies one record of a decompressed block in place.</summary>
    /// <param name="block">Uncompressed block data.</param>
    /// <param name="offset">Start of the record in <paramref name="block"/>.</param>
    /// <param name="length">Length of the record.</param>
    internal delegate void RecordModifier(byte[] block, int offset, int length);

    /// <summary>
    /// Rewrites a compressed segment file with modified records (used by secure delete): only blocks containing one of the records are
    /// decompressed, modified and recompressed, all other blocks are copied unchanged. The result is written to a temporary file, validated and
    /// atomically replaces the original; readers that have the original open keep reading it. Uncompressed sizes don't change.
    /// </summary>
    /// <param name="compressedFile">The compressed segment file.</param>
    /// <param name="starts">Ascending uncompressed start positions of the records.</param>
    /// <param name="ends">Uncompressed end positions of the records; clamped to the end of the block containing the start.</param>
    /// <param name="modify">Called once per record.</param>
    /// <returns>Number of rewritten blocks; 0 if no record lies within the file (the file is not rewritten).</returns>
    /// <exception cref="InvalidDataException">The file or an affected block is damaged.</exception>
    internal static int RewriteRecords(string compressedFile, IReadOnlyList<long> starts, IReadOnlyList<long> ends, RecordModifier modify)
    {
        string tempFile = compressedFile + TempExtension;
        int rewritten = 0;
        try
        {
            using (var input = new FileStream(compressedFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
            using (var reader = LogCompressedSegmentReader.Open(input, leaveOpen: true))
            {
                var compression = reader.Compression;
                var footer = reader.Footer;
                int r = 0;
                while (r < starts.Count && starts[r] < 0) r++;
                if (r == starts.Count || starts[r] >= reader.Length) return 0;

                using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024))
                {
                    var table = new MemoryStream();
                    var chunk = new MemoryStream();
                    var varint = new byte[2 * VarUInt.MaxSize];
                    byte[] block = null;
                    byte[] raw = null;
                    long compressedLength = 0;
                    for (int b = 0; b < reader.BlockCount; b++)
                    {
                        long blockStart = reader.GetBlockStart(b);
                        int blockLength = reader.GetBlockLength(b);
                        long blockEnd = blockStart + blockLength;
                        long compressedSize;
                        if (r < starts.Count && starts[r] < blockEnd)
                        {
                            block ??= new byte[footer.MaxBlockSize];
                            reader.DecodeBlock(b, block);
                            for (; r < starts.Count && starts[r] < blockEnd; r++)
                            {
                                long end = Math.Min(ends[r], blockEnd);
                                if (end > starts[r]) modify(block, (int)(starts[r] - blockStart), (int)(end - starts[r]));
                            }
                            chunk.SetLength(0);
                            compression.WriteBlock(block, 0, blockLength, chunk);
                            chunk.Position = 0;
                            chunk.CopyTo(output);
                            compressedSize = chunk.Length;
                            rewritten++;
                        }
                        else
                        {
                            int size = reader.GetCompressedBlockLength(b);
                            if (raw == null || raw.Length < size) raw = new byte[size];
                            input.Position = reader.GetCompressedBlockStart(b);
                            ReadExactly(input, raw, size);
                            output.Write(raw, 0, size);
                            compressedSize = size;
                        }
                        int n = VarUInt.Write(varint, 0, (ulong)blockLength);
                        n += VarUInt.Write(varint, n, (ulong)compressedSize);
                        table.Write(varint, 0, n);
                        compressedLength += compressedSize;
                    }
                    WriteTableAndFooter(compression, table.ToArray(), footer.TargetBlockSize, footer.MaxBlockSize, footer.UncompressedLength, footer.BlockCount, compressedLength, footer.Flags, chunk, output);
                    output.Flush(true);
                    output.Position = 0;
                    using (var check = LogCompressedSegmentReader.Open(output, compression, leaveOpen: true))
                    {
                        if (check.Length != reader.Length || check.BlockCount != reader.BlockCount) throw new InvalidDataException("The rewritten segment does not match the original.");
                    }
                }
            }
            // Atomic on all platforms, also while readers hold the original open (they share delete access).
            File.Replace(tempFile, compressedFile, null);
            return rewritten;
        }
        catch
        {
            TryDelete(tempFile);
            throw;
        }
    }

    private static IEnumerable<(long Start, bool Deleted)> ReadRecords(LogIndexFile index)
    {
        var schema = index.Schema;
        int recordSize = schema.RecordSize;
        int chunkRecords = Math.Max(1, 64 * 1024 / recordSize);
        var buffer = new byte[chunkRecords * recordSize];
        long count = index.Count;
        for (long done = 0; done < count;)
        {
            int n = (int)Math.Min(chunkRecords, count - done);
            index.ReadRecords(done, n, buffer);
            for (int i = 0; i < n; i++)
            {
                int offset = i * recordSize;
                yield return ((long)LogIndexRecordCodec.ReadPosition(schema, buffer, offset), (LogIndexRecordCodec.ReadFlags(schema, buffer, offset) & LogReservedFlags.Deleted) != 0);
            }
            done += n;
        }
    }

    internal static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static long WriteMetadata(ILogSegmentCompression compression, byte[] data, int offset, int count, MemoryStream chunk, Stream output)
    {
        chunk.SetLength(0);
        compression.WriteMetadata(data, offset, count, chunk);
        chunk.Position = 0;
        chunk.CopyTo(output);
        return chunk.Length;
    }

    internal static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n <= 0) throw new EndOfStreamException($"The stream ended after {total} of {count} bytes.");
            total += n;
        }
    }
}

/// <summary>
/// Random access to the uncompressed content of a compressed segment file (see <see cref="LogCompressedSegment"/>): a read decompresses only the
/// blocks it touches. The last decompressed block is cached. Thread-safe.
/// </summary>
public sealed class LogCompressedSegmentReader : IDisposable
{
    private readonly Stream stream;
    private readonly bool leaveOpen;
    // Uncompressed / compressed start of each block; the extra last element is the end.
    private readonly long[] blockStarts;
    private readonly long[] compressedStarts;
    private readonly MicroLock readLock = new MicroLock();
    private byte[] compressedBuffer;
    private byte[] cachedBlock;
    private int cachedIndex = -1;
    private bool disposed;

    private LogCompressedSegmentReader(Stream stream, bool leaveOpen, ILogSegmentCompression compression, LogCompressedSegmentFooter footer, long[] blockStarts, long[] compressedStarts)
    {
        this.stream = stream;
        this.leaveOpen = leaveOpen;
        Compression = compression;
        Footer = footer;
        this.blockStarts = blockStarts;
        this.compressedStarts = compressedStarts;
    }

    /// <summary>Codec of the file.</summary>
    public ILogSegmentCompression Compression { get; }

    /// <summary>Footer of the file.</summary>
    public LogCompressedSegmentFooter Footer { get; }

    /// <summary>Length of the uncompressed content.</summary>
    public long Length => Footer.UncompressedLength;

    /// <summary>Number of blocks.</summary>
    public int BlockCount => Footer.BlockCount;

    /// <summary>Uncompressed start position of block <paramref name="block"/>.</summary>
    public long GetBlockStart(int block) => blockStarts[CheckBlock(block)];

    /// <summary>Uncompressed length of block <paramref name="block"/>.</summary>
    public int GetBlockLength(int block) => (int)(blockStarts[CheckBlock(block) + 1] - blockStarts[block]);

    /// <summary>Compressed length of block <paramref name="block"/>.</summary>
    public int GetCompressedBlockLength(int block) => (int)(compressedStarts[CheckBlock(block) + 1] - compressedStarts[block]);

    internal long GetCompressedBlockStart(int block) => compressedStarts[CheckBlock(block)];

    /// <summary>Decompresses block <paramref name="block"/> into <paramref name="destination"/> (at least <see cref="GetBlockLength"/> bytes), bypassing the cache.</summary>
    internal void DecodeBlock(int block, byte[] destination)
    {
        using (readLock.Lock())
        {
            if (disposed) throw new ObjectDisposedException(nameof(LogCompressedSegmentReader));
            int compressedLength = GetCompressedBlockLength(block);
            if (compressedBuffer == null || compressedBuffer.Length < compressedLength) compressedBuffer = new byte[compressedLength];
            stream.Position = compressedStarts[block];
            LogCompressedSegment.ReadExactly(stream, compressedBuffer, compressedLength);
            Compression.ReadBlock(compressedBuffer, 0, compressedLength, destination, 0, GetBlockLength(block));
        }
    }

    /// <summary>Returns the block containing uncompressed position <paramref name="position"/>, or -1 if it is outside the content.</summary>
    public int FindBlock(long position)
    {
        if (position < 0 || position >= Length) return -1;
        int low = 0, high = BlockCount - 1;
        while (low < high)
        {
            int mid = (low + high + 1) >> 1;
            if (blockStarts[mid] <= position) low = mid;
            else high = mid - 1;
        }
        return low;
    }

    /// <summary>
    /// Opens a compressed segment file and validates its footer and block table. The codec is resolved by the footer's codec id
    /// from <see cref="LogSegmentCompressions"/>.
    /// </summary>
    /// <param name="stream">Readable, seekable stream of the compressed file.</param>
    /// <param name="leaveOpen">Keep <paramref name="stream"/> open when the reader is disposed.</param>
    /// <exception cref="InvalidDataException">The file is damaged, or its codec is unknown.</exception>
    public static LogCompressedSegmentReader Open(Stream stream, bool leaveOpen = false) => Open(stream, null, leaveOpen);

    /// <summary>Opens a compressed segment file written with <paramref name="compression"/> and validates its footer and block table.</summary>
    /// <param name="stream">Readable, seekable stream of the compressed file.</param>
    /// <param name="compression">Codec of the file; null resolves it by the footer's codec id from <see cref="LogSegmentCompressions"/>.</param>
    /// <param name="leaveOpen">Keep <paramref name="stream"/> open when the reader is disposed.</param>
    /// <exception cref="InvalidDataException">The file is damaged, or written by another codec.</exception>
    public static LogCompressedSegmentReader Open(Stream stream, ILogSegmentCompression compression, bool leaveOpen = false)
    {
        if (stream == null) throw new ArgumentNullException(nameof(stream));
        if (!stream.CanRead || !stream.CanSeek) throw new ArgumentException("The stream must be readable and seekable.", nameof(stream));

        long fileLength = stream.Length;
        var footer = ReadFooter(stream, fileLength, ref compression);
        int metadataOverhead = compression.MetadataOverhead;
        if (footer.TableOffset + footer.TableLength != fileLength - (metadataOverhead + LogCompressedSegmentFooter.Size))
            throw new InvalidDataException("The block table position does not match the file length.");

        var tableChunks = new byte[footer.TableLength];
        stream.Position = footer.TableOffset;
        LogCompressedSegment.ReadExactly(stream, tableChunks, tableChunks.Length);
        var table = new MemoryStream();
        for (int pos = 0; pos < tableChunks.Length;)
        {
            if (!compression.TryReadMetadata(tableChunks, pos, tableChunks.Length - pos, out int dataOffset, out int dataLength, out int chunkLength))
                throw new InvalidDataException("Invalid block table chunk.");
            table.Write(tableChunks, dataOffset, dataLength);
            pos += chunkLength;
        }
        var tableData = table.ToArray();
        if (Crc32C.Compute(tableData) != footer.TableCrc) throw new InvalidDataException("Checksum mismatch in the block table.");
        // Each block takes at least two bytes, so a corrupt count can't cause a huge allocation.
        if (footer.BlockCount > tableData.Length / 2) throw new InvalidDataException("The block count exceeds the block table.");

        var blockStarts = new long[footer.BlockCount + 1];
        var compressedStarts = new long[footer.BlockCount + 1];
        int read = 0;
        for (int i = 0; i < footer.BlockCount; i++)
        {
            ulong size = ReadVarUInt(tableData, ref read);
            ulong compressedSize = ReadVarUInt(tableData, ref read);
            if (size == 0 || size > (ulong)footer.MaxBlockSize || compressedSize == 0 || compressedSize > int.MaxValue)
                throw new InvalidDataException($"Invalid size of block {i}.");
            blockStarts[i + 1] = blockStarts[i] + (long)size;
            compressedStarts[i + 1] = compressedStarts[i] + (long)compressedSize;
            if (blockStarts[i + 1] > footer.UncompressedLength || compressedStarts[i + 1] > footer.TableOffset)
                throw new InvalidDataException("The blocks exceed the file.");
        }
        if (read != tableData.Length || blockStarts[footer.BlockCount] != footer.UncompressedLength || compressedStarts[footer.BlockCount] != footer.TableOffset)
            throw new InvalidDataException("The block table does not match the footer.");
        return new LogCompressedSegmentReader(stream, leaveOpen, compression, footer, blockStarts, compressedStarts);
    }

    private static LogCompressedSegmentFooter ReadFooter(Stream stream, long fileLength, ref ILogSegmentCompression compression)
    {
        // The footer chunk size depends on the codec; with an unknown codec, try all registered ones.
        var candidates = compression != null ? new[] { compression } : LogSegmentCompressions.Registered;
        foreach (var candidate in candidates)
        {
            int chunkSize = candidate.MetadataOverhead + LogCompressedSegmentFooter.Size;
            if (fileLength < chunkSize) continue;
            var buffer = new byte[chunkSize];
            stream.Position = fileLength - chunkSize;
            LogCompressedSegment.ReadExactly(stream, buffer, chunkSize);
            if (!candidate.TryReadMetadata(buffer, 0, chunkSize, out int dataOffset, out int dataLength, out int chunkLength) || chunkLength != chunkSize) continue;
            var footer = LogCompressedSegmentFooter.Parse(buffer, dataOffset, dataLength);
            if (footer.CodecId != candidate.CodecId) throw new InvalidDataException($"The file was compressed with codec {footer.CodecId}, not {candidate.CodecId}.");
            compression = candidate;
            return footer;
        }
        throw new InvalidDataException(compression != null ? $"No valid footer of codec {compression.CodecId} found." : "No valid footer of a registered codec found.");
    }

    private static ulong ReadVarUInt(byte[] data, ref int position)
    {
        int n = VarUInt.TryRead(data, position, data.Length - position, out ulong value);
        if (n <= 0) throw new InvalidDataException("Invalid block table entry.");
        position += n;
        return value;
    }

    /// <summary>
    /// Reads up to <paramref name="count"/> bytes of the uncompressed content starting at <paramref name="position"/>.
    /// Returns fewer bytes only at the end of the content.
    /// </summary>
    /// <exception cref="InvalidDataException">A block is damaged.</exception>
    public int Read(long position, byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        using (readLock.Lock())
        {
            if (disposed) throw new ObjectDisposedException(nameof(LogCompressedSegmentReader));
            int total = 0;
            while (total < count)
            {
                int block = FindBlock(position + total);
                if (block < 0) break;
                LoadBlock(block);
                int inBlock = (int)(position + total - blockStarts[block]);
                int n = Math.Min(count - total, (int)(blockStarts[block + 1] - blockStarts[block]) - inBlock);
                Buffer.BlockCopy(cachedBlock, inBlock, buffer, offset + total, n);
                total += n;
            }
            return total;
        }
    }

    // Must be called under readLock.
    private void LoadBlock(int block)
    {
        if (block == cachedIndex) return;
        int compressedLength = (int)(compressedStarts[block + 1] - compressedStarts[block]);
        if (compressedBuffer == null || compressedBuffer.Length < compressedLength) compressedBuffer = new byte[compressedLength];
        cachedBlock ??= new byte[Footer.MaxBlockSize];
        // Invalidate first: a failed read must not leave a partly overwritten block marked as cached.
        cachedIndex = -1;
        stream.Position = compressedStarts[block];
        LogCompressedSegment.ReadExactly(stream, compressedBuffer, compressedLength);
        Compression.ReadBlock(compressedBuffer, 0, compressedLength, cachedBlock, 0, (int)(blockStarts[block + 1] - blockStarts[block]));
        cachedIndex = block;
    }

    private int CheckBlock(int block)
    {
        if (block < 0 || block >= BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        return block;
    }

    /// <summary>Releases the stream unless it was opened with <c>leaveOpen</c>.</summary>
    public void Dispose()
    {
        using (readLock.Lock())
        {
            if (disposed) return;
            disposed = true;
            if (!leaveOpen) stream.Dispose();
        }
    }
}

/// <summary>Read-only, seekable stream over the uncompressed content of a compressed segment; owns the reader.</summary>
internal sealed class LogCompressedSegmentStream : Stream
{
    private readonly LogCompressedSegmentReader reader;
    private long position;

    public LogCompressedSegmentStream(LogCompressedSegmentReader reader) => this.reader = reader;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => reader.Length;

    public override long Position
    {
        get => position;
        set => position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = reader.Read(position, buffer, offset, count);
        position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin == SeekOrigin.Begin ? offset : origin == SeekOrigin.Current ? position + offset : Length + offset;
        return position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) reader.Dispose();
        base.Dispose(disposing);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Block-wise compression of the index file (<c>.idx</c>) of a closed segment (see <see cref="LogMaintenancePolicy.CompressIndex"/>). Pays off most
/// for many small entries, whose fixed-size index records can be larger than their compressed payloads.
/// </summary>
/// <remarks>
/// The compressed index replaces the index file under the same name. Layout: index header (<see cref="LogIndexFileHeader.CompressedRecords"/> set) |
/// descriptor (48 B) | deleted bitmap (1 bit per record, LSB first; deletes set bits in place) | compressed blocks | block table.
/// A block holds a fixed number of records (power of two; the last block may hold fewer). Before compression with the codec, the time offsets
/// and positions are delta-encoded (each minus its predecessor in the block, wrapping) and the bytes are shuffled (byte b of record i at
/// b * n + i), so equal and slowly changing columns compress well. The block table holds per block the u32 compressed size and the block's
/// first record (unencoded), so binary searches by time or monotonic field decode only one block.
/// </remarks>
public static class LogCompressedIndex
{
    /// <summary>Size of the descriptor following the index header.</summary>
    public const int DescriptorSize = 48;

    /// <summary>Descriptor magic <c>"FLXC"</c> as little-endian u32.</summary>
    public const uint DescriptorMagic = 0x43584C46;

    /// <summary>Current descriptor format version.</summary>
    public const byte CurrentVersion = 1;

    /// <summary>Target uncompressed block size; records per block is the largest power of two that fits (at least 1).</summary>
    /// <remarks>
    /// Smaller than the segment block size: point reads and binary searches decode a whole index block, and decoding (decompression plus
    /// unshuffle) takes about as long as for the segment block. 16 KiB keeps point reads close to those with an uncompressed index for
    /// slightly lower compression (see <c>LogReaderIndexCompressionBenchmark</c>).
    /// </remarks>
    public const int TargetBlockSize = 16 * 1024;

    /// <summary>Largest number of records per block (also bounds the block buffer size for corrupt descriptors).</summary>
    public const int MaxRecordsPerBlock = 1 << 20;

    /// <summary>Records per block used for a record size: the largest power of two whose block fits <see cref="TargetBlockSize"/>, at least 1.</summary>
    public static int GetRecordsPerBlock(int recordSize)
    {
        if (recordSize <= 0) throw new ArgumentOutOfRangeException(nameof(recordSize));
        int n = 1;
        while (n < MaxRecordsPerBlock && (long)n * 2 * recordSize <= TargetBlockSize) n *= 2;
        return n;
    }

    /// <summary>
    /// Replaces the index file of a closed segment by its compressed version: writes and flushes a temporary file (<c>.idx.tmp</c>), verifies it
    /// by decoding all blocks and atomically replaces the index file. Readers that have the uncompressed index open keep reading it until they
    /// refresh their segment list (see <see cref="LogReader.SegmentListRefreshInterval"/>); readers opening the segment afterwards use the
    /// compressed index. Entry ids, positions and zone maps don't change.
    /// </summary>
    /// <param name="indexFile">Index file of the segment.</param>
    /// <param name="compression">Codec; null for <see cref="LogSegmentCompressions.Default"/>.</param>
    /// <param name="cancellationToken">Checked before each block; on cancellation the temporary file is deleted and the index stays uncompressed.</param>
    /// <param name="recordsPerBlock">
    /// Records per compressed block, a power of two up to <see cref="MaxRecordsPerBlock"/>; 0 (default) for <see cref="GetRecordsPerBlock"/>.
    /// Larger blocks compress better, smaller ones make point reads and binary searches cheaper.
    /// </param>
    /// <returns>False if the index is already compressed or has no records (it is left unchanged).</returns>
    /// <remarks>
    /// Only for closed segments that are not modified concurrently: the last segment of the log is rejected (see
    /// <see cref="LogCompressedSegment.CompressSegment"/>). A running <see cref="LogWriter"/> compresses the indexes of its closed segments itself
    /// (see <see cref="LogMaintenancePolicy.CompressIndex"/>); calling this for a log with a running writer races with its deletes.
    /// </remarks>
    /// <exception cref="InvalidDataException">The index is damaged.</exception>
    /// <exception cref="InvalidOperationException">The segment is the last segment of the log.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="recordsPerBlock"/> is invalid.</exception>
    public static bool CompressIndex(string indexFile, ILogSegmentCompression compression = null, int recordsPerBlock = 0, CancellationToken cancellationToken = default)
    {
        if (indexFile == null) throw new ArgumentNullException(nameof(indexFile));
        if (recordsPerBlock < 0 || recordsPerBlock > MaxRecordsPerBlock || (recordsPerBlock & (recordsPerBlock - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(recordsPerBlock), $"Must be 0 or a power of two up to {MaxRecordsPerBlock}.");
        if (!LogCompressedSegment.HasLaterSegment(indexFile)) throw new InvalidOperationException($"'{indexFile}' is the last segment of the log; its index can't be compressed because it is (or becomes) the writer's active segment.");
        compression ??= LogSegmentCompressions.Default;
        string tempFile = indexFile + LogCompressedSegment.TempExtension;
        try
        {
            using (var index = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan))
            {
                var header = LogIndexFileHeader.Read(index);
                if (header.CompressedRecords) return false;
                long headerSize = index.Position;
                long count = (index.Length - headerSize) / header.Schema.RecordSize;
                if (count == 0) return false;
                if (count > uint.MaxValue) throw new InvalidDataException($"Index file '{indexFile}' has too many records.");
                if (recordsPerBlock == 0) recordsPerBlock = GetRecordsPerBlock(header.Schema.RecordSize);

                using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024))
                {
                    var blockCrcs = Write(header, index, count, output, compression, recordsPerBlock, cancellationToken);
                    output.Flush(true);
                    Verify(output, count, blockCrcs);
                }
            }
            // Atomic on all platforms, also while readers hold the original open (they share delete access).
            File.Replace(tempFile, indexFile, null);
            return true;
        }
        catch
        {
            LogCompressedSegment.TryDelete(tempFile);
            throw;
        }
    }

    // Writes the compressed index of the count records following the header in source; returns the CRC-32C of each block's records.
    private static List<uint> Write(LogIndexFileHeader header, Stream source, long count, Stream output, ILogSegmentCompression compression, int recordsPerBlock,
        CancellationToken cancellationToken)
    {
        var schema = header.Schema;
        int recordSize = schema.RecordSize;
        long headerSize = source.Position;
        header.CompressedRecords = true;
        var headerBytes = header.ToBytes();
        if (headerBytes.Length != headerSize) throw new InvalidDataException("Index header size changed unexpectedly.");
        output.Write(headerBytes, 0, headerBytes.Length);
        var descriptorBytes = new byte[DescriptorSize];
        output.Write(descriptorBytes, 0, descriptorBytes.Length);
        var bitmap = new byte[(int)((count + 7) / 8)];
        output.Write(bitmap, 0, bitmap.Length);

        int blockCount = (int)((count + recordsPerBlock - 1) / recordsPerBlock);
        int maxRecords = (int)Math.Min(recordsPerBlock, count);
        var rows = new byte[maxRecords * recordSize];
        var encoded = new byte[rows.Length];
        var chunk = new MemoryStream();
        var table = new byte[(long)blockCount * (4 + recordSize)];
        var blockCrcs = new List<uint>(blockCount);
        for (int b = 0; b < blockCount; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long first = (long)b * recordsPerBlock;
            int n = (int)Math.Min(recordsPerBlock, count - first);
            int length = n * recordSize;
            try
            {
                LogCompressedSegment.ReadExactly(source, rows, length);
            }
            catch (EndOfStreamException e)
            {
                throw new InvalidDataException("The index file was truncated while it was compressed.", e);
            }
            blockCrcs.Add(Crc32C.Compute(rows, 0, length));
            for (int i = 0; i < n; i++)
            {
                if ((LogIndexRecordCodec.ReadFlags(schema, rows, i * recordSize) & LogReservedFlags.Deleted) == 0) continue;
                long record = first + i;
                bitmap[record >> 3] |= (byte)(1 << (int)(record & 7));
            }
            int tableEntry = b * (4 + recordSize);
            Buffer.BlockCopy(rows, 0, table, tableEntry + 4, recordSize);
            Encode(schema, rows, n, encoded);
            chunk.SetLength(0);
            compression.WriteBlock(encoded, 0, length, chunk);
            if (chunk.Length > int.MaxValue) throw new InvalidOperationException("A compressed index block is too large.");
            LittleEndian.WriteUInt32(table, tableEntry, (uint)chunk.Length);
            chunk.Position = 0;
            chunk.CopyTo(output);
        }

        long tableOffset = output.Position;
        output.Write(table, 0, table.Length);

        LittleEndian.WriteUInt32(descriptorBytes, 0, DescriptorMagic);
        descriptorBytes[4] = CurrentVersion;
        LittleEndian.WriteUInt16(descriptorBytes, 6, compression.CodecId);
        LittleEndian.WriteUInt32(descriptorBytes, 8, (uint)recordsPerBlock);
        LittleEndian.WriteUInt32(descriptorBytes, 12, (uint)blockCount);
        LittleEndian.WriteUInt64(descriptorBytes, 16, (ulong)count);
        LittleEndian.WriteUInt64(descriptorBytes, 24, (ulong)tableOffset);
        LittleEndian.WriteUInt32(descriptorBytes, 32, (uint)table.Length);
        LittleEndian.WriteUInt32(descriptorBytes, 36, Crc32C.Compute(table));
        LittleEndian.WriteUInt32(descriptorBytes, 44, Crc32C.Compute(descriptorBytes, 0, 44));
        output.Position = headerSize;
        output.Write(descriptorBytes, 0, descriptorBytes.Length);
        output.Write(bitmap, 0, bitmap.Length);
        return blockCrcs;
    }

    private static void Verify(FileStream output, long count, List<uint> blockCrcs)
    {
        output.Position = 0;
        var header = LogIndexFileHeader.Read(output);
        var reader = LogCompressedIndexReader.Open(header, output.Position, output.Length, LogFileReader.ForStream(output));
        if (reader.Count != count || reader.BlockCount != blockCrcs.Count) throw new InvalidDataException("The compressed index does not match the original.");
        var rows = new byte[reader.RecordsPerBlock * header.Schema.RecordSize];
        for (int b = 0; b < reader.BlockCount; b++)
        {
            int n = reader.DecodeBlock(b, rows);
            if (Crc32C.Compute(rows, 0, n * header.Schema.RecordSize) != blockCrcs[b]) throw new InvalidDataException($"Block {b} of the compressed index does not match the original.");
        }
    }

    /// <summary>
    /// Encodes <paramref name="n"/> records of <paramref name="rows"/> into <paramref name="output"/>: delta of time offsets and positions, then
    /// byte shuffle. <paramref name="rows"/> is modified.
    /// </summary>
    internal static void Encode(LogIndexSchema schema, byte[] rows, int n, byte[] output)
    {
        int recordSize = schema.RecordSize;
        bool widePosition = schema.PositionSize == LogPositionSize.Bytes8;
        for (int i = n - 1; i > 0; i--)
        {
            int offset = i * recordSize;
            int previous = offset - recordSize;
            LittleEndian.WriteUInt32(rows, offset, unchecked(LittleEndian.ReadUInt32(rows, offset) - LittleEndian.ReadUInt32(rows, previous)));
            if (widePosition)
            {
                LittleEndian.WriteUInt64(rows, offset + LogIndexSchema.TimeSize,
                    unchecked(LittleEndian.ReadUInt64(rows, offset + LogIndexSchema.TimeSize) - LittleEndian.ReadUInt64(rows, previous + LogIndexSchema.TimeSize)));
            }
            else
            {
                LittleEndian.WriteUInt32(rows, offset + LogIndexSchema.TimeSize,
                    unchecked(LittleEndian.ReadUInt32(rows, offset + LogIndexSchema.TimeSize) - LittleEndian.ReadUInt32(rows, previous + LogIndexSchema.TimeSize)));
            }
        }
        for (int b = 0; b < recordSize; b++)
        {
            int target = b * n;
            for (int i = 0, source = b; i < n; i++, source += recordSize) output[target + i] = rows[source];
        }
    }

    /// <summary>Reverses <see cref="Encode"/>: restores <paramref name="n"/> records from <paramref name="encoded"/> into <paramref name="rows"/>.</summary>
    internal static void Decode(LogIndexSchema schema, byte[] encoded, int n, byte[] rows)
    {
        if (n <= 0) return;
        int recordSize = schema.RecordSize;
        int length = n * recordSize;
        if (encoded.Length < length || rows.Length < length) throw new ArgumentException("The buffers are too small for the records.");
        bool widePosition = schema.PositionSize == LogPositionSize.Bytes8;
        if (!BitConverter.IsLittleEndian)
        {
            DecodeBytewise(encoded, n, recordSize, widePosition, rows);
            return;
        }
        // Hot path of compressed index reads (every block decode): unchecked refs, bounds validated above.
        ref byte source = ref encoded[0];
        ref byte target = ref rows[0];
        for (int b = 0; b < recordSize; b++)
        {
            ref byte column = ref Unsafe.Add(ref source, b * n);
            ref byte row = ref Unsafe.Add(ref target, b);
            for (int i = 0, offset = 0; i < n; i++, offset += recordSize) Unsafe.Add(ref row, offset) = Unsafe.Add(ref column, i);
        }
        uint time = Unsafe.ReadUnaligned<uint>(ref target);
        ref byte positions = ref Unsafe.Add(ref target, LogIndexSchema.TimeSize);
        if (widePosition)
        {
            ulong position = Unsafe.ReadUnaligned<ulong>(ref positions);
            for (int offset = recordSize; offset < length; offset += recordSize)
            {
                time += Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref target, offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, offset), time);
                position += Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref positions, offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref positions, offset), position);
            }
        }
        else
        {
            uint position = Unsafe.ReadUnaligned<uint>(ref positions);
            for (int offset = recordSize; offset < length; offset += recordSize)
            {
                time += Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref target, offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, offset), time);
                position += Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref positions, offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref positions, offset), position);
            }
        }
    }

    private static void DecodeBytewise(byte[] encoded, int n, int recordSize, bool widePosition, byte[] rows)
    {
        for (int b = 0; b < recordSize; b++)
        {
            int source = b * n;
            for (int i = 0, target = b; i < n; i++, target += recordSize) rows[target] = encoded[source + i];
        }
        for (int i = 1; i < n; i++)
        {
            int offset = i * recordSize;
            int previous = offset - recordSize;
            LittleEndian.WriteUInt32(rows, offset, unchecked(LittleEndian.ReadUInt32(rows, offset) + LittleEndian.ReadUInt32(rows, previous)));
            if (widePosition)
            {
                LittleEndian.WriteUInt64(rows, offset + LogIndexSchema.TimeSize,
                    unchecked(LittleEndian.ReadUInt64(rows, offset + LogIndexSchema.TimeSize) + LittleEndian.ReadUInt64(rows, previous + LogIndexSchema.TimeSize)));
            }
            else
            {
                LittleEndian.WriteUInt32(rows, offset + LogIndexSchema.TimeSize,
                    unchecked(LittleEndian.ReadUInt32(rows, offset + LogIndexSchema.TimeSize) + LittleEndian.ReadUInt32(rows, previous + LogIndexSchema.TimeSize)));
            }
        }
    }
}

/// <summary>Positioned reads of a file: reads up to <paramref name="count"/> bytes at <paramref name="fileOffset"/>; fewer only at the end of the file.</summary>
internal delegate int LogFileReadAt(long fileOffset, byte[] buffer, int offset, int count);

internal static class LogFileReader
{
    /// <summary>Positioned reads through a stream's position; callers serialize access.</summary>
    public static LogFileReadAt ForStream(Stream stream) => (fileOffset, buffer, offset, count) =>
    {
        stream.Position = fileOffset;
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    };
}

/// <summary>
/// Random access to the records of a compressed index (see <see cref="LogCompressedIndex"/>): reads decode the blocks they touch (the last two decoded
/// blocks are cached) and apply the deleted bitmap, which is read fresh on every read, so deletes become visible immediately. Thread-safe; reads are
/// serialized. Doesn't own the file.
/// </summary>
internal sealed class LogCompressedIndexReader
{
    private readonly LogFileReadAt readAt;
    private readonly LogIndexSchema schema;
    private readonly int recordSize;
    private readonly int blockShift;
    // Absolute compressed start of each block; the extra last element is the table offset.
    private readonly long[] blockStarts;
    private readonly MicroLock readLock = new MicroLock();
    private byte[] compressedBuffer;
    private byte[] encodedBuffer;
    // Two decoded blocks (most recent in slot 0): range queries search the block of the lower bound, then of the upper bound, then scan
    // from the first to the second; one cached block would decode both twice.
    private byte[] cachedBlock0, cachedBlock1;
    private int cachedIndex0 = -1, cachedIndex1 = -1;
    private byte[] bitmapBuffer;

    private LogCompressedIndexReader(LogFileReadAt readAt, LogIndexSchema schema, ILogSegmentCompression compression, int recordsPerBlock, long count,
        long bitmapOffset, long[] blockStarts, byte[] keys)
    {
        this.readAt = readAt;
        this.schema = schema;
        recordSize = schema.RecordSize;
        Compression = compression;
        RecordsPerBlock = recordsPerBlock;
        while ((1 << blockShift) < recordsPerBlock) blockShift++;
        Count = count;
        BitmapOffset = bitmapOffset;
        this.blockStarts = blockStarts;
        Keys = keys;
    }

    /// <summary>Codec of the blocks.</summary>
    public ILogSegmentCompression Compression { get; }

    /// <summary>Number of records.</summary>
    public long Count { get; }

    /// <summary>Records per block (power of two); the last block may hold fewer.</summary>
    public int RecordsPerBlock { get; }

    /// <summary>Number of blocks.</summary>
    public int BlockCount => blockStarts.Length - 1;

    /// <summary>File offset of the deleted bitmap.</summary>
    public long BitmapOffset { get; }

    /// <summary>First record of each block (unencoded, without deleted bitmap), <see cref="LogIndexSchema.RecordSize"/> bytes per block.</summary>
    public byte[] Keys { get; }

    /// <summary>Index of the block containing record <paramref name="record"/>.</summary>
    public int GetBlock(long record) => (int)(record >> blockShift);

    /// <summary>Index of the first record of block <paramref name="block"/>.</summary>
    public long GetBlockStart(int block) => (long)block << blockShift;

    /// <summary>Opens a compressed index; validates descriptor and block table.</summary>
    /// <param name="header">Header of the file (with <see cref="LogIndexFileHeader.CompressedRecords"/>).</param>
    /// <param name="headerSize">Size of the header; the descriptor follows it.</param>
    /// <param name="fileLength">Length of the file.</param>
    /// <param name="readAt">Positioned reads of the file.</param>
    /// <exception cref="InvalidDataException">The file is damaged, or its codec is unknown.</exception>
    public static LogCompressedIndexReader Open(LogIndexFileHeader header, long headerSize, long fileLength, LogFileReadAt readAt)
    {
        if (!header.CompressedRecords) throw new InvalidDataException("The index records are not compressed.");
        var schema = header.Schema;
        int recordSize = schema.RecordSize;
        var d = new byte[LogCompressedIndex.DescriptorSize];
        if (readAt(headerSize, d, 0, d.Length) != d.Length) throw new InvalidDataException("The compressed index descriptor is truncated.");
        if (LittleEndian.ReadUInt32(d, 0) != LogCompressedIndex.DescriptorMagic) throw new InvalidDataException("Invalid compressed index descriptor magic.");
        if (LittleEndian.ReadUInt32(d, 44) != Crc32C.Compute(d, 0, 44)) throw new InvalidDataException("Checksum mismatch in the compressed index descriptor.");
        if (d[4] != LogCompressedIndex.CurrentVersion) throw new InvalidDataException($"Unsupported compressed index version {d[4]}.");
        if (d[5] != 0 || LittleEndian.ReadUInt32(d, 40) != 0) throw new InvalidDataException("Unsupported compressed index settings.");
        ushort codecId = LittleEndian.ReadUInt16(d, 6);
        if (!LogSegmentCompressions.TryGet(codecId, out var compression)) throw new InvalidDataException($"The index was compressed with unknown codec {codecId}.");
        uint recordsPerBlock = LittleEndian.ReadUInt32(d, 8);
        uint blockCount = LittleEndian.ReadUInt32(d, 12);
        ulong count = LittleEndian.ReadUInt64(d, 16);
        ulong tableOffset = LittleEndian.ReadUInt64(d, 24);
        uint tableLength = LittleEndian.ReadUInt32(d, 32);
        if (recordsPerBlock == 0 || recordsPerBlock > LogCompressedIndex.MaxRecordsPerBlock || (recordsPerBlock & (recordsPerBlock - 1)) != 0 ||
            (long)recordsPerBlock * recordSize > int.MaxValue || count == 0 || count > uint.MaxValue ||
            blockCount != (count + recordsPerBlock - 1) / recordsPerBlock || tableLength != (ulong)blockCount * (ulong)(4 + recordSize) ||
            tableOffset > (ulong)fileLength || tableOffset + tableLength != (ulong)fileLength)
            throw new InvalidDataException("Invalid compressed index descriptor values.");

        long bitmapOffset = headerSize + LogCompressedIndex.DescriptorSize;
        long blocksOffset = bitmapOffset + (long)((count + 7) / 8);
        var table = new byte[tableLength];
        if (readAt((long)tableOffset, table, 0, table.Length) != table.Length) throw new InvalidDataException("The compressed index block table is truncated.");
        if (Crc32C.Compute(table) != LittleEndian.ReadUInt32(d, 36)) throw new InvalidDataException("Checksum mismatch in the compressed index block table.");
        var blockStarts = new long[blockCount + 1];
        var keys = new byte[(long)blockCount * recordSize];
        blockStarts[0] = blocksOffset;
        for (int b = 0; b < blockCount; b++)
        {
            int entry = b * (4 + recordSize);
            uint size = LittleEndian.ReadUInt32(table, entry);
            if (size == 0) throw new InvalidDataException($"Invalid size of compressed index block {b}.");
            blockStarts[b + 1] = blockStarts[b] + size;
            Buffer.BlockCopy(table, entry + 4, keys, b * recordSize, recordSize);
        }
        if (blockStarts[blockCount] != (long)tableOffset) throw new InvalidDataException("The compressed index blocks do not match the block table.");
        return new LogCompressedIndexReader(readAt, schema, compression, (int)recordsPerBlock, (long)count, bitmapOffset, blockStarts, keys);
    }

    private int GetRecordCount(int block) => (int)Math.Min(RecordsPerBlock, Count - GetBlockStart(block));

    /// <summary>Decodes block <paramref name="block"/> into <paramref name="destination"/> bypassing the cache and the deleted bitmap; returns its record count.</summary>
    /// <exception cref="InvalidDataException">The block is damaged.</exception>
    public int DecodeBlock(int block, byte[] destination)
    {
        using (readLock.Lock()) return DecodeBlockLocked(block, destination);
    }

    private int DecodeBlockLocked(int block, byte[] destination)
    {
        int n = GetRecordCount(block);
        int length = n * recordSize;
        int compressedLength = (int)(blockStarts[block + 1] - blockStarts[block]);
        if (compressedBuffer == null || compressedBuffer.Length < compressedLength) compressedBuffer = new byte[compressedLength];
        if (readAt(blockStarts[block], compressedBuffer, 0, compressedLength) != compressedLength) throw new InvalidDataException($"Compressed index block {block} is truncated.");
        if (encodedBuffer == null || encodedBuffer.Length < length) encodedBuffer = new byte[RecordsPerBlock * recordSize];
        Compression.ReadBlock(compressedBuffer, 0, compressedLength, encodedBuffer, 0, length);
        LogCompressedIndex.Decode(schema, encodedBuffer, n, destination);
        return n;
    }

    /// <summary>
    /// Reads records [<paramref name="first"/>, <paramref name="first"/> + <paramref name="count"/>) into <paramref name="buffer"/> at
    /// <paramref name="offset"/>, with <see cref="LogReservedFlags.Deleted"/> set for records marked in the deleted bitmap.
    /// </summary>
    /// <exception cref="InvalidDataException">An affected block or the bitmap is damaged.</exception>
    public void Read(long first, int count, byte[] buffer, int offset)
    {
        if (first < 0 || count < 0 || first > Count - count) throw new ArgumentOutOfRangeException(nameof(count), "The records exceed the index.");
        if (count == 0) return;
        using (readLock.Lock())
        {
            long record = first;
            int target = offset;
            int remaining = count;
            while (remaining > 0)
            {
                int block = GetBlock(record);
                var cachedBlock = GetCachedBlock(block);
                int inBlock = (int)(record - GetBlockStart(block));
                int n = Math.Min(remaining, GetRecordCount(block) - inBlock);
                Buffer.BlockCopy(cachedBlock, inBlock * recordSize, buffer, target, n * recordSize);
                record += n;
                target += n * recordSize;
                remaining -= n;
            }
            ApplyDeleted(first, count, buffer, offset);
        }
    }

    // Returns the decoded block from the cache, decoding it into the least recently used slot on a miss. Caller holds readLock.
    private byte[] GetCachedBlock(int block)
    {
        if (block == cachedIndex0) return cachedBlock0;
        if (block != cachedIndex1)
        {
            cachedIndex1 = -1;
            cachedBlock1 ??= new byte[RecordsPerBlock * recordSize];
            DecodeBlockLocked(block, cachedBlock1);
            cachedIndex1 = block;
        }
        (cachedBlock0, cachedBlock1) = (cachedBlock1, cachedBlock0);
        (cachedIndex0, cachedIndex1) = (cachedIndex1, cachedIndex0);
        return cachedBlock0;
    }

    private void ApplyDeleted(long first, int count, byte[] buffer, int offset)
    {
        long firstByte = first >> 3;
        int bytes = (int)(((first + count - 1) >> 3) - firstByte + 1);
        if (bitmapBuffer == null || bitmapBuffer.Length < bytes) bitmapBuffer = new byte[Math.Max(bytes, 64)];
        if (readAt(BitmapOffset + firstByte, bitmapBuffer, 0, bytes) != bytes) throw new InvalidDataException("The deleted bitmap of the compressed index is truncated.");
        for (int i = 0; i < bytes; i++)
        {
            int bits = bitmapBuffer[i];
            if (bits == 0) continue;
            for (int bit = 0; bit < 8; bit++)
            {
                if ((bits & (1 << bit)) == 0) continue;
                long record = ((firstByte + i) << 3) + bit;
                if (record < first || record >= first + count) continue;
                int recordOffset = offset + (int)(record - first) * recordSize;
                ulong flags = LogIndexRecordCodec.ReadFlags(schema, buffer, recordOffset);
                LogIndexRecordCodec.WriteFlags(schema, buffer, recordOffset, flags | LogReservedFlags.Deleted);
            }
        }
    }

    /// <summary>File offset and bit mask of the deleted bitmap bit of record <paramref name="record"/>.</summary>
    public long GetDeletedBit(long record, out byte mask)
    {
        if (record < 0 || record >= Count) throw new ArgumentOutOfRangeException(nameof(record));
        mask = (byte)(1 << (int)(record & 7));
        return BitmapOffset + (record >> 3);
    }
}

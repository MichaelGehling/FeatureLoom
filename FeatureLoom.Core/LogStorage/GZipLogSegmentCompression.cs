using System;
using System.IO;
using System.IO.Compression;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// GZip segment compression (codec id 1, extension <c>.gz</c>), dependency-free on all targets. Each block is one gzip member
/// (RFC 1952 allows concatenated members), metadata chunks are empty members carrying the data in an extra field (subfield <c>'F','L'</c>).
/// <c>gzip -dc</c> (and other tools that support multi-member files) therefore output the original segment file.
/// </summary>
public sealed class GZipLogSegmentCompression : ILogSegmentCompression
{
    /// <summary>Codec id of GZip.</summary>
    public const ushort Id = 1;

    private const int HeaderSize = 10;
    private const int TrailerSize = 8;
    private const byte FlagExtra = 0x04;
    // Extra field: XLEN (2) + subfield id (2) + subfield length (2).
    private const int ExtraFieldOverhead = 6;
    // A final, fixed-Huffman deflate block holding only the end-of-block code: what zlib writes for empty input.
    private const byte EmptyDeflate0 = 0x03, EmptyDeflate1 = 0x00;
    private const byte SubfieldId1 = (byte)'F', SubfieldId2 = (byte)'L';

    /// <summary>Creates the codec.</summary>
    /// <param name="level">Compression level of written blocks; reading is independent of it.</param>
    public GZipLogSegmentCompression(CompressionLevel level = CompressionLevel.Optimal) => Level = level;

    /// <summary>Compression level of written blocks.</summary>
    public CompressionLevel Level { get; }

    /// <inheritdoc/>
    public string FileExtension => ".gz";

    /// <inheritdoc/>
    public ushort CodecId => Id;

    /// <inheritdoc/>
    /// <remarks>The extra field is limited to 65,535 bytes, including its 4-byte subfield header.</remarks>
    public int MaxMetadataLength => ushort.MaxValue - 4;

    /// <inheritdoc/>
    public int MetadataOverhead => HeaderSize + ExtraFieldOverhead + 2 + TrailerSize;

    /// <inheritdoc/>
    public void WriteBlock(byte[] data, int offset, int count, Stream output)
    {
        CheckRange(data, offset, count);
        if (output == null) throw new ArgumentNullException(nameof(output));
        var header = new byte[HeaderSize];
        WriteHeader(header, 0, 0);
        output.Write(header, 0, header.Length);
        using (var deflate = new DeflateStream(output, Level, true)) deflate.Write(data, offset, count);
        var trailer = new byte[TrailerSize];
        LittleEndian.WriteUInt32(trailer, 0, Crc32.Compute(data, offset, count));
        LittleEndian.WriteUInt32(trailer, 4, (uint)count);
        output.Write(trailer, 0, trailer.Length);
    }

    /// <inheritdoc/>
    public void ReadBlock(byte[] compressed, int offset, int count, byte[] destination, int destinationOffset, int length)
    {
        CheckRange(compressed, offset, count);
        CheckRange(destination, destinationOffset, length);
        // Only members as written by WriteBlock are expected: no optional header fields.
        if (count < HeaderSize + TrailerSize || compressed[offset] != 0x1F || compressed[offset + 1] != 0x8B || compressed[offset + 2] != 8 || compressed[offset + 3] != 0)
            throw new InvalidDataException("Invalid gzip block header.");
        uint crc = LittleEndian.ReadUInt32(compressed, offset + count - TrailerSize);
        uint size = LittleEndian.ReadUInt32(compressed, offset + count - 4);
        if (size != (uint)length) throw new InvalidDataException($"The gzip block holds {size} bytes, expected {length}.");

        using (var source = new MemoryStream(compressed, offset + HeaderSize, count - HeaderSize - TrailerSize, false))
        using (var inflate = new DeflateStream(source, CompressionMode.Decompress))
        {
            int total = 0;
            while (total < length)
            {
                int n = inflate.Read(destination, destinationOffset + total, length - total);
                if (n <= 0) break;
                total += n;
            }
            if (total != length || inflate.ReadByte() >= 0) throw new InvalidDataException($"The gzip block does not decompress to {length} bytes.");
        }
        if (Crc32.Compute(destination, destinationOffset, length) != crc) throw new InvalidDataException("Checksum mismatch in gzip block.");
    }

    /// <inheritdoc/>
    public void WriteMetadata(byte[] data, int offset, int count, Stream output)
    {
        CheckRange(data, offset, count);
        if (count > MaxMetadataLength) throw new ArgumentOutOfRangeException(nameof(count), count, $"At most {MaxMetadataLength} bytes fit into one chunk.");
        if (output == null) throw new ArgumentNullException(nameof(output));
        var chunk = new byte[MetadataOverhead + count];
        WriteHeader(chunk, 0, FlagExtra);
        LittleEndian.WriteUInt16(chunk, HeaderSize, (ushort)(count + 4));
        chunk[HeaderSize + 2] = SubfieldId1;
        chunk[HeaderSize + 3] = SubfieldId2;
        LittleEndian.WriteUInt16(chunk, HeaderSize + 4, (ushort)count);
        Buffer.BlockCopy(data, offset, chunk, HeaderSize + ExtraFieldOverhead, count);
        int pos = HeaderSize + ExtraFieldOverhead + count;
        chunk[pos] = EmptyDeflate0;
        chunk[pos + 1] = EmptyDeflate1;
        // Trailer: CRC-32 and size of the empty content are both 0 (already zero).
        output.Write(chunk, 0, chunk.Length);
    }

    /// <inheritdoc/>
    public bool TryReadMetadata(byte[] buffer, int offset, int count, out int dataOffset, out int dataLength, out int chunkLength)
    {
        CheckRange(buffer, offset, count);
        dataOffset = dataLength = chunkLength = 0;
        if (count < MetadataOverhead) return false;
        if (buffer[offset] != 0x1F || buffer[offset + 1] != 0x8B || buffer[offset + 2] != 8 || buffer[offset + 3] != FlagExtra) return false;
        int extraLength = LittleEndian.ReadUInt16(buffer, offset + HeaderSize);
        if (extraLength < 4 || buffer[offset + HeaderSize + 2] != SubfieldId1 || buffer[offset + HeaderSize + 3] != SubfieldId2) return false;
        int length = LittleEndian.ReadUInt16(buffer, offset + HeaderSize + 4);
        if (length != extraLength - 4) return false;
        int total = MetadataOverhead + length;
        if (count < total) return false;
        int pos = offset + HeaderSize + ExtraFieldOverhead + length;
        if (buffer[pos] != EmptyDeflate0 || buffer[pos + 1] != EmptyDeflate1) return false;
        for (int i = pos + 2; i < offset + total; i++)
        {
            if (buffer[i] != 0) return false;
        }
        dataOffset = offset + HeaderSize + ExtraFieldOverhead;
        dataLength = length;
        chunkLength = total;
        return true;
    }

    // MTIME 0 (no time stamp, keeps output deterministic), XFL 0, OS 255 (unknown).
    private static void WriteHeader(byte[] buffer, int offset, byte flags)
    {
        buffer[offset] = 0x1F;
        buffer[offset + 1] = 0x8B;
        buffer[offset + 2] = 8;
        buffer[offset + 3] = flags;
        buffer[offset + 9] = 255;
    }

    private static void CheckRange(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");
    }
}

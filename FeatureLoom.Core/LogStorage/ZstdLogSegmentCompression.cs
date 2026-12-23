#if NET11_0_OR_GREATER
using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Zstandard segment compression (codec id 2, extension <c>.zst</c>), based on the zstd support of <c>System.IO.Compression</c>; only
/// available in the .NET 11+ build. Compared to <see cref="GZipLogSegmentCompression"/> it compresses several times faster, decompresses
/// about twice as fast and produces smaller files. Use <see cref="GZipLogSegmentCompression"/> where older runtimes must read the log.
/// </summary>
/// <remarks>
/// Each block is one zstd frame with content size and content checksum; metadata chunks are skippable frames
/// (magic <c>0x184D2A5C</c>, followed by the tag <c>'F','L'</c>). <c>zstd -dc</c> therefore outputs the original segment file.
/// Encoder and decoder contexts are pooled, so the codec is thread-safe without allocating contexts per block.
/// </remarks>
public sealed class ZstdLogSegmentCompression : ILogSegmentCompression
{
    /// <summary>Codec id of Zstandard.</summary>
    public const ushort Id = 2;

    /// <summary>
    /// Magic number of the skippable frames carrying metadata. Variant 0xC of the skippable range 0x184D2A50..5F; 0x184D2A50 (pzstd)
    /// and 0x184D2A5E (seekable format) are avoided.
    /// </summary>
    public const uint SkippableFrameMagic = 0x184D2A5C;

    private const uint FrameMagic = 0xFD2FB528;
    // Skippable frame: magic (4) + frame size (4) + tag 'F','L' (2).
    private const int SkippableHeaderSize = 8;
    private const int TagSize = 2;
    private const byte Tag1 = (byte)'F', Tag2 = (byte)'L';

    private static readonly Pool<ZstandardDecoder> decoders = new Pool<ZstandardDecoder>(() => new ZstandardDecoder(), maxSize: Environment.ProcessorCount);
    private readonly Pool<Encoder> encoders;

    /// <summary>Creates the codec.</summary>
    /// <param name="quality">
    /// Compression level of written blocks (<see cref="ZstandardCompressionOptions.MinQuality"/> … <see cref="ZstandardCompressionOptions.MaxQuality"/>);
    /// 0 uses <see cref="ZstandardCompressionOptions.DefaultQuality"/>. Reading is independent of it.
    /// </param>
    public ZstdLogSegmentCompression(int quality = 0)
    {
        if (quality == 0) quality = ZstandardCompressionOptions.DefaultQuality;
        if (quality < ZstandardCompressionOptions.MinQuality || quality > ZstandardCompressionOptions.MaxQuality)
            throw new ArgumentOutOfRangeException(nameof(quality), quality, $"The quality must be between {ZstandardCompressionOptions.MinQuality} and {ZstandardCompressionOptions.MaxQuality}.");
        Quality = quality;
        encoders = new Pool<Encoder>(() => new Encoder(quality), e => e.TrimBuffer(), Environment.ProcessorCount);
    }

    /// <summary>Compression level of written blocks.</summary>
    public int Quality { get; }

    /// <inheritdoc/>
    public string FileExtension => ".zst";

    /// <inheritdoc/>
    public ushort CodecId => Id;

    /// <inheritdoc/>
    /// <remarks>Limited to 16 MB, far above the size of block tables of realistic segments.</remarks>
    public int MaxMetadataLength => 16 * 1024 * 1024;

    /// <inheritdoc/>
    public int MetadataOverhead => SkippableHeaderSize + TagSize;

    /// <inheritdoc/>
    public void WriteBlock(byte[] data, int offset, int count, Stream output)
    {
        CheckRange(data, offset, count);
        if (output == null) throw new ArgumentNullException(nameof(output));
        var encoder = encoders.Take();
        try
        {
            output.Write(encoder.Compress(data, offset, count, out int length), 0, length);
        }
        finally
        {
            encoders.Return(encoder);
        }
    }

    /// <inheritdoc/>
    public void ReadBlock(byte[] compressed, int offset, int count, byte[] destination, int destinationOffset, int length)
    {
        CheckRange(compressed, offset, count);
        CheckRange(destination, destinationOffset, length);
        if (count < 4 || LittleEndian.ReadUInt32(compressed, offset) != FrameMagic) throw new InvalidDataException("Invalid zstd block header.");
        var decoder = decoders.Take();
        try
        {
            decoder.Reset();
            OperationStatus status;
            int consumed, written;
            try
            {
                status = decoder.Decompress(compressed.AsSpan(offset, count), destination.AsSpan(destinationOffset, length), out consumed, out written);
            }
            catch (Exception e) when (!(e is InvalidDataException))
            {
                throw new InvalidDataException("Damaged zstd block: " + e.Message, e);
            }
            // Done means the frame ended and its checksum matched; the block must be exactly one frame of the expected size.
            if (status != OperationStatus.Done || consumed != count || written != length)
                throw new InvalidDataException($"The zstd block does not decompress to {length} bytes ({status}, {consumed} of {count} bytes read, {written} written).");
        }
        finally
        {
            decoders.Return(decoder);
        }
    }

    /// <inheritdoc/>
    public void WriteMetadata(byte[] data, int offset, int count, Stream output)
    {
        CheckRange(data, offset, count);
        if (count > MaxMetadataLength) throw new ArgumentOutOfRangeException(nameof(count), count, $"At most {MaxMetadataLength} bytes fit into one chunk.");
        if (output == null) throw new ArgumentNullException(nameof(output));
        var chunk = new byte[MetadataOverhead + count];
        LittleEndian.WriteUInt32(chunk, 0, SkippableFrameMagic);
        LittleEndian.WriteUInt32(chunk, 4, (uint)(TagSize + count));
        chunk[SkippableHeaderSize] = Tag1;
        chunk[SkippableHeaderSize + 1] = Tag2;
        Buffer.BlockCopy(data, offset, chunk, MetadataOverhead, count);
        output.Write(chunk, 0, chunk.Length);
    }

    /// <inheritdoc/>
    public bool TryReadMetadata(byte[] buffer, int offset, int count, out int dataOffset, out int dataLength, out int chunkLength)
    {
        CheckRange(buffer, offset, count);
        dataOffset = dataLength = chunkLength = 0;
        if (count < MetadataOverhead || LittleEndian.ReadUInt32(buffer, offset) != SkippableFrameMagic) return false;
        uint frameSize = LittleEndian.ReadUInt32(buffer, offset + 4);
        if (frameSize < TagSize || frameSize - TagSize > (uint)MaxMetadataLength || frameSize > (uint)(count - SkippableHeaderSize)) return false;
        if (buffer[offset + SkippableHeaderSize] != Tag1 || buffer[offset + SkippableHeaderSize + 1] != Tag2) return false;
        dataOffset = offset + MetadataOverhead;
        dataLength = (int)frameSize - TagSize;
        chunkLength = SkippableHeaderSize + (int)frameSize;
        return true;
    }

    private static void CheckRange(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");
    }

    // Pooled encoder context with its output buffer; used by one thread at a time.
    private sealed class Encoder
    {
        private readonly ZstandardEncoder encoder;
        private byte[] buffer = Array.Empty<byte>();

        public Encoder(int quality) => encoder = new ZstandardEncoder(new ZstandardCompressionOptions { Quality = quality, AppendChecksum = true });

        public byte[] Compress(byte[] data, int offset, int count, out int length)
        {
            long bound = ZstandardEncoder.GetMaxCompressedLength(count);
            if (bound > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(count), count, "The block is too large.");
            if (buffer.Length < bound) buffer = new byte[bound];
            encoder.Reset();
            // Stores the content size in the frame header.
            encoder.SetSourceLength(count);
            var status = encoder.Compress(data.AsSpan(offset, count), buffer, out int consumed, out length, isFinalBlock: true);
            if (status != OperationStatus.Done || consumed != count) throw new InvalidOperationException($"zstd compression failed ({status}).");
            return buffer;
        }

        // Oversized records can grow the buffer far beyond the usual block size; don't keep that in the pool.
        public void TrimBuffer()
        {
            if (buffer.Length > 4 * 1024 * 1024) buffer = Array.Empty<byte>();
        }
    }
}
#endif

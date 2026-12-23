using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogCompressedSegmentTests
{
    // Wraps GZip with a different id and/or a small metadata limit.
    private sealed class TestCompression : ILogSegmentCompression
    {
        private readonly GZipLogSegmentCompression inner = new GZipLogSegmentCompression();

        public TestCompression(ushort codecId, int maxMetadataLength, string extension = ".test")
        {
            CodecId = codecId;
            MaxMetadataLength = maxMetadataLength;
            FileExtension = extension;
        }

        public string FileExtension { get; }
        public ushort CodecId { get; }
        public int MaxMetadataLength { get; }
        public int MetadataOverhead => inner.MetadataOverhead;
        public void WriteBlock(byte[] data, int offset, int count, Stream output) => inner.WriteBlock(data, offset, count, output);
        public void ReadBlock(byte[] compressed, int offset, int count, byte[] destination, int destinationOffset, int length) => inner.ReadBlock(compressed, offset, count, destination, destinationOffset, length);
        public void WriteMetadata(byte[] data, int offset, int count, Stream output) => inner.WriteMetadata(data, offset, count, output);
        public bool TryReadMetadata(byte[] buffer, int offset, int count, out int dataOffset, out int dataLength, out int chunkLength) => inner.TryReadMetadata(buffer, offset, count, out dataOffset, out dataLength, out chunkLength);
    }

    private static (byte[] data, List<long> starts) CreateSegment(int seed, int recordCount, int minSize, int maxSize, params (int index, int size)[] oversized)
    {
        var random = new Random(seed);
        var words = new[] { "alpha ", "beta ", "gamma ", "delta ", "{\"id\":", "\"text\":", "42,", "\r\n" };
        var data = new MemoryStream();
        var starts = new List<long>();
        for (int i = 0; i < recordCount; i++)
        {
            starts.Add(data.Length);
            int size = random.Next(minSize, maxSize + 1);
            foreach (var (index, oversize) in oversized) if (index == i) size = oversize;
            var record = new byte[size];
            for (int pos = 0; pos < size;)
            {
                if (random.Next(4) == 0) record[pos++] = (byte)random.Next(256);
                else foreach (char c in words[random.Next(words.Length)]) if (pos < size) record[pos++] = (byte)c;
            }
            data.Write(record, 0, size);
        }
        return (data.ToArray(), starts);
    }

    private static byte[] Compress(byte[] data, IEnumerable<long> starts, int targetBlockSize, ILogSegmentCompression compression = null)
    {
        var output = new MemoryStream();
        LogCompressedSegment.Compress(new MemoryStream(data), data.Length, starts, output, compression ?? LogSegmentCompressions.GZip, targetBlockSize);
        return output.ToArray();
    }

    private static byte[] ReadAll(LogCompressedSegmentReader reader)
    {
        var result = new byte[reader.Length];
        Assert.Equal(result.Length, reader.Read(0, result, 0, result.Length));
        return result;
    }

    private static byte[] Slice(byte[] data, long offset, int count)
    {
        var result = new byte[count];
        Array.Copy(data, offset, result, 0, count);
        return result;
    }

    // Splits a GZip-compressed file into its blocks, block table data and footer.
    private static (byte[] blocks, byte[] table, LogCompressedSegmentFooter footer) Split(byte[] compressed)
    {
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed));
        var footer = reader.Footer;
        var table = new MemoryStream();
        for (long pos = footer.TableOffset; pos < footer.TableOffset + footer.TableLength;)
        {
            Assert.True(LogSegmentCompressions.GZip.TryReadMetadata(compressed, (int)pos, compressed.Length - (int)pos, out int dataOffset, out int dataLength, out int chunkLength));
            table.Write(compressed, dataOffset, dataLength);
            pos += chunkLength;
        }
        return (Slice(compressed, 0, (int)footer.TableOffset), table.ToArray(), footer);
    }

    // Builds a file from parts with valid chunk framing and footer CRC, so only the given inconsistency remains.
    private static byte[] Build(byte[] blocks, byte[] table, LogCompressedSegmentFooter f, int? maxBlockSize = null, long? uncompressedLength = null,
        int? blockCount = null, uint? tableCrc = null, int junkBeforeFooter = 0, byte? version = null, byte? flags = null)
    {
        var gzip = LogSegmentCompressions.GZip;
        var output = new MemoryStream();
        output.Write(blocks, 0, blocks.Length);
        gzip.WriteMetadata(table, 0, table.Length, output);
        int tableLength = (int)(output.Length - blocks.Length);
        output.Write(new byte[junkBeforeFooter], 0, junkBeforeFooter);
        var footer = new byte[LogCompressedSegmentFooter.Size];
        LittleEndian.WriteUInt32(footer, 0, LogCompressedSegmentFooter.Magic);
        footer[4] = version ?? LogCompressedSegmentFooter.CurrentVersion;
        footer[5] = flags ?? (byte)f.Flags;
        LittleEndian.WriteUInt16(footer, 6, f.CodecId);
        LittleEndian.WriteUInt32(footer, 8, (uint)f.TargetBlockSize);
        LittleEndian.WriteUInt32(footer, 12, (uint)(maxBlockSize ?? f.MaxBlockSize));
        LittleEndian.WriteUInt64(footer, 16, (ulong)(uncompressedLength ?? f.UncompressedLength));
        LittleEndian.WriteUInt32(footer, 24, (uint)(blockCount ?? f.BlockCount));
        LittleEndian.WriteUInt64(footer, 28, (ulong)blocks.Length);
        LittleEndian.WriteUInt32(footer, 36, (uint)tableLength);
        LittleEndian.WriteUInt32(footer, 40, tableCrc ?? Crc32C.Compute(table));
        LittleEndian.WriteUInt32(footer, 44, Crc32C.Compute(footer, 0, 44));
        gzip.WriteMetadata(footer, 0, footer.Length, output);
        return output.ToArray();
    }

    private static List<(ulong size, ulong compressedSize)> ParseTable(byte[] table)
    {
        var pairs = new List<(ulong, ulong)>();
        for (int pos = 0; pos < table.Length;)
        {
            pos += VarUInt.TryRead(table, pos, table.Length - pos, out ulong size);
            pos += VarUInt.TryRead(table, pos, table.Length - pos, out ulong compressedSize);
            pairs.Add((size, compressedSize));
        }
        return pairs;
    }

    private static byte[] WriteTable(List<(ulong size, ulong compressedSize)> pairs)
    {
        var buffer = new byte[pairs.Count * 2 * VarUInt.MaxSize];
        int pos = 0;
        foreach (var (size, compressedSize) in pairs)
        {
            pos += VarUInt.Write(buffer, pos, size);
            pos += VarUInt.Write(buffer, pos, compressedSize);
        }
        return Slice(buffer, 0, pos);
    }

    [Fact]
    public void RoundTrip_BlocksEndAtRecordStartsAfterTargetSize()
    {
        const int target = 4096;
        var (data, starts) = CreateSegment(1, 300, 1, 3000, (100, 20000));
        var compressed = Compress(data, starts, target);
        Assert.True(compressed.Length < data.Length);

        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed));
        Assert.Same(LogSegmentCompressions.GZip, reader.Compression);
        Assert.Equal(data.Length, reader.Length);
        Assert.Equal(GZipLogSegmentCompression.Id, reader.Footer.CodecId);
        Assert.Equal(target, reader.Footer.TargetBlockSize);
        Assert.True(reader.Footer.MaxBlockSize >= 20000);
        Assert.True(reader.BlockCount > 10);

        var startSet = new HashSet<long>(starts);
        long expectedStart = 0;
        for (int i = 0; i < reader.BlockCount; i++)
        {
            long start = reader.GetBlockStart(i);
            int length = reader.GetBlockLength(i);
            Assert.Equal(expectedStart, start);
            Assert.Contains(start, startSet);
            Assert.True(reader.GetCompressedBlockLength(i) > 0);
            long end = start + length;
            // The block ends at the first record start at or after the target size (or at the end of the segment).
            long firstEnd = starts.Where(s => s >= start + target).DefaultIfEmpty(data.Length).First();
            Assert.Equal(firstEnd, end);
            Assert.Equal(i, reader.FindBlock(start));
            Assert.Equal(i, reader.FindBlock(end - 1));
            expectedStart = end;
        }
        Assert.Equal(data.Length, expectedStart);
        Assert.Equal(-1, reader.FindBlock(-1));
        Assert.Equal(-1, reader.FindBlock(data.Length));

        Assert.Equal(data, ReadAll(reader));
        for (int i = 0; i < starts.Count; i++)
        {
            long start = starts[i];
            int length = (int)((i + 1 < starts.Count ? starts[i + 1] : data.Length) - start);
            var record = new byte[length + 2];
            Assert.Equal(length, reader.Read(start, record, 1, length));
            Assert.Equal(Slice(data, start, length), Slice(record, 1, length));
        }
    }

    [Fact]
    public void Read_ArbitraryRangesAcrossBlocks()
    {
        var (data, starts) = CreateSegment(2, 200, 1, 500);
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(Compress(data, starts, 1000)));
        var random = new Random(3);
        for (int i = 0; i < 300; i++)
        {
            int position = random.Next(data.Length + 10);
            int count = random.Next(5000);
            var buffer = new byte[count];
            int expected = Math.Max(0, Math.Min(count, data.Length - position));
            Assert.Equal(expected, reader.Read(position, buffer, 0, count));
            Assert.Equal(Slice(data, position, expected), Slice(buffer, 0, expected));
        }
    }

    [Fact]
    public void RecordStartAtExactTargetSize_EndsTheBlock()
    {
        var (data, starts) = CreateSegment(11, 50, 100, 100);
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(Compress(data, starts, 1000)));
        Assert.Equal(5, reader.BlockCount);
        Assert.Equal(1000, reader.Footer.MaxBlockSize);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(i * 1000L, reader.GetBlockStart(i));
            Assert.Equal(1000, reader.GetBlockLength(i));
        }
        Assert.Equal(data, ReadAll(reader));
    }

    [Fact]
    public void Open_DetectsInconsistentStructure()
    {
        var (data, starts) = CreateSegment(12, 100, 1, 500);
        var (blocks, table, footer) = Split(Compress(data, starts, 1000));
        void AssertDamaged(byte[] bytes) => Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(bytes)));

        // The helper itself produces a valid file.
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(Build(blocks, table, footer)))) Assert.Equal(data, ReadAll(reader));

        AssertDamaged(Build(blocks, table, footer, junkBeforeFooter: 3));
        AssertDamaged(Build(blocks, table.Concat(new byte[] { 1 }).ToArray(), footer));
        AssertDamaged(Build(blocks, table, footer, maxBlockSize: footer.MaxBlockSize - 1));
        AssertDamaged(Build(blocks, table, footer, uncompressedLength: footer.UncompressedLength + 1));
        AssertDamaged(Build(blocks, table, footer, blockCount: footer.BlockCount - 1));
        AssertDamaged(Build(blocks, table, footer, blockCount: footer.BlockCount + 1));

        // Swapped entries keep all sums consistent; only the table checksum detects them...
        var pairs = ParseTable(table);
        int swap = Enumerable.Range(0, pairs.Count - 1).First(i => pairs[i].size != pairs[i + 1].size);
        (pairs[swap], pairs[swap + 1]) = (pairs[swap + 1], pairs[swap]);
        var swapped = WriteTable(pairs);
        AssertDamaged(Build(blocks, swapped, footer, tableCrc: footer.TableCrc));
        // ...or, with a matching checksum, reading the affected block.
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(Build(blocks, swapped, footer))))
        {
            Assert.Throws<InvalidDataException>(() => reader.Read(reader.GetBlockStart(swap), new byte[1], 0, 1));
        }
    }

    [Fact]
    public void Open_ChecksVersionAndFlags()
    {
        var (data, starts) = CreateSegment(13, 50, 1, 500);
        var (blocks, table, footer) = Split(Compress(data, starts, 1000));
        Assert.Equal(LogCompressedSegmentFlags.None, footer.Flags);
        Assert.False(footer.IsCompacted);

        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(Build(blocks, table, footer, flags: (byte)LogCompressedSegmentFlags.Compacted))))
        {
            Assert.True(reader.Footer.IsCompacted);
            Assert.Equal(data, ReadAll(reader));
        }
        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(Build(blocks, table, footer, flags: 0x80))));
        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(Build(blocks, table, footer, version: 2))));
    }

    [Fact]
    public void EmptySegment_HasNoBlocks()
    {
        var compressed = Compress(Array.Empty<byte>(), Array.Empty<long>(), 1024);
        Assert.Equal(LogSegmentCompressions.GZip.MetadataOverhead + LogCompressedSegmentFooter.Size, compressed.Length);
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed));
        Assert.Equal(0, reader.Length);
        Assert.Equal(0, reader.BlockCount);
        Assert.Equal(-1, reader.FindBlock(0));
        Assert.Equal(0, reader.Read(0, new byte[10], 0, 10));
    }

    [Fact]
    public void BlockTable_SpanningMultipleMetadataChunks()
    {
        var compression = new TestCompression(GZipLogSegmentCompression.Id, 10);
        var (data, starts) = CreateSegment(4, 100, 5, 50);
        var compressed = Compress(data, starts, 1, compression);

        // Format-compatible with GZip, so the registered codec opens it.
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed));
        Assert.Equal(100, reader.BlockCount);
        Assert.True(reader.Footer.TableLength > 10 * (compression.MetadataOverhead + 10));
        Assert.Equal(data, ReadAll(reader));
    }

#if NETCOREAPP
    [Fact]
    public void StandardGZip_DecompressesToTheOriginalSegment()
    {
        // .NET Framework's GZipStream stops after the first member, so this runs on .NET only.
        var (data, starts) = CreateSegment(5, 300, 1, 3000);
        var compressed = Compress(data, starts, 4096);
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        var result = new MemoryStream();
        gzip.CopyTo(result);
        Assert.Equal(data, result.ToArray());
    }
#endif

    [Fact]
    public void GZipBlock_IsStandardGZip()
    {
        var (data, _) = CreateSegment(6, 20, 10, 100);
        var block = new MemoryStream();
        LogSegmentCompressions.GZip.WriteBlock(data, 0, data.Length, block);
        using var gzip = new GZipStream(new MemoryStream(block.ToArray()), CompressionMode.Decompress);
        var result = new MemoryStream();
        gzip.CopyTo(result);
        Assert.Equal(data, result.ToArray());

        var bytes = block.ToArray();
        var destination = new byte[data.Length + 1];
        Assert.Throws<InvalidDataException>(() => LogSegmentCompressions.GZip.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length + 1));
        Assert.Throws<InvalidDataException>(() => LogSegmentCompressions.GZip.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length - 1));
        // Wrong checksum.
        bytes[bytes.Length - 8] ^= 1;
        Assert.Throws<InvalidDataException>(() => LogSegmentCompressions.GZip.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length));
        // Wrong size field.
        bytes[bytes.Length - 8] ^= 1;
        bytes[bytes.Length - 4] ^= 1;
        Assert.Throws<InvalidDataException>(() => LogSegmentCompressions.GZip.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length));
        bytes[bytes.Length - 4] ^= 1;
        LogSegmentCompressions.GZip.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length);
        Assert.Equal(data, Slice(destination, 0, data.Length));

        // Deflate data longer than size and checksum claim.
        var longer = new MemoryStream();
        longer.Write(new byte[] { 0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 255 }, 0, 10);
        using (var deflate = new DeflateStream(longer, CompressionLevel.Optimal, true)) deflate.Write(data, 0, data.Length);
        var trailer = new byte[8];
        LittleEndian.WriteUInt32(trailer, 0, Crc32.Compute(data, 0, data.Length - 5));
        LittleEndian.WriteUInt32(trailer, 4, (uint)(data.Length - 5));
        longer.Write(trailer, 0, 8);
        var longerBytes = longer.ToArray();
        Assert.Throws<InvalidDataException>(() => LogSegmentCompressions.GZip.ReadBlock(longerBytes, 0, longerBytes.Length, destination, 0, data.Length - 5));
    }

    [Fact]
    public void GZipMetadata_RoundTripsUpToMaxLength()
    {
        var gzip = LogSegmentCompressions.GZip;
        var data = new byte[gzip.MaxMetadataLength + 1];
        new Random(7).NextBytes(data);
        var chunk = new MemoryStream();
        chunk.WriteByte(0xAA);
        gzip.WriteMetadata(data, 1, gzip.MaxMetadataLength, chunk);
        var bytes = chunk.ToArray();
        Assert.Equal(1 + gzip.MetadataOverhead + gzip.MaxMetadataLength, bytes.Length);

        Assert.True(gzip.TryReadMetadata(bytes, 1, bytes.Length - 1, out int dataOffset, out int dataLength, out int chunkLength));
        Assert.Equal(gzip.MaxMetadataLength, dataLength);
        Assert.Equal(bytes.Length - 1, chunkLength);
        Assert.Equal(data.Skip(1), bytes.Skip(dataOffset).Take(dataLength));
        Assert.False(gzip.TryReadMetadata(bytes, 1, bytes.Length - 2, out _, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => gzip.WriteMetadata(data, 0, data.Length, new MemoryStream()));

        // A metadata chunk decompresses to nothing.
        using var stream = new GZipStream(new MemoryStream(bytes, 1, bytes.Length - 1), CompressionMode.Decompress);
        Assert.Equal(-1, stream.ReadByte());

        // A data block is no metadata chunk.
        var block = new MemoryStream();
        gzip.WriteBlock(new byte[0], 0, 0, block);
        Assert.False(gzip.TryReadMetadata(block.ToArray(), 0, (int)block.Length, out _, out _, out _));
    }

    [Fact]
    public void Open_DetectsDamage()
    {
        var (data, starts) = CreateSegment(8, 100, 1, 500);
        var compressed = Compress(data, starts, 1000);
        int footerChunk = LogSegmentCompressions.GZip.MetadataOverhead + LogCompressedSegmentFooter.Size;
        long tableOffset;
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed))) tableOffset = reader.Footer.TableOffset;

        void AssertDamaged(byte[] bytes) => Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(bytes)));
        byte[] Flip(int position)
        {
            var copy = (byte[])compressed.Clone();
            copy[position] ^= 0x10;
            return copy;
        }

        // Each footer field, the footer CRC, the table chunks and their data. Gzip header bytes 4-9 (MTIME, XFL, OS) don't affect content and are ignored.
        for (int i = 0; i < LogCompressedSegmentFooter.Size; i++) AssertDamaged(Flip(compressed.Length - footerChunk + 16 + i));
        for (int i = 0; i < compressed.Length - footerChunk - tableOffset; i++) if (i < 4 || i > 9) AssertDamaged(Flip((int)tableOffset + i));
        AssertDamaged(compressed.Take(compressed.Length - 1).ToArray());
        AssertDamaged(compressed.Skip(1).ToArray());
        AssertDamaged(new byte[0]);
        AssertDamaged(compressed.Concat(new byte[1]).ToArray());
    }

    [Fact]
    public void Read_DetectsDamagedBlock()
    {
        var (data, starts) = CreateSegment(9, 100, 1, 500);
        var compressed = Compress(data, starts, 1000);
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed));
        Assert.True(reader.BlockCount >= 3);
        long secondStart = reader.GetBlockStart(1);
        int secondLength = reader.GetBlockLength(1);
        // Damage the deflate data of the second block.
        compressed[reader.GetCompressedBlockLength(0) + 20] ^= 0x55;

        var buffer = new byte[data.Length];
        Assert.Equal(10, reader.Read(0, buffer, 0, 10));
        Assert.Throws<InvalidDataException>(() => reader.Read(secondStart, buffer, 0, 10));
        // The failed block is not cached.
        Assert.Throws<InvalidDataException>(() => reader.Read(secondStart, buffer, 0, 10));
        Assert.Equal(10, reader.Read(secondStart + secondLength, buffer, 0, 10));
        Assert.Equal(Slice(data, secondStart + secondLength, 10), Slice(buffer, 0, 10));
    }

    [Fact]
    public void Read_FailedBlockDoesNotCorruptCache()
    {
        var (data, starts) = CreateSegment(13, 100, 1, 500);
        var compressed = Compress(data, starts, 1000);
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed));
        int firstLength = reader.GetBlockLength(0);
        // Damage only the checksum of the second block: it decompresses fully into the cache buffer before the check fails.
        compressed[reader.GetCompressedBlockLength(0) + reader.GetCompressedBlockLength(1) - 8] ^= 1;

        var buffer = new byte[firstLength];
        Assert.Equal(firstLength, reader.Read(0, buffer, 0, firstLength));
        Assert.Throws<InvalidDataException>(() => reader.Read(reader.GetBlockStart(1), new byte[1], 0, 1));
        Assert.Equal(firstLength, reader.Read(0, buffer, 0, firstLength));
        Assert.Equal(Slice(data, 0, firstLength), buffer);
    }

    [Fact]
    public void Open_ChecksCodec()
    {
        var unknown = new TestCompression(60123, 1000, ".unknown");
        var (data, starts) = CreateSegment(10, 50, 1, 500);
        var compressed = Compress(data, starts, 1000, unknown);

        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(compressed)));
        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(compressed), LogSegmentCompressions.GZip));
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed), unknown))
        {
            Assert.Same(unknown, reader.Compression);
            Assert.Equal(data, ReadAll(reader));
        }

        var gzipFile = Compress(data, starts, 1000);
        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(gzipFile), unknown));
    }

    [Fact]
    public void Compress_ValidatesArguments()
    {
        var data = new byte[100];
        var gzip = LogSegmentCompressions.GZip;
        Assert.Throws<ArgumentException>(() => LogCompressedSegment.Compress(new MemoryStream(data), 100, new long[] { 0, 50, 40 }, new MemoryStream(), gzip, 10));
        Assert.Throws<ArgumentException>(() => LogCompressedSegment.Compress(new MemoryStream(data), 100, new long[] { 0, 101 }, new MemoryStream(), gzip, 10));
        Assert.Throws<EndOfStreamException>(() => LogCompressedSegment.Compress(new MemoryStream(data), 101, new long[] { 0 }, new MemoryStream(), gzip, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogCompressedSegment.Compress(new MemoryStream(data), 100, new long[] { 0 }, new MemoryStream(), gzip, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogCompressedSegment.Compress(new MemoryStream(data), 100, new long[] { 0 }, new MemoryStream(), gzip, LogCompressedSegment.MaxTargetBlockSize + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogCompressedSegment.Compress(new MemoryStream(data), -1, new long[0], new MemoryStream(), gzip));
        Assert.Throws<ArgumentNullException>(() => LogCompressedSegment.Compress(new MemoryStream(data), 100, new long[] { 0 }, new MemoryStream(), null));
    }

    [Fact]
    public void Registry_ResolvesAndValidatesCodecs()
    {
        Assert.True(LogSegmentCompressions.TryGet(GZipLogSegmentCompression.Id, out var gzip));
        Assert.Same(LogSegmentCompressions.GZip, gzip);
        Assert.True(LogSegmentCompressions.TryGetByExtension(".GZ", out gzip));
        Assert.Same(LogSegmentCompressions.GZip, gzip);
        Assert.False(LogSegmentCompressions.TryGet(0, out _));
        Assert.False(LogSegmentCompressions.TryGetByExtension(".none", out _));

        Assert.Throws<ArgumentException>(() => LogSegmentCompressions.Register(new TestCompression(0, 100, ".zero")));
        Assert.Throws<ArgumentException>(() => LogSegmentCompressions.Register(new TestCompression(60200, 100, "noDot")));
        Assert.Throws<ArgumentException>(() => LogSegmentCompressions.Register(new TestCompression(60200, 100, ".a.b")));
        Assert.Throws<ArgumentException>(() => LogSegmentCompressions.Register(new TestCompression(60200, 100, ".gz")));
        Assert.False(LogSegmentCompressions.TryGet(60200, out _));

        var first = new TestCompression(60201, 100, ".regtest1");
        var second = new TestCompression(60201, 100, ".regtest2");
        LogSegmentCompressions.Register(first);
        Assert.True(LogSegmentCompressions.TryGet(60201, out var found));
        Assert.Same(first, found);
        LogSegmentCompressions.Register(second);
        Assert.True(LogSegmentCompressions.TryGet(60201, out found));
        Assert.Same(second, found);
        Assert.False(LogSegmentCompressions.TryGetByExtension(".regtest1", out _));
        Assert.Contains(second, LogSegmentCompressions.All);
    }

#if CORE_NET11_0
    [Fact]
    public void Zstd_RoundTrip_ReadableByStandardDecoder()
    {
        var zstd = LogSegmentCompressions.Zstd;
        var (data, starts) = CreateSegment(20, 300, 1, 3000, (100, 20000));
        var compressed = Compress(data, starts, 4096, zstd);
        Assert.True(compressed.Length < data.Length);

        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed)))
        {
            Assert.Same(zstd, reader.Compression);
            Assert.Equal(ZstdLogSegmentCompression.Id, reader.Footer.CodecId);
            Assert.True(reader.BlockCount > 10);
            Assert.Equal(data, ReadAll(reader));
            for (int i = 0; i < starts.Count; i += 3)
            {
                long start = starts[i];
                int length = (int)((i + 1 < starts.Count ? starts[i + 1] : data.Length) - start);
                var record = new byte[length];
                Assert.Equal(length, reader.Read(start, record, 0, length));
                Assert.Equal(Slice(data, start, length), record);
            }
        }
        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(compressed), LogSegmentCompressions.GZip));
        Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(Compress(data, starts, 4096)), zstd));

        // Like zstd -dc: all block frames are decoded, the skippable frames (block table, footer) are ignored.
        using var stream = new ZstandardStream(new MemoryStream(compressed), CompressionMode.Decompress);
        var result = new MemoryStream();
        stream.CopyTo(result);
        Assert.Equal(data, result.ToArray());
    }

    [Fact]
    public void ZstdBlock_IsOneChecksummedFrameWithContentSize()
    {
        var zstd = LogSegmentCompressions.Zstd;
        var (data, _) = CreateSegment(21, 20, 10, 100);
        var block = new MemoryStream();
        zstd.WriteBlock(data, 0, data.Length, block);
        var bytes = block.ToArray();
        Assert.Equal(0xFD2FB528u, LittleEndian.ReadUInt32(bytes, 0));
        byte descriptor = bytes[4];
        Assert.True((descriptor & 0x04) != 0, "content checksum flag");
        Assert.True((descriptor & 0xC0) != 0 || (descriptor & 0x20) != 0, "content size present");
        var standard = new byte[data.Length];
        Assert.True(ZstandardDecoder.TryDecompress(bytes, standard, out int standardWritten));
        Assert.Equal(data.Length, standardWritten);
        Assert.Equal(data, standard);

        var destination = new byte[data.Length + 1];
        zstd.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length);
        Assert.Equal(data, Slice(destination, 0, data.Length));
        Assert.Throws<InvalidDataException>(() => zstd.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length + 1));
        Assert.Throws<InvalidDataException>(() => zstd.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length - 1));
        // Trailing bytes and a second frame.
        var trailing = bytes.Concat(new byte[1]).ToArray();
        Assert.Throws<InvalidDataException>(() => zstd.ReadBlock(trailing, 0, trailing.Length, destination, 0, data.Length));
        var twoFrames = bytes.Concat(bytes).ToArray();
        Assert.Throws<InvalidDataException>(() => zstd.ReadBlock(twoFrames, 0, twoFrames.Length, destination, 0, data.Length));
        // Missing checksum: all content is decoded and all input consumed, but the frame is incomplete.
        Assert.Throws<InvalidDataException>(() => zstd.ReadBlock(bytes, 0, bytes.Length - 4, destination, 0, data.Length));
        // Any damage after the frame header descriptor (content size, block headers, compressed data, checksum) is detected or harmless:
        // a few bits of the entropy-coded data are redundant (padding, table descriptions), so the decoded content is unchanged and the
        // frame checksum confirms it. Never silently wrong data.
        int detected = 0;
        for (int i = 5; i < bytes.Length; i++)
        {
            var damaged = (byte[])bytes.Clone();
            damaged[i] ^= 0x10;
            Array.Clear(destination, 0, destination.Length);
            try
            {
                zstd.ReadBlock(damaged, 0, damaged.Length, destination, 0, data.Length);
                Assert.Equal(data, Slice(destination, 0, data.Length));
            }
            catch (InvalidDataException)
            {
                detected++;
            }
        }
        Assert.True(detected > (bytes.Length - 5) * 9 / 10, $"{detected} of {bytes.Length - 5} damages detected");
        var gzipBlock = new MemoryStream();
        LogSegmentCompressions.GZip.WriteBlock(data, 0, data.Length, gzipBlock);
        Assert.Throws<InvalidDataException>(() => zstd.ReadBlock(gzipBlock.ToArray(), 0, (int)gzipBlock.Length, destination, 0, data.Length));

        // Pooled decoders stay usable after failures.
        Array.Clear(destination);
        zstd.ReadBlock(bytes, 0, bytes.Length, destination, 0, data.Length);
        Assert.Equal(data, Slice(destination, 0, data.Length));
    }

    [Fact]
    public void ZstdMetadata_RoundTripsAsSkippableFrame()
    {
        var zstd = LogSegmentCompressions.Zstd;
        var data = new byte[70000];
        new Random(22).NextBytes(data);
        var chunk = new MemoryStream();
        chunk.WriteByte(0xAA);
        zstd.WriteMetadata(data, 1, data.Length - 1, chunk);
        var bytes = chunk.ToArray();
        Assert.Equal(1 + zstd.MetadataOverhead + data.Length - 1, bytes.Length);
        Assert.Equal(ZstdLogSegmentCompression.SkippableFrameMagic, LittleEndian.ReadUInt32(bytes, 1));

        Assert.True(zstd.TryReadMetadata(bytes, 1, bytes.Length - 1, out int dataOffset, out int dataLength, out int chunkLength));
        Assert.Equal(data.Length - 1, dataLength);
        Assert.Equal(bytes.Length - 1, chunkLength);
        Assert.Equal(data.Skip(1), bytes.Skip(dataOffset).Take(dataLength));
        Assert.False(zstd.TryReadMetadata(bytes, 1, bytes.Length - 2, out _, out _, out _));
        var wrongTag = (byte[])bytes.Clone();
        wrongTag[1 + 8] ^= 1;
        Assert.False(zstd.TryReadMetadata(wrongTag, 1, wrongTag.Length - 1, out _, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => zstd.WriteMetadata(new byte[zstd.MaxMetadataLength + 1], 0, zstd.MaxMetadataLength + 1, new MemoryStream()));

        // A metadata chunk decompresses to nothing.
        using var stream = new ZstandardStream(new MemoryStream(bytes, 1, bytes.Length - 1), CompressionMode.Decompress);
        Assert.Equal(-1, stream.ReadByte());

        // A data block is no metadata chunk.
        var block = new MemoryStream();
        zstd.WriteBlock(new byte[0], 0, 0, block);
        Assert.False(zstd.TryReadMetadata(block.ToArray(), 0, (int)block.Length, out _, out _, out _));
    }

    [Fact]
    public void Zstd_OpenAndRead_DetectDamage()
    {
        var zstd = LogSegmentCompressions.Zstd;
        var (data, starts) = CreateSegment(23, 100, 1, 500);
        var compressed = Compress(data, starts, 1000, zstd);
        LogCompressedSegmentFooter footer;
        int firstBlock;
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed)))
        {
            footer = reader.Footer;
            firstBlock = reader.GetCompressedBlockLength(0);
            Assert.True(reader.BlockCount >= 3);
        }

        // Every byte of the table chunks and the footer chunk.
        for (long i = footer.TableOffset; i < compressed.Length; i++)
        {
            var copy = (byte[])compressed.Clone();
            copy[i] ^= 0x10;
            Assert.Throws<InvalidDataException>(() => LogCompressedSegmentReader.Open(new MemoryStream(copy)));
        }

        compressed[firstBlock + 20] ^= 0x55;
        using (var reader = LogCompressedSegmentReader.Open(new MemoryStream(compressed)))
        {
            var buffer = new byte[10];
            Assert.Equal(10, reader.Read(0, buffer, 0, 10));
            Assert.Throws<InvalidDataException>(() => reader.Read(reader.GetBlockStart(1), buffer, 0, 10));
            Assert.Equal(10, reader.Read(reader.GetBlockStart(2), buffer, 0, 10));
            Assert.Equal(Slice(data, reader.GetBlockStart(2), 10), buffer);
        }
    }

    [Fact]
    public void Zstd_ConcurrentBlocks_UsePooledContextsSafely()
    {
        var zstd = new ZstdLogSegmentCompression(1);
        var (data, _) = CreateSegment(24, 50, 100, 2000);
        Parallel.For(0, 64, i =>
        {
            int length = data.Length - i * 7;
            var block = new MemoryStream();
            zstd.WriteBlock(data, i, length, block);
            var bytes = block.ToArray();
            var destination = new byte[length];
            zstd.ReadBlock(bytes, 0, bytes.Length, destination, 0, length);
            Assert.Equal(Slice(data, i, length), destination);
        });
    }

    [Fact]
    public void Zstd_QualityAndRegistry()
    {
        Assert.Equal(ZstandardCompressionOptions.DefaultQuality, new ZstdLogSegmentCompression().Quality);
        Assert.Equal(19, new ZstdLogSegmentCompression(19).Quality);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZstdLogSegmentCompression(ZstandardCompressionOptions.MaxQuality + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZstdLogSegmentCompression(ZstandardCompressionOptions.MinQuality - 1));

        Assert.True(LogSegmentCompressions.TryGet(ZstdLogSegmentCompression.Id, out var zstd));
        Assert.Same(LogSegmentCompressions.Zstd, zstd);
        Assert.True(LogSegmentCompressions.TryGetByExtension(".ZST", out zstd));
        Assert.Same(LogSegmentCompressions.Zstd, zstd);

        // Files written at another quality are read by the registered codec.
        var (data, starts) = CreateSegment(25, 50, 1, 500);
        using var reader = LogCompressedSegmentReader.Open(new MemoryStream(Compress(data, starts, 1000, new ZstdLogSegmentCompression(19))));
        Assert.Same(LogSegmentCompressions.Zstd, reader.Compression);
        Assert.Equal(data, ReadAll(reader));
    }
#endif
}

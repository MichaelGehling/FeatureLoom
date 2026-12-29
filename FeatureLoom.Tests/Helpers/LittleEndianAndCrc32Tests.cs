using System;
using System.Text;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Tests.Helpers;

public class LittleEndianTests
{
    [Theory]
    [InlineData(0UL, 1)]
    [InlineData(0xABUL, 1)]
    [InlineData(0x123456UL, 3)]
    [InlineData(ulong.MaxValue, 8)]
    public void WriteRead_RoundTrips(ulong value, int size)
    {
        var buffer = new byte[10];
        LittleEndian.Write(buffer, 1, value, size);
        Assert.Equal(value, LittleEndian.Read(buffer, 1, size));
    }

    [Fact]
    public void Write_UsesLittleEndianOrder()
    {
        var buffer = new byte[4];
        LittleEndian.WriteUInt32(buffer, 0, 0x04030201);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, buffer);
    }

    [Fact]
    public void Write_TruncatesToSize()
    {
        var buffer = new byte[3];
        LittleEndian.Write(buffer, 0, 0x11223344, 2);
        Assert.Equal(new byte[] { 0x44, 0x33, 0 }, buffer);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 9)]
    [InlineData(2, 2)]
    [InlineData(-1, 1)]
    [InlineData(int.MaxValue, 8)]
    [InlineData(0, -1)]
    public void InvalidRange_Throws(int offset, int size)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.Read(new byte[3], offset, size));
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.Write(new byte[3], offset, 0, size));
    }

    [Fact]
    public void FixedSizeMethods_ThrowOnInvalidRange()
    {
        var buffer = new byte[7];
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.ReadUInt64(buffer, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.WriteUInt64(buffer, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.ReadUInt32(buffer, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.WriteUInt32(buffer, 4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.ReadUInt16(buffer, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => LittleEndian.WriteUInt16(buffer, -1, 0));
        Assert.Throws<ArgumentNullException>(() => LittleEndian.Read(null, 0, 1));
        Assert.Throws<ArgumentNullException>(() => LittleEndian.WriteUInt32(null, 0, 0));
    }

    // Covers the word-based paths for every size, including the buffer end where an 8-byte read would exceed the array.
    [Fact]
    public void WriteRead_MatchBytewiseReference_ForAllSizesAndOffsets()
    {
        const ulong value = 0x8877665544332211UL;
        const int length = 12;
        for (int size = 1; size <= 8; size++)
        {
            for (int offset = 0; offset <= length - size; offset++)
            {
                var buffer = new byte[length];
                for (int i = 0; i < length; i++) buffer[i] = 0xEE;
                LittleEndian.Write(buffer, offset, value, size);

                for (int i = 0; i < length; i++)
                {
                    byte expected = i >= offset && i < offset + size ? (byte)(value >> ((i - offset) * 8)) : (byte)0xEE;
                    Assert.Equal(expected, buffer[i]);
                }

                ulong mask = size == 8 ? ulong.MaxValue : (1UL << (size * 8)) - 1;
                Assert.Equal(value & mask, LittleEndian.Read(buffer, offset, size));
            }
        }
    }

    [Fact]
    public void FixedSizeMethods_MatchGenericMethods()
    {
        var buffer = new byte[8];
        LittleEndian.WriteUInt16(buffer, 6, 0xA1B2);
        Assert.Equal(0xA1B2UL, LittleEndian.Read(buffer, 6, 2));
        Assert.Equal((ushort)0xA1B2, LittleEndian.ReadUInt16(buffer, 6));

        LittleEndian.WriteUInt32(buffer, 4, 0xA1B2C3D4);
        Assert.Equal(new byte[] { 0xD4, 0xC3, 0xB2, 0xA1 }, new[] { buffer[4], buffer[5], buffer[6], buffer[7] });
        Assert.Equal(0xA1B2C3D4u, LittleEndian.ReadUInt32(buffer, 4));

        LittleEndian.WriteUInt64(buffer, 0, 0x0102030405060708UL);
        Assert.Equal(new byte[] { 8, 7, 6, 5, 4, 3, 2, 1 }, buffer);
        Assert.Equal(0x0102030405060708UL, LittleEndian.ReadUInt64(buffer, 0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    public void BytewiseFallback_UsedOnBigEndianPlatforms_IsLittleEndian(int size)
    {
        // The big-endian branches can't run on the (little-endian) test machines, so the private fallbacks are checked directly.
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var write = typeof(LittleEndian).GetMethod("WriteBytewise", flags);
        var read = typeof(LittleEndian).GetMethod("ReadBytewise", flags);
        const ulong value = 0x0807060504030201UL;
        ulong expected = size == 8 ? value : value & ((1UL << (size * 8)) - 1);

        var buffer = new byte[10];
        write.Invoke(null, new object[] { buffer, 1, value, size });

        for (int i = 0; i < size; i++) Assert.Equal((byte)(i + 1), buffer[1 + i]);
        Assert.Equal(0, buffer[0]);
        Assert.Equal(0, buffer[1 + size]);
        Assert.Equal(expected, (ulong)read.Invoke(null, new object[] { buffer, 1, size }));
        Assert.Equal(expected, LittleEndian.Read(buffer, 1, size));
    }
}

public class Crc32Tests
{
    [Fact]
    public void Compute_MatchesStandardCheckValue()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Compute_EmptyIsZero()
    {
        Assert.Equal(0u, Crc32.Compute(new byte[0]));
    }

    [Fact]
    public void Compute_IncrementalEqualsWhole()
    {
        var data = Encoding.ASCII.GetBytes("123456789");
        uint part = Crc32.Compute(data, 0, 4);
        Assert.Equal(Crc32.Compute(data), Crc32.Compute(data, 4, 5, part));
    }

    [Fact]
    public void Compute_MatchesBytewiseReference_ForAllLengthsAndOffsets()
    {
        var data = new byte[300];
        new Random(42).NextBytes(data);
        for (int offset = 0; offset < 9; offset++)
        {
            for (int count = 0; count <= data.Length - offset; count += count < 40 ? 1 : 37)
            {
                Assert.Equal(Reference(data, offset, count, 0), Crc32.Compute(data, offset, count));
                Assert.Equal(Reference(data, offset, count, 0x12345678u), Crc32.Compute(data, offset, count, 0x12345678u));
            }
        }
    }

    private static uint Reference(byte[] data, int offset, int count, uint crc)
    {
        uint c = ~crc;
        for (int i = offset; i < offset + count; i++)
        {
            c ^= data[i];
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return ~c;
    }
}

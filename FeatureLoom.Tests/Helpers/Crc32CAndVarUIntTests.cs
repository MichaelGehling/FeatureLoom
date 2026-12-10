using System;
using System.Text;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Tests.Helpers;

public class Crc32CTests
{
    [Fact]
    public void Compute_MatchesStandardCheckValue()
    {
        var data = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0xE3069283u, Crc32C.Compute(data));
        Assert.Equal(0xE3069283u, Crc32C.ComputeSoftware(data, 0, data.Length));
    }

    [Fact]
    public void Compute_EmptyIsZero()
    {
        Assert.Equal(0u, Crc32C.Compute(new byte[0]));
        Assert.Equal(0u, Crc32C.ComputeSoftware(new byte[0], 0, 0));
    }

    [Fact]
    public void Compute_IncrementalEqualsWhole()
    {
        var data = Encoding.ASCII.GetBytes("123456789abcdefghijklmnop");
        for (int split = 0; split <= data.Length; split++)
        {
            uint part = Crc32C.Compute(data, 0, split);
            Assert.Equal(Crc32C.Compute(data), Crc32C.Compute(data, split, data.Length - split, part));
        }
    }

    [Fact]
    public void Compute_MatchesBitwiseReference_ForAllLengthsAndOffsets()
    {
        var data = new byte[300];
        new Random(42).NextBytes(data);
        for (int offset = 0; offset < 9; offset++)
        {
            for (int count = 0; count <= data.Length - offset; count += count < 40 ? 1 : 37)
            {
                uint expected = Reference(data, offset, count, 0);
                Assert.Equal(expected, Crc32C.Compute(data, offset, count));
                Assert.Equal(expected, Crc32C.ComputeSoftware(data, offset, count));
                uint expectedContinued = Reference(data, offset, count, 0x12345678u);
                Assert.Equal(expectedContinued, Crc32C.Compute(data, offset, count, 0x12345678u));
                Assert.Equal(expectedContinued, Crc32C.ComputeSoftware(data, offset, count, 0x12345678u));
            }
        }
    }

    [Fact]
    public void Compute_RejectsInvalidRange()
    {
        Assert.Throws<ArgumentNullException>(() => Crc32C.Compute(null, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Crc32C.Compute(new byte[4], 2, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Crc32C.Compute(new byte[4], -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Crc32C.ComputeSoftware(new byte[4], 0, 5));
    }

    [Fact]
    public void IsHardwareAccelerated_MatchesPlatformSupport()
    {
#if CORE_NETSTANDARD2_0 || CORE_NETSTANDARD2_1
        Assert.False(Crc32C.IsHardwareAccelerated);
#else
        bool supported = BitConverter.IsLittleEndian &&
            (System.Runtime.Intrinsics.X86.Sse42.IsSupported || System.Runtime.Intrinsics.Arm.Crc32.IsSupported);
        Assert.Equal(supported, Crc32C.IsHardwareAccelerated);
#endif
    }

    private static uint Reference(byte[] data, int offset, int count, uint crc)
    {
        uint c = ~crc;
        for (int i = offset; i < offset + count; i++)
        {
            c ^= data[i];
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0x82F63B78u ^ (c >> 1) : c >> 1;
        }
        return ~c;
    }
}

public class VarUIntTests
{
    [Theory]
    [InlineData(0UL, 1)]
    [InlineData(127UL, 1)]
    [InlineData(128UL, 2)]
    [InlineData(16383UL, 2)]
    [InlineData(16384UL, 3)]
    [InlineData(uint.MaxValue, 5)]
    [InlineData(ulong.MaxValue, 10)]
    public void WriteRead_RoundTrips(ulong value, int size)
    {
        Assert.Equal(size, VarUInt.GetSize(value));
        var buffer = new byte[12];
        Assert.Equal(size, VarUInt.Write(buffer, 1, value));
        Assert.Equal(size, VarUInt.TryRead(buffer, 1, buffer.Length - 1, out ulong read));
        Assert.Equal(value, read);
        Assert.Equal(size, VarUInt.TryRead(buffer, 1, size, out read));
        Assert.Equal(value, read);
        Assert.Equal(0, VarUInt.TryRead(buffer, 1, size - 1, out _));
    }

    [Fact]
    public void Write_UsesLeb128Layout()
    {
        var buffer = new byte[3];
        VarUInt.Write(buffer, 0, 300);
        Assert.Equal(new byte[] { 0xAC, 0x02, 0x00 }, buffer);
    }

    [Fact]
    public void TryRead_RejectsOverlongAndOverflowingEncodings()
    {
        var overlong = new byte[11];
        for (int i = 0; i < overlong.Length; i++) overlong[i] = 0x80;
        Assert.Equal(-1, VarUInt.TryRead(overlong, 0, overlong.Length, out _));
        Assert.Equal(0, VarUInt.TryRead(overlong, 0, 9, out _));

        var overflow = new byte[10];
        for (int i = 0; i < 9; i++) overflow[i] = 0xFF;
        overflow[9] = 0x02;
        Assert.Equal(-1, VarUInt.TryRead(overflow, 0, overflow.Length, out _));
    }

    [Fact]
    public void Write_RejectsTooSmallBuffer()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VarUInt.Write(new byte[1], 0, 128));
        Assert.Throws<ArgumentOutOfRangeException>(() => VarUInt.TryRead(new byte[1], 0, 2, out _));
    }
}

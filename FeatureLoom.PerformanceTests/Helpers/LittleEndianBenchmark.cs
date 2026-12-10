using BenchmarkDotNet.Attributes;
using FeatureLoom.Helpers;

namespace FeatureLoom.PerformanceTests.Helpers;

/// <summary>
/// <see cref="LittleEndian"/> with a mix of field sizes as found in index records and record headers.
/// Each operation processes 8 values (26 bytes).
/// </summary>
[MemoryDiagnoser]
public class LittleEndianBenchmark
{
    private static readonly int[] sizes = { 4, 4, 1, 1, 4, 8, 2, 2 };
    private readonly byte[] buffer = new byte[32];
    private ulong value = 0x0102030405060708UL;

    [Benchmark]
    public void WriteMixed()
    {
        int pos = 0;
        ulong v = value;
        foreach (int size in sizes)
        {
            LittleEndian.Write(buffer, pos, v, size);
            pos += size;
        }
    }

    [Benchmark]
    public ulong ReadMixed()
    {
        int pos = 0;
        ulong sum = 0;
        foreach (int size in sizes)
        {
            sum += LittleEndian.Read(buffer, pos, size);
            pos += size;
        }
        return sum;
    }

    [Benchmark]
    public ulong FixedSize()
    {
        LittleEndian.WriteUInt32(buffer, 0, (uint)value);
        LittleEndian.WriteUInt64(buffer, 4, value);
        LittleEndian.WriteUInt16(buffer, 12, (ushort)value);
        return LittleEndian.ReadUInt32(buffer, 0) + LittleEndian.ReadUInt64(buffer, 4) + LittleEndian.ReadUInt16(buffer, 12);
    }

    // Writes the last 3 bytes of the buffer: exercises the path where an 8-byte access would exceed the array.
    [Benchmark]
    public ulong BufferEnd()
    {
        LittleEndian.Write(buffer, buffer.Length - 3, value, 3);
        return LittleEndian.Read(buffer, buffer.Length - 3, 3);
    }
}

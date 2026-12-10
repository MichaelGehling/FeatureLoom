using BenchmarkDotNet.Attributes;
using FeatureLoom.Helpers;
using System;

namespace FeatureLoom.PerformanceTests.Helpers;

/// <summary>CRC-32 (IEEE, software) vs. CRC-32C (hardware where available, and its software fallback).</summary>
[MemoryDiagnoser]
public class CrcBenchmark
{
    private byte[] data;

    [Params(16, 64, 97, 1024)]
    public int Size { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        data = new byte[Size];
        new Random(42).NextBytes(data);
    }

    [Benchmark(Baseline = true)]
    public uint Crc32Ieee() => Crc32.Compute(data, 0, data.Length);

    [Benchmark]
    public uint Crc32C_Default() => Crc32C.Compute(data, 0, data.Length);

    [Benchmark]
    public uint Crc32C_Software() => Crc32C.ComputeSoftware(data, 0, data.Length);
}

using System;
#if NET6_0_OR_GREATER
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#endif

namespace FeatureLoom.Helpers;

/// <summary>
/// CRC-32C (Castagnoli, reflected polynomial 0x82F63B78, as used by iSCSI, ext4, RocksDB). Allocation-free.
/// Uses the CPU's CRC32 instructions (SSE4.2 / ARM CRC32) on .NET 6+ where available, otherwise a table-based
/// (slicing-by-8) software implementation; both produce identical results.
/// Supports incremental computation: pass the result of a previous call as <c>crc</c> to continue.
/// </summary>
public static class Crc32C
{
    // Slicing-by-8: table[k * 256 + b] is the CRC of byte b followed by k zero bytes; processes 8 bytes per step.
    private static readonly uint[] table = CreateTable();

#if NET6_0_OR_GREATER
    // BitOperations.Crc32C has a slow software fallback; only use it when it maps to a hardware instruction.
    private static readonly bool useHardware = BitConverter.IsLittleEndian &&
        (System.Runtime.Intrinsics.X86.Sse42.IsSupported || System.Runtime.Intrinsics.Arm.Crc32.IsSupported);
#endif

    /// <summary>True if the hardware-accelerated implementation is used.</summary>
    public static bool IsHardwareAccelerated
    {
        get
        {
#if NET6_0_OR_GREATER
            return useHardware;
#else
            return false;
#endif
        }
    }

    private static uint[] CreateTable()
    {
        var t = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0x82F63B78u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        for (int i = 0; i < 256; i++)
        {
            for (int k = 1; k < 8; k++)
            {
                uint prev = t[(k - 1) * 256 + i];
                t[k * 256 + i] = t[prev & 0xFF] ^ (prev >> 8);
            }
        }
        return t;
    }

    /// <summary>Computes the CRC of <paramref name="count"/> bytes, optionally continuing a previous CRC.</summary>
    public static uint Compute(byte[] data, int offset, int count, uint crc = 0)
    {
        if (data == null) throw new ArgumentNullException(nameof(data));
        if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");

#if NET6_0_OR_GREATER
        if (useHardware) return ~ComputeHardware(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(data), offset), count, ~crc);
#endif
        return ~SoftwareCore(data, offset, count, ~crc);
    }

    /// <summary>Computes the CRC of the whole array.</summary>
    public static uint Compute(byte[] data) => Compute(data, 0, data?.Length ?? 0);

#if NET6_0_OR_GREATER
    // Range is validated by the caller.
    private static uint ComputeHardware(ref byte p, int count, uint c)
    {
        while (count >= 8)
        {
            c = BitOperations.Crc32C(c, Unsafe.ReadUnaligned<ulong>(ref p));
            p = ref Unsafe.Add(ref p, 8);
            count -= 8;
        }
        if (count >= 4)
        {
            c = BitOperations.Crc32C(c, Unsafe.ReadUnaligned<uint>(ref p));
            p = ref Unsafe.Add(ref p, 4);
            count -= 4;
        }
        while (count > 0)
        {
            c = BitOperations.Crc32C(c, p);
            p = ref Unsafe.Add(ref p, 1);
            count--;
        }
        return c;
    }
#endif

    private static uint SoftwareCore(byte[] data, int offset, int count, uint c)
    {
        var t = table;
        int i = offset;
        int end = offset + count;
        int end8 = end - 8;
        while (i <= end8)
        {
            uint low = c ^ (uint)(data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24);
            uint high = (uint)(data[i + 4] | data[i + 5] << 8 | data[i + 6] << 16 | data[i + 7] << 24);
            c = t[7 * 256 + (low & 0xFF)] ^ t[6 * 256 + ((low >> 8) & 0xFF)] ^ t[5 * 256 + ((low >> 16) & 0xFF)] ^ t[4 * 256 + (low >> 24)]
              ^ t[3 * 256 + (high & 0xFF)] ^ t[2 * 256 + ((high >> 8) & 0xFF)] ^ t[1 * 256 + ((high >> 16) & 0xFF)] ^ t[high >> 24];
            i += 8;
        }
        for (; i < end; i++) c = t[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return c;
    }

    /// <summary>Software implementation regardless of hardware support; for verification and benchmarks.</summary>
    public static uint ComputeSoftware(byte[] data, int offset, int count, uint crc = 0)
    {
        if (data == null) throw new ArgumentNullException(nameof(data));
        if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the buffer.");
        return ~SoftwareCore(data, offset, count, ~crc);
    }
}

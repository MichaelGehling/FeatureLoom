using System;
using System.Runtime.CompilerServices;
#if NET5_0_OR_GREATER
using System.Runtime.InteropServices;
#endif

namespace FeatureLoom.Helpers;

/// <summary>
/// Reads and writes unsigned integers of 1-8 bytes in little-endian byte order, independent of the platform's endianness.
/// Works on byte arrays on all targets (no System.Memory dependency on netstandard2.0).
/// </summary>
/// <remarks>
/// On little-endian platforms values are accessed as unaligned machine words (1, 2, 4 or 8 bytes) instead of byte by byte.
/// Reads of odd sizes load a full 8-byte word and mask it when the buffer allows, otherwise they are composed of smaller words.
/// Writes never touch bytes outside the requested range.
/// </remarks>
public static class LittleEndian
{
	/// <summary>Writes the lowest <paramref name="size"/> bytes of <paramref name="value"/> at <paramref name="offset"/>.</summary>
	/// <exception cref="ArgumentOutOfRangeException">Size is not 1-8 or the range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Write(byte[] buffer, int offset, ulong value, int size)
	{
		CheckRange(buffer, offset, size);
		if (!BitConverter.IsLittleEndian)
		{
			WriteBytewise(buffer, offset, value, size);
			return;
		}

		ref byte dst = ref GetRef(buffer, offset);
		switch (size)
		{
			case 1: dst = (byte)value; break;
			case 2: Unsafe.WriteUnaligned(ref dst, (ushort)value); break;
			case 3:
				Unsafe.WriteUnaligned(ref dst, (ushort)value);
				Unsafe.Add(ref dst, 2) = (byte)(value >> 16);
				break;
			case 4: Unsafe.WriteUnaligned(ref dst, (uint)value); break;
			case 5:
				Unsafe.WriteUnaligned(ref dst, (uint)value);
				Unsafe.Add(ref dst, 4) = (byte)(value >> 32);
				break;
			case 6:
				Unsafe.WriteUnaligned(ref dst, (uint)value);
				Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4), (ushort)(value >> 32));
				break;
			case 7:
				Unsafe.WriteUnaligned(ref dst, (uint)value);
				Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4), (ushort)(value >> 32));
				Unsafe.Add(ref dst, 6) = (byte)(value >> 48);
				break;
			default: Unsafe.WriteUnaligned(ref dst, value); break;
		}
	}

	/// <summary>Reads an unsigned integer of <paramref name="size"/> bytes at <paramref name="offset"/>.</summary>
	/// <exception cref="ArgumentOutOfRangeException">Size is not 1-8 or the range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ulong Read(byte[] buffer, int offset, int size)
	{
		CheckRange(buffer, offset, size);
		if (!BitConverter.IsLittleEndian) return ReadBytewise(buffer, offset, size);

		ref byte src = ref GetRef(buffer, offset);
		// Over-reading within the array is safe and avoids the size switch; the surplus bytes are masked off.
		if (offset <= buffer.Length - 8) return Unsafe.ReadUnaligned<ulong>(ref src) & (ulong.MaxValue >> (64 - size * 8));
		return ReadComposed(ref src, size);
	}

	/// <summary>Writes a 16-bit value.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void WriteUInt16(byte[] buffer, int offset, ushort value)
	{
		CheckRange(buffer, offset, 2);
		if (BitConverter.IsLittleEndian) Unsafe.WriteUnaligned(ref GetRef(buffer, offset), value);
		else WriteBytewise(buffer, offset, value, 2);
	}

	/// <summary>Writes a 32-bit value.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void WriteUInt32(byte[] buffer, int offset, uint value)
	{
		CheckRange(buffer, offset, 4);
		if (BitConverter.IsLittleEndian) Unsafe.WriteUnaligned(ref GetRef(buffer, offset), value);
		else WriteBytewise(buffer, offset, value, 4);
	}

	/// <summary>Writes a 64-bit value.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void WriteUInt64(byte[] buffer, int offset, ulong value)
	{
		CheckRange(buffer, offset, 8);
		if (BitConverter.IsLittleEndian) Unsafe.WriteUnaligned(ref GetRef(buffer, offset), value);
		else WriteBytewise(buffer, offset, value, 8);
	}

	/// <summary>Reads a 16-bit value.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ushort ReadUInt16(byte[] buffer, int offset)
	{
		CheckRange(buffer, offset, 2);
		return BitConverter.IsLittleEndian ? Unsafe.ReadUnaligned<ushort>(ref GetRef(buffer, offset)) : (ushort)ReadBytewise(buffer, offset, 2);
	}

	/// <summary>Reads a 32-bit value.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static uint ReadUInt32(byte[] buffer, int offset)
	{
		CheckRange(buffer, offset, 4);
		return BitConverter.IsLittleEndian ? Unsafe.ReadUnaligned<uint>(ref GetRef(buffer, offset)) : (uint)ReadBytewise(buffer, offset, 4);
	}

	/// <summary>Reads a 64-bit value.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The range exceeds the buffer.</exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ulong ReadUInt64(byte[] buffer, int offset)
	{
		CheckRange(buffer, offset, 8);
		return BitConverter.IsLittleEndian ? Unsafe.ReadUnaligned<ulong>(ref GetRef(buffer, offset)) : ReadBytewise(buffer, offset, 8);
	}

	// Callers have validated the range, so the array bounds check can be skipped where the runtime allows it.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ref byte GetRef(byte[] buffer, int offset)
	{
#if NET5_0_OR_GREATER
		return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), offset);
#else
		return ref buffer[offset];
#endif
	}

	private static ulong ReadComposed(ref byte src, int size)
	{
		switch (size)
		{
			case 1: return src;
			case 2: return Unsafe.ReadUnaligned<ushort>(ref src);
			case 3: return Unsafe.ReadUnaligned<ushort>(ref src) | ((ulong)Unsafe.Add(ref src, 2) << 16);
			case 4: return Unsafe.ReadUnaligned<uint>(ref src);
			case 5: return Unsafe.ReadUnaligned<uint>(ref src) | ((ulong)Unsafe.Add(ref src, 4) << 32);
			case 6: return Unsafe.ReadUnaligned<uint>(ref src) | ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4)) << 32);
			case 7:
				return Unsafe.ReadUnaligned<uint>(ref src)
					| ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4)) << 32)
					| ((ulong)Unsafe.Add(ref src, 6) << 48);
			default: return Unsafe.ReadUnaligned<ulong>(ref src);
		}
	}

	private static void WriteBytewise(byte[] buffer, int offset, ulong value, int size)
	{
		for (int i = 0; i < size; i++)
		{
			buffer[offset + i] = (byte)value;
			value >>= 8;
		}
	}

	private static ulong ReadBytewise(byte[] buffer, int offset, int size)
	{
		ulong value = 0;
		for (int i = size - 1; i >= 0; i--)
		{
			value = (value << 8) | buffer[offset + i];
		}
		return value;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void CheckRange(byte[] buffer, int offset, int size)
	{
		if (buffer == null) ThrowNullBuffer();
		if ((uint)(size - 1) > 7u) ThrowInvalidSize(size);
		// Unsigned 64-bit arithmetic rejects negative offsets and avoids overflow of offset + size.
		if ((ulong)(uint)offset + (uint)size > (uint)buffer.Length) ThrowInvalidOffset(offset);
	}

	private static void ThrowNullBuffer() => throw new ArgumentNullException("buffer");
	private static void ThrowInvalidSize(int size) => throw new ArgumentOutOfRangeException(nameof(size), size, "Size must be between 1 and 8.");
	private static void ThrowInvalidOffset(int offset) => throw new ArgumentOutOfRangeException(nameof(offset), offset, "Range exceeds the buffer.");
}

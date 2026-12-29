using System;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Conversion helpers for numbers.
    /// </summary>
    public static class NumberConversionExtensions
    {
        /// <summary>
        /// Converts a <see cref="long"/> to a <see cref="double"/>. Values beyond 2^53 may lose precision.
        /// </summary>
        public static double ToDouble(this long value)
        {
            return value;
        }

        /// <summary>
        /// Converts an integer to 4 bytes in the requested byte order, independent of the machine's endianness.
        /// </summary>
        /// <param name="number">The number to convert.</param>
        /// <param name="littleEndian">If true, the least significant byte comes first; otherwise the most significant byte comes first.</param>
        /// <returns>A new array of 4 bytes.</returns>
        public static byte[] ToBytes(this int number, bool littleEndian)
        {
            byte[] bytes = new byte[sizeof(int)];
            for (int i = 0; i < sizeof(int); i++)
            {
                byte b = (byte)(number >> (8 * i));
                if (littleEndian) bytes[i] = b;
                else bytes[sizeof(int) - 1 - i] = b;
            }
            return bytes;
        }

        /// <summary>
        /// Reads an integer from 4 bytes in the given byte order, independent of the machine's endianness.
        /// </summary>
        /// <param name="bytes">The source bytes.</param>
        /// <param name="startIndex">The index of the first byte to read.</param>
        /// <param name="littleEndian">If true, the least significant byte comes first; otherwise the most significant byte comes first.</param>
        /// <returns>The decoded integer.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="bytes"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Fewer than 4 bytes are available at <paramref name="startIndex"/>.</exception>
        public static int ToInt32(this byte[] bytes, int startIndex, bool littleEndian)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if (startIndex < 0 || startIndex > bytes.Length - sizeof(int)) throw new ArgumentOutOfRangeException(nameof(startIndex));

            int result = 0;
            for (int i = 0; i < sizeof(int); i++)
            {
                int b = littleEndian ? bytes[startIndex + i] : bytes[startIndex + sizeof(int) - 1 - i];
                result |= b << (8 * i);
            }
            return result;
        }

        /// <summary>
        /// Converts a double to an integer by truncation, clamping values outside the <see cref="int"/> range.
        /// <see cref="double.NaN"/> results in 0 on all runtimes.
        /// </summary>
        public static int ToIntTruncated(this double d)
        {
            if (d > int.MaxValue) return int.MaxValue;
            else if (d < int.MinValue) return int.MinValue;
            // A plain cast of NaN is runtime dependent (int.MinValue on .NET Framework, 0 on .NET 9+).
            else if (double.IsNaN(d)) return 0;
            else return (int)d;
        }
    }
}
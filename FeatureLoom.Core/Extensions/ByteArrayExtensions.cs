using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Helpers for byte arrays, generic arrays and <see cref="ArraySegment{T}"/>.
    /// </summary>
    public static class ByteArrayExtensions
    {
        /// <summary>
        /// Copies a range of an array into a new array.
        /// </summary>
        /// <param name="data">The source array.</param>
        /// <param name="offset">The index of the first element to copy.</param>
        /// <param name="count">The number of elements to copy.</param>
        /// <returns>A new array containing the copied elements.</returns>
        /// <exception cref="ArgumentException">The range exceeds the bounds of <paramref name="data"/>.</exception>
        public static T[] CopySection<T>(this T[] data, int offset, int count)
        {
            T[] section = new T[count];
            Array.Copy(data, offset, section, 0, count);
            return section;
        }

        /// <summary>
        /// Finds the first occurrence of a byte pattern in the buffer.
        /// </summary>
        /// <param name="buffer">The buffer to search.</param>
        /// <param name="pattern">The pattern to find. An empty pattern is never found.</param>
        /// <returns>The index of the first match, or -1 if the pattern was not found.</returns>
        public static int FindPatternPos(this byte[] buffer, byte[] pattern)
        {
            return buffer.FindPatternPos(0, buffer.Length, pattern);
        }

        /// <summary>
        /// Finds the first occurrence of a byte pattern that starts within the given range of the buffer.
        /// </summary>
        /// <remarks>
        /// Only the start position of a match must lie within [<paramref name="startIndex"/>, <paramref name="startIndex"/> + <paramref name="count"/>);
        /// the match itself may extend beyond that range up to the end of the buffer.
        /// </remarks>
        /// <param name="buffer">The buffer to search.</param>
        /// <param name="startIndex">The first position where a match may start.</param>
        /// <param name="count">The number of positions where a match may start.</param>
        /// <param name="pattern">The pattern to find. An empty pattern is never found.</param>
        /// <returns>The index of the first match, or -1 if the pattern was not found.</returns>
        public static int FindPatternPos(this byte[] buffer, int startIndex, int count, byte[] pattern)
        {
            int patternLen = pattern.Length;
            int bufLen = buffer.Length;
            int patternPos = -1;
            for (int i = startIndex; i < startIndex + count; i++)
            {
                for (int j = 0; j < patternLen && i + j < bufLen; j++)
                {
                    if (buffer[i + j] != pattern[j]) break;
                    else if (j == patternLen - 1) patternPos = i;
                }
                if (patternPos >= 0) break;
            }
            return patternPos;
        }

        /// <summary>
        /// Concatenates two byte arrays into a new array.
        /// </summary>
        /// <param name="array1">The first part.</param>
        /// <param name="array2">The second part.</param>
        /// <returns>A new array containing all bytes of <paramref name="array1"/> followed by all bytes of <paramref name="array2"/>.</returns>
        public static byte[] Combine(this byte[] array1, byte[] array2)
        {
            byte[] result = new byte[array1.Length + array2.Length];
            Array.Copy(array1, 0, result, 0, array1.Length);
            Array.Copy(array2, 0, result, array1.Length, array2.Length);
            return result;
        }

        /// <summary>
        /// Concatenates a byte array and the first <paramref name="length"/> bytes of a second array into a new array.
        /// </summary>
        /// <param name="array1">The first part.</param>
        /// <param name="array2">The array providing the second part.</param>
        /// <param name="length">The number of bytes taken from the start of <paramref name="array2"/>.</param>
        /// <returns>A new array of length <c>array1.Length + length</c>.</returns>
        /// <exception cref="ArgumentException"><paramref name="length"/> exceeds the length of <paramref name="array2"/>.</exception>
        public static byte[] Combine(this byte[] array1, byte[] array2, int length)
        {
            byte[] result = new byte[array1.Length + length];
            Array.Copy(array1, 0, result, 0, array1.Length);
            Array.Copy(array2, 0, result, array1.Length, length);
            return result;
        }

        /// <summary>
        /// Decodes the bytes to a string.
        /// </summary>
        /// <param name="bytes">The encoded bytes.</param>
        /// <param name="encoding">The encoding to use; UTF-8 if null.</param>
        /// <returns>The decoded string.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="bytes"/> is null.</exception>
        public static string GetString(this byte[] bytes, Encoding encoding = default)
        {
            if (encoding == default) encoding = Encoding.UTF8;
            return encoding.GetString(bytes);
        }

        /// <summary>
        /// Decodes the bytes to a string, returning null instead of throwing if decoding fails (e.g. for null input
        /// or invalid bytes with an encoding that throws on invalid input).
        /// </summary>
        /// <param name="bytes">The encoded bytes.</param>
        /// <param name="encoding">The encoding to use; UTF-8 if null.</param>
        /// <returns>The decoded string or null on failure.</returns>
        public static string GetStringOrNull(this byte[] bytes, Encoding encoding = default)
        {
            try
            {
                if (encoding == default) encoding = Encoding.UTF8;
                return encoding.GetString(bytes);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Wraps the array in a writable, non-resizable <see cref="MemoryStream"/> without copying it.
        /// </summary>
        /// <param name="buffer">The array to wrap. Writes to the stream modify this array.</param>
        /// <returns>A stream positioned at the start of <paramref name="buffer"/>.</returns>
        public static Stream ToStream(this byte[] buffer)
        {
            return new MemoryStream(buffer);
        }
        
        /// <summary>
        /// Checks whether a range of this array has the same content as a range of another array.
        /// </summary>
        /// <remarks>
        /// Two null arrays are equal; a null and a non-null array are not.
        /// If <paramref name="length"/> is -1, the remaining parts behind the offsets are compared and must have the same length.
        /// Note that this method checks equality and does not provide an ordering like <see cref="IComparable.CompareTo(object)"/>.
        /// </remarks>
        /// <param name="self">The first array.</param>
        /// <param name="other">The second array.</param>
        /// <param name="ownOffset">The start index in <paramref name="self"/>.</param>
        /// <param name="otherOffset">The start index in <paramref name="other"/>.</param>
        /// <param name="length">The number of bytes to compare, or -1 to compare the remaining parts.</param>
        /// <returns>True if the compared ranges are equal; false if they differ or <paramref name="other"/> is too short.</returns>
        /// <exception cref="ArgumentException">The range exceeds the length of <paramref name="self"/>.</exception>
        public static bool CompareTo(this byte[] self, byte[] other, int ownOffset = 0, int otherOffset = 0, int length = -1)
        {
            if (self == other && ownOffset == otherOffset) return true;
            if (self == null || other == null) return false;
            if (length == -1)
            {
                if (self.Length - ownOffset != other.Length - otherOffset) return false;
                length = self.Length - ownOffset;
            }
            if (self.Length < ownOffset + length) throw new ArgumentException("Offset + length exceeds own length!");
            if (other.Length < otherOffset + length) return false;

            for(int i=0; i < length; i++)
            {
                if (self[i + ownOffset] != other[i + otherOffset]) return false;
            }
            return true;
        }

#if NETSTANDARD2_0
        /// <summary>
        /// Copies the segment's elements into an array (polyfill for the instance method available since .NET Standard 2.1).
        /// </summary>
        /// <param name="source">The segment to copy.</param>
        /// <param name="destination">The target array.</param>
        /// <param name="destinationIndex">The index in <paramref name="destination"/> where copying starts.</param>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="destinationIndex"/> is negative or beyond the end of <paramref name="destination"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="destination"/> is too small.</exception>
        public static void CopyTo<T>(this ArraySegment<T> source, T[] destination, int destinationIndex)
        {
            // Check for null arguments
            if (destination == null)
                throw new ArgumentNullException(nameof(destination));
            if (destinationIndex < 0 || destinationIndex > destination.Length)
                throw new ArgumentOutOfRangeException(nameof(destinationIndex));
            if (source.Count + destinationIndex > destination.Length)
                throw new ArgumentException("Destination array is not large enough to hold the source data.");

            // Copy elements from source to destination
            Array.Copy(source.Array, source.Offset, destination, destinationIndex, source.Count);
        }
#endif

        /// <summary>
        /// Copies elements from an array to the start of the segment.
        /// </summary>
        /// <param name="slice">The target segment.</param>
        /// <param name="source">The source array.</param>
        /// <param name="sourceOffset">The index of the first element to copy from <paramref name="source"/>.</param>
        /// <param name="count">The number of elements to copy.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> exceeds the segment's count.</exception>
        public static void CopyFrom<T>(this ArraySegment<T> slice, T[] source, int sourceOffset, int count)
        {
            if (slice.Count < count) throw new ArgumentOutOfRangeException("count");
            Array.Copy(source, sourceOffset, slice.Array, slice.Offset, count);
        }

        /// <summary>
        /// Copies elements from a list to the start of the segment. Arrays and <see cref="List{T}"/> are copied in bulk.
        /// </summary>
        /// <param name="slice">The target segment.</param>
        /// <param name="source">The source list.</param>
        /// <param name="sourceOffset">The index of the first element to copy from <paramref name="source"/>.</param>
        /// <param name="count">The number of elements to copy.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> exceeds the segment's count.</exception>
        public static void CopyFrom<T>(this ArraySegment<T> slice, IList<T> source, int sourceOffset, int count)
        {
            if (slice.Count < count) throw new ArgumentOutOfRangeException("count");
            if (source is T[] sourceArray) CopyFrom(slice, sourceArray, sourceOffset, count);
            else if (source is List<T> sourceList) sourceList.CopyTo(sourceOffset, slice.Array, slice.Offset, count);
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int sourceIndex = sourceOffset + i;
                    slice.Array[slice.Offset + i] = source[sourceIndex];
                }
            }
        }

        /// <summary>
        /// Copies all elements of another segment to the start of this segment.
        /// </summary>
        /// <param name="slice">The target segment.</param>
        /// <param name="source">The source segment.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="source"/> has more elements than <paramref name="slice"/>.</exception>
        public static void CopyFrom<T>(this ArraySegment<T> slice, ArraySegment<T> source)
        {
            if (slice.Count < source.Count) throw new ArgumentOutOfRangeException("count");
            Array.Copy(source.Array, source.Offset, slice.Array, slice.Offset, source.Count);
        }

        /// <summary>
        /// Copies elements from an array into the segment, starting at <paramref name="offset"/> within the segment.
        /// </summary>
        /// <param name="slice">The target segment.</param>
        /// <param name="offset">The target position relative to the segment's start.</param>
        /// <param name="source">The source array.</param>
        /// <param name="sourceOffset">The index of the first element to copy from <paramref name="source"/>.</param>
        /// <param name="count">The number of elements to copy.</param>
        /// <exception cref="ArgumentOutOfRangeException">The target range does not fit into the segment.</exception>
        public static void CopyFrom<T>(this ArraySegment<T> slice, int offset, T[] source, int sourceOffset, int count)
        {
            CheckTargetRange(slice, offset, count);
            Array.Copy(source, sourceOffset, slice.Array, slice.Offset + offset, count);
        }

        /// <summary>
        /// Copies elements from a list into the segment, starting at <paramref name="offset"/> within the segment.
        /// Arrays and <see cref="List{T}"/> are copied in bulk.
        /// </summary>
        /// <param name="slice">The target segment.</param>
        /// <param name="offset">The target position relative to the segment's start.</param>
        /// <param name="source">The source list.</param>
        /// <param name="sourceOffset">The index of the first element to copy from <paramref name="source"/>.</param>
        /// <param name="count">The number of elements to copy.</param>
        /// <exception cref="ArgumentOutOfRangeException">The target range does not fit into the segment.</exception>
        public static void CopyFrom<T>(this ArraySegment<T> slice, int offset, IList<T> source, int sourceOffset, int count)
        {
            CheckTargetRange(slice, offset, count);
            if (source is T[] sourceArray) CopyFrom(slice, offset, sourceArray, sourceOffset, count);
            else if (source is List<T> sourceList) sourceList.CopyTo(sourceOffset, slice.Array, offset + slice.Offset, count);
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int sourceIndex = sourceOffset + i;
                    slice.Array[slice.Offset + offset + i] = source[sourceIndex];
                }
            }
        }

        /// <summary>
        /// Copies all elements of another segment into this segment, starting at <paramref name="offset"/> within this segment.
        /// </summary>
        /// <param name="slice">The target segment.</param>
        /// <param name="offset">The target position relative to the segment's start.</param>
        /// <param name="source">The source segment.</param>
        /// <exception cref="ArgumentOutOfRangeException">The target range does not fit into the segment.</exception>
        public static void CopyFrom<T>(this ArraySegment<T> slice, int offset, ArraySegment<T> source)
        {
            CheckTargetRange(slice, offset, source.Count);
            Array.Copy(source.Array, source.Offset, slice.Array, slice.Offset + offset, source.Count);
        }

        private static void CheckTargetRange<T>(ArraySegment<T> slice, int offset, int count)
        {
            if ((uint)offset > (uint)slice.Count) throw new ArgumentOutOfRangeException(nameof(offset));
            if (slice.Count - offset < count) throw new ArgumentOutOfRangeException(nameof(count));
        }


        /// <summary>
        /// Copies the elements of a segment into a new array.
        /// </summary>
        /// <remarks>Not an extension method; call it as <c>ByteArrayExtensions.ToArray(segment)</c>.</remarks>
        /// <param name="segment">The segment to copy.</param>
        /// <returns>A new array with the segment's elements.</returns>
        /// <exception cref="ArgumentNullException">The segment has no underlying array (default segment).</exception>
        public static T[] ToArray<T>(ArraySegment<T> segment)
        {
            if (segment.Array == null)
                throw new ArgumentNullException(nameof(segment.Array), "Array is null.");

            T[] result = new T[segment.Count];
            Array.Copy(segment.Array, segment.Offset, result, 0, segment.Count);
            return result;
        }

        /// <summary>
        /// Gets the element at a position relative to the segment's start (polyfill for the indexer available since .NET Standard 2.1).
        /// </summary>
        /// <param name="segment">The segment.</param>
        /// <param name="index">The position within the segment.</param>
        /// <returns>The element.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside the segment.</exception>
        public static T Get<T>(this ArraySegment<T> segment, int index)
        {
#if NETSTANDARD2_0
            if ((uint)index >= (uint)segment.Count) throw new ArgumentOutOfRangeException(nameof(index));
            if (segment.Array == null) throw new InvalidOperationException("The underlying array is null.");
            return segment.Array[segment.Offset + index];
#else
            return segment[index];
#endif
        }

        /// <summary>
        /// Sets the element at a position relative to the segment's start (polyfill for the indexer available since .NET Standard 2.1).
        /// </summary>
        /// <param name="segment">The segment.</param>
        /// <param name="index">The position within the segment.</param>
        /// <param name="value">The value to store.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside the segment.</exception>
        public static void Set<T>(this ArraySegment<T> segment, int index, T value)
        {
#if NETSTANDARD2_0
            if ((uint)index >= (uint)segment.Count) throw new ArgumentOutOfRangeException(nameof(index));
            if (segment.Array == null) throw new InvalidOperationException("The underlying array is null.");
            segment.Array[segment.Offset + index] = value;
#else
            segment[index] = value;
#endif
        }

        /// <summary>
        /// Returns the part of the segment starting at <paramref name="index"/> (polyfill for the instance method available since .NET Standard 2.1).
        /// </summary>
        /// <remarks>On targets with the instance method, extension syntax binds to the instance method.</remarks>
        /// <param name="segment">The segment.</param>
        /// <param name="index">The start position within the segment.</param>
        /// <returns>A segment over the same array.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is negative or greater than the segment's count.</exception>
        public static ArraySegment<T> Slice<T>(this ArraySegment<T> segment, int index)
        {
#if NETSTANDARD2_0
            if (index < 0 || index > segment.Count) throw new ArgumentOutOfRangeException(nameof(index), "Index is out of the range of the ArraySegment.");
            return new ArraySegment<T>(segment.Array, segment.Offset + index, segment.Count - index);
#else
            // Use the built-in Slice method for .NET Standard 2.1 and later
            return segment.Slice(index);
#endif
        }

        /// <summary>
        /// Returns a part of the segment (polyfill for the instance method available since .NET Standard 2.1).
        /// </summary>
        /// <remarks>On targets with the instance method, extension syntax binds to the instance method.</remarks>
        /// <param name="segment">The segment.</param>
        /// <param name="index">The start position within the segment.</param>
        /// <param name="length">The number of elements.</param>
        /// <returns>A segment over the same array.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The range is outside the segment.</exception>
        public static ArraySegment<T> Slice<T>(this ArraySegment<T> segment, int index, int length)
        {
#if NETSTANDARD2_0
            if (index < 0 || length < 0 || index + length > segment.Count) throw new ArgumentOutOfRangeException(nameof(index), "Index or length is out of the range of the ArraySegment.");       
            return new ArraySegment<T>(segment.Array, segment.Offset + index, length);
#else
            // Use the built-in Slice method for .NET Standard 2.1 and later
            return segment.Slice(index, length);
#endif
        }

    }
}
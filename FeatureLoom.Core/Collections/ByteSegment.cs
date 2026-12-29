using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;

namespace FeatureLoom.Collections;

/// <summary>
/// Represents a non-allocating value-type view over a segment of a byte array.
/// - Equality is optimized: first by length, then (when available) by cached hash code for an O(1) early-out,
///   and finally by a fast byte comparison (Span.SequenceEqual on modern targets or a tight loop on .NET Standard 2.0).
/// - Hash code generation is implicit and cached on first use (lazy); use <see cref="EnsureHashCode"/> to precompute
///   when the segment will be used as a key.
/// </summary>
public struct ByteSegment : IEquatable<ByteSegment>, IEquatable<System.ArraySegment<byte>>, IEquatable<byte[]>, IReadOnlyList<byte>
{
    /// <summary>
    /// An empty <see cref="FeatureLoom.Collections.ByteSegment"/> instance.
    /// </summary>
    public static readonly ByteSegment Empty = new ByteSegment(Array.Empty<byte>());

    private readonly ArraySegment<byte> segment;
    private int? hashCode;

    /// <summary>
    /// Initializes a new instance from an <see cref="System.ArraySegment{T}"/>.
    /// </summary>
    /// <param name="segment">The underlying byte segment.</param>
    /// <param name="initHash">If true, precompute and cache the hash code eagerly (useful for dictionary keys).</param>
    public ByteSegment(ArraySegment<byte> segment, bool initHash = false)
    {
        this.segment = segment;
        if (initHash) EnsureHashCode();
    }

    /// <summary>
    /// Initializes a new instance from a byte array, offset, and count.
    /// </summary>
    /// <param name="array">Source array.</param>
    /// <param name="offset">Start offset in the array.</param>
    /// <param name="count">Number of bytes.</param>
    /// <param name="initHash">If true, precompute and cache the hash code eagerly (useful for dictionary keys).</param>
    public ByteSegment(byte[] array, int offset, int count, bool initHash = false) 
    {
        segment = new ArraySegment<byte>(array, offset, count);
        if (initHash) EnsureHashCode();
    }

    /// <summary>
    /// Initializes a new instance from a byte array, with an offset.
    /// </summary>
    /// <param name="array">Source array.</param>
    /// <param name="offset">Start offset in the array.</param>
    /// <param name="initHash">If true, precompute and cache the hash code eagerly (useful for dictionary keys).</param>
    public ByteSegment(byte[] array, int offset, bool initHash = false)
    {
        segment = new ArraySegment<byte>(array, offset, array.Length - offset);
        if (initHash) EnsureHashCode();
    }

    /// <summary>
    /// Initializes a new instance from a byte array.
    /// </summary>
    /// <param name="array">Source array.</param>
    /// <param name="initHash">If true, precompute and cache the hash code eagerly (useful for dictionary keys).</param>
    public ByteSegment(byte[] array, bool initHash = false)
    {
        segment = new ArraySegment<byte>(array);
        if (initHash) EnsureHashCode();
    }

    /// <summary>
    /// Initializes a new instance from a string, using UTF-8 encoding.
    /// </summary>
    /// <param name="str">The source string.</param>
    /// <param name="initHash">If true, precompute and cache the hash code eagerly (useful for dictionary keys).</param>
    public ByteSegment(string str, bool initHash = false)
    {
        segment = new ArraySegment<byte>(str.ToByteArray());
        if (initHash) EnsureHashCode();
    }

    /// <summary>
    /// Implicit conversion from <see cref="System.ArraySegment{T}"/> to <see cref="FeatureLoom.Collections.ByteSegment"/>.
    /// </summary>
    public static implicit operator ByteSegment(ArraySegment<byte> segment)
    {
        return new ByteSegment(segment);
    }

    /// <summary>
    /// Implicit conversion from <see cref="byte"/>[] to <see cref="FeatureLoom.Collections.ByteSegment"/>.
    /// </summary>
    public static implicit operator ByteSegment(byte[] byteArray)
    {
        return new ByteSegment(new ArraySegment<byte>(byteArray));
    }

    /// <summary>
    /// Implicit conversion from <see cref="FeatureLoom.Collections.ByteSegment"/> to <see cref="System.ArraySegment{T}"/>.
    /// </summary>
    public static implicit operator ArraySegment<byte>(ByteSegment wrapper)
    {
        return wrapper.segment;
    }

    /// <summary>
    /// Implicit conversion from <see cref="FeatureLoom.Collections.ByteSegment"/> to <see cref="byte"/>[].
    /// Always returns a copy of the segment as a new array.
    /// </summary>
    public static implicit operator byte[](ByteSegment wrapper)
    {
        return wrapper.segment.ToArray();
    }

#if !NETSTANDARD2_0
    /// <summary>
    /// Returns the segment as a <see cref="System.Span{T}"/> (only available on supported frameworks).
    /// </summary>
    public Span<byte> AsSpan() => segment.AsSpan();        
#endif

    /// <summary>
    /// Gets or sets the byte at the specified index within the segment.
    /// </summary>
    /// <remarks>
    /// Setting a byte invalidates the cached hash code of this instance only. Other <see cref="ByteSegment"/> copies
    /// sharing the same array keep their (now stale) cached hash code.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside the segment.</exception>
    public byte this[int index]
    {
        get => segment.Get(index);
        set
        {
            segment.Set(index, value);
            hashCode = null;
        }
    }

    /// <summary>
    /// Returns a subsegment starting at the specified index to the end of the segment.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ByteSegment SubSegment(int startIndex) => new ByteSegment(segment.Array, startIndex + segment.Offset, segment.Count - startIndex);

    /// <summary>
    /// Mimics the behavior of <c>Span.Slice(int)</c> for consistency, returning a subsegment starting at the specified index to the end of the segment.
    /// </summary>
    /// <param name="startIndex">The starting index of the subsegment.</param>
    /// <returns>A new <see cref="ByteSegment"/> representing the subsegment.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ByteSegment Slice(int startIndex) => SubSegment(startIndex);

    /// <summary>
    /// Returns a subsegment starting at the specified index with the specified length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ByteSegment SubSegment(int startIndex, int length) => new ByteSegment(segment.Array, startIndex + segment.Offset, length);

    /// <summary>
    /// Mimics the behavior of <c>Span.Slice(int, int)</c> for consistency, returning a subsegment starting at the specified index with the specified length.
    /// </summary>
    /// <param name="startIndex">The starting index of the subsegment.</param>
    /// <param name="length">The length of the subsegment.</param>
    /// <returns>A new <see cref="ByteSegment"/> representing the subsegment.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ByteSegment Slice(int startIndex, int length) => SubSegment(startIndex, length);

    /// <summary>
    /// Tries to find the index of the first occurrence of another <see cref="FeatureLoom.Collections.ByteSegment"/> within this segment.
    /// </summary>
    /// <param name="other">The segment to search for.</param>
    /// <param name="index">The index of the first occurrence, if found; otherwise -1.</param>
    /// <returns>True if found; otherwise, false.</returns>
    /// <remarks>
    /// Same semantics as <c>Span.IndexOf</c>: an empty <paramref name="other"/> is always found at index 0
    /// (also within an empty segment).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryFindIndex(ByteSegment other, out int index)
    {
        int otherCount = other.segment.Count;
        if (otherCount == 0)
        {
            index = 0;
            return true;
        }
#if !NETSTANDARD2_0
        index = segment.AsSpan().IndexOf(other.segment.AsSpan());
        return index >= 0;
#else
        byte[] array = segment.Array;
        byte[] otherArray = other.segment.Array;
        int offset = segment.Offset;
        int otherOffset = other.segment.Offset;
        int lastStart = segment.Count - otherCount;
        for (index = 0; index <= lastStart; index++)
        {
            int j = 0;
            while (j < otherCount && array[offset + index + j] == otherArray[otherOffset + j]) j++;
            if (j == otherCount) return true;
        }
        index = -1;
        return false;
#endif
    }

    /// <summary>
    /// Tries to find the index of the first occurrence of a byte value within this segment.
    /// </summary>
    /// <param name="b">The byte to search for.</param>
    /// <param name="index">The index of the first occurrence, if found; otherwise -1.</param>
    /// <returns>True if found; otherwise, false.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryFindIndex(byte b, out int index)
    {
        if (segment.Count == 0)
        {
            index = -1;
            return false;
        }
        index = Array.IndexOf(segment.Array, b, segment.Offset, segment.Count);
        if (index < 0) return false;
        index -= segment.Offset;
        return true;
    }

    /// <summary>
    /// Gets a value indicating whether the segment is valid (i.e., the underlying array is not null).
    /// </summary>
    public bool IsValid => segment.Array != null;

    /// <summary>
    /// Gets the number of bytes in the segment.
    /// </summary>
    public int Count => segment.Count;

    /// <summary>
    /// Gets the number of elements in the segment. (Same as <see cref="Count"/>; included to mimic Span's Length property for consistency.)
    /// </summary>
    public int Length => segment.Count;

    /// <summary>
    /// Gets a value indicating whether the segment is empty or invalid.
    /// </summary>
    public bool IsEmptyOrInvalid => !IsValid || segment.Count == 0;

    /// <summary>
    /// Gets the underlying <see cref="System.ArraySegment{T}"/>.
    /// </summary>
    public ArraySegment<byte> AsArraySegment => segment;

    /// <summary>
    /// Returns a new array containing the bytes in the segment.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte[] ToArray() => segment.ToArray();

    /// <summary>
    /// Returns a segment whose underlying array contains exactly the bytes of this segment, so the (possibly much larger)
    /// original array is no longer referenced. A cached hash code is carried over.
    /// </summary>
    /// <param name="forceCopy">If true, a copy is always created, even if this segment already covers its entire array.
    /// Use it to decouple the result from later changes to the original array.</param>
    /// <returns>This segment if it already covers its entire array (and <paramref name="forceCopy"/> is false) or is invalid;
    /// otherwise a new segment over a copied array.</returns>
    public ByteSegment CropArray(bool forceCopy)
    {
        if (!IsValid) return this;
        if (!forceCopy && segment.Offset == 0 && segment.Count == segment.Array.Length) return this;
        var cropped = new ByteSegment(segment.ToArray(), false);
        cropped.hashCode = this.hashCode;
        return cropped;
    }

    /// <summary>
    /// Enumerates the segment by splitting it at each occurrence of a separator byte.
    /// Allocation-free, forward-only enumerator intended for single-use iteration.
    /// </summary>
    /// <param name="separator">The byte to split on.</param>
    /// <param name="skipEmpty">Whether to skip empty segments.</param>
    /// <returns>An enumerable of <see cref="FeatureLoom.Collections.ByteSegment"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] 
    public SplitEnumerator Split(byte separator, bool skipEmpty = false) => new SplitEnumerator(this, separator, skipEmpty);    

    /// <summary>
    /// Enumerator for splitting a <see cref="FeatureLoom.Collections.ByteSegment"/> by a separator byte.
    /// Allocation-free and forward-only.
    /// </summary>
    public struct SplitEnumerator : IEnumerator<FeatureLoom.Collections.ByteSegment>, IEnumerable<FeatureLoom.Collections.ByteSegment>
    {
        ByteSegment original;
        ByteSegment remaining;
        ByteSegment current;
        byte seperator;
        bool skipEmpty;
        bool finished;

        /// <summary>
        /// Initializes a new instance of the <see cref="FeatureLoom.Collections.ByteSegment.SplitEnumerator"/> struct.
        /// </summary>
        public SplitEnumerator(ByteSegment original, byte seperator, bool skipEmpty)
        {
            this.original = original;
            remaining = original;
            current = Empty;
            this.seperator = seperator;
            this.skipEmpty = skipEmpty;
            finished = false;
        }

        /// <summary>
        /// Gets the current <see cref="FeatureLoom.Collections.ByteSegment"/>.
        /// </summary>
        public ByteSegment Current => current;

        object IEnumerator.Current => current;


        /// <summary>
        /// No-op. This enumerator does not hold unmanaged resources.
        /// </summary>
        public void Dispose() { }

        /// <summary>
        /// Advances the enumerator to the next segment.
        /// </summary>
        /// <returns>True if a segment is found; otherwise, false.</returns>
        public bool MoveNext()
        {
            if (finished) return false;

            while (true)
            {
                if (remaining.TryFindIndex(seperator, out int index))
                {
                    current = remaining.SubSegment(0, index);
                    remaining = remaining.SubSegment(index + 1);
                    if (current.Count == 0 && skipEmpty) continue;
                    return true;
                }
                else
                {
                    current = remaining;
                    remaining = Empty;
                    if (current.Count == 0 && skipEmpty) return false;
                    finished = true;
                    return true;
                }
            }
        }

        /// <summary>
        /// Resets the enumerator to its initial state.
        /// </summary>
        public void Reset()
        {
            remaining = original;
            current = Empty;
            finished = false;
        }

        /// <summary>
        /// Returns a copy of this enumerator in its current state. Returning the struct itself (instead of an interface)
        /// keeps <c>foreach</c> allocation-free.
        /// </summary>
        public SplitEnumerator GetEnumerator() => this;

        IEnumerator<FeatureLoom.Collections.ByteSegment> IEnumerable<FeatureLoom.Collections.ByteSegment>.GetEnumerator() => this;

        IEnumerator IEnumerable.GetEnumerator() => this;
    }

    /// <summary>
    /// Determines whether this segment is equal to another <see cref="FeatureLoom.Collections.ByteSegment"/>.
    /// Fast path: returns false immediately when both sides have cached hash codes that differ.
    /// Otherwise, compares lengths and then performs a bytewise comparison (using <c>Span.SequenceEqual</c> when available).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(ByteSegment other)
    {
        if (segment.Count != other.segment.Count) return false;            
        if (HasHashCode() && other.HasHashCode() && GetHashCode() != other.GetHashCode()) return false;
#if NETSTANDARD2_0
        for (int i = 0; i < segment.Count; i++)
        {
            if (segment.Array[segment.Offset + i] != other.segment.Array[other.segment.Offset + i])
                return false;
        }
        return true;
#else
        var span1 = segment.AsSpan();
        var span2 = other.segment.AsSpan();
        return span1.SequenceEqual(span2);        
#endif
    }

    /// <summary>
    /// Determines whether this segment is equal to an <see cref="System.ArraySegment{T}"/>.
    /// No allocations; wraps the other segment and uses the same fast comparison path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(ArraySegment<byte> other)
    {
        return Equals(new ByteSegment(other));
    }

    /// <summary>
    /// Determines whether this segment is equal to a <see cref="byte"/>[].
    /// No allocations; wraps the array and uses the same fast comparison path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(byte[] other)
    {
        return Equals(new ByteSegment(other));
    }

    /// <summary>
    /// Determines whether this segment is equal to another object.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool Equals(object obj)
    {
        return obj is ByteSegment other && Equals(other);
    }

    /// <summary>
    /// Determines whether two <see cref="FeatureLoom.Collections.ByteSegment"/> instances are equal.
    /// </summary>
    public static bool operator ==(ByteSegment left, ByteSegment right) => left.Equals(right);        

    /// <summary>
    /// Determines whether two <see cref="FeatureLoom.Collections.ByteSegment"/> instances are not equal.
    /// </summary>
    public static bool operator !=(ByteSegment left, ByteSegment right) => !left.Equals(right);

    /// <summary>
    /// Returns a hash code for this segment.
    /// The hash is computed once on first use (implicit, lazy) and cached thereafter. Call <see cref="EnsureHashCode"/>
    /// to precompute eagerly when the instance will be used as a dictionary key or stored in a set.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode()
    {
        if (hashCode.HasValue) return hashCode.Value;
        hashCode = ComputeHashCode(AsArraySegment);
        return hashCode.Value;
    }

    /// <summary>
    /// Ensures the hash code is computed and cached without changing semantics.
    /// Idempotent; safe to call multiple times.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureHashCode()
    {
        if (!hashCode.HasValue) hashCode = ComputeHashCode(AsArraySegment);
    }

    /// <summary>
    /// Allows explicitly setting the hash code, which can be useful when the hash is computed externally or needs to be overridden for testing.
    /// </summary>
    /// <param name="hashCode">The custom hash code to set.</param>
    public void SetCustomHashCode(int hashCode)
    {
        this.hashCode = hashCode;
    }

    /// <summary>
    /// Indicates whether the hash code has already been computed and cached.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasHashCode()
    {
        return hashCode.HasValue;
    }

    /// <summary>
    /// Computes a non-cryptographic, order-sensitive hash code for the given segment.
    /// Linear time, unchecked arithmetic, using a common 17/23 mixing pattern.
    /// Uses <see cref="Unsafe.Add{T}(ref T, int)"/> to iterate efficiently without bounds checks.
    /// </summary>
    private static int ComputeHashCode(ArraySegment<byte> segment)
    {
#if NET8_0_OR_GREATER
        var h = new HashCode();
        h.AddBytes(segment.AsSpan());
        return h.ToHashCode();
#else
        unchecked // Overflow is fine, just wrap
        {                
            int hash = 17;
            if (segment.Count == 0) return hash;

            ref byte arrayRef = ref segment.Array[0];
            var limit = segment.Offset + segment.Count;
            for (int i = segment.Offset; i < limit; i++)
            {
                hash = hash * 23 + Unsafe.Add(ref arrayRef, i);
            }
            return hash;
        }
#endif
    }

    /// <summary>
    /// Returns a string representation of the segment.
    /// Decodes the bytes as UTF-8; invalid byte sequences are replaced by U+FFFD (no exception is thrown).
    /// Returns null if the segment is invalid.
    /// </summary>
    public override string ToString()
    {
        if (segment.Array == null) return null;
        return System.Text.Encoding.UTF8.GetString(segment.Array, segment.Offset, segment.Count);
    }

    /// <summary>
    /// Returns an enumerator that iterates through the segment.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IEnumerator<byte> GetEnumerator()
    {
        return ((IEnumerable<byte>)segment).GetEnumerator();
    }

    /// <summary>
    /// Returns an enumerator that iterates through the segment.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    IEnumerator IEnumerable.GetEnumerator()
    {
        return ((IEnumerable)segment).GetEnumerator();
    }
}
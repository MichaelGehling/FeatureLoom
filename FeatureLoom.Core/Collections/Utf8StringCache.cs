using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace FeatureLoom.Collections;

/// <summary>
/// Very fast, fixed-size string cache for <see cref="ByteSegment"/> keys.
/// Uses direct-index probing with 2 adjacent candidate slots and
/// a lightweight age-based replacement policy.
/// </summary>
/// <remarks>
/// This cache is optimized for throughput and low allocation behavior, not for perfect hit ratio.
/// Capacity is fixed at construction time as <c>2^hashSizeInBits</c>.
/// <para>Not thread-safe: use one instance per thread or per deserializer (unlike <see cref="StringInternCache"/>,
/// a concurrent writer could pair a key with the value of another key).</para>
/// </remarks>
public sealed class Utf8StringCache
{
    /// <summary>
    /// Cache entry containing key/value and metadata for fast lookup/replacement.
    /// </summary>
    struct CacheEntry
    {
        /// <summary>The cached key (detached copy).</summary>
        public ByteSegment key;

        /// <summary>The cached string value for <see cref="key"/>.</summary>
        public string value;

        /// <summary>Monotonic access/update marker used for victim selection.</summary>
        public uint stamp;

        /// <summary>
        /// Cached length of the key for fast comparison.
        /// Avoids accessing <see cref="key"/> in most cases.
        /// </summary>
        public int length;
    }

    readonly CacheEntry[] cache;
    readonly int mask;
    readonly int maxStringLength;
    uint stampCounter;
    long hitCount;
    long missCount;

    /// <summary>
    /// Number of lookups that were resolved from an existing cache entry, so no new string had to
    /// be allocated.
    /// </summary>
    public long HitCount => hitCount;

    /// <summary>
    /// Number of lookups that had to decode and store a new string. Strings longer than the
    /// configured maximum bypass the cache entirely and are not counted here.
    /// </summary>
    public long MissCount => missCount;

    /// <summary>
    /// Ratio of hits to total lookups in the range [0..1], or 0 when nothing was looked up yet.
    /// <para>
    /// A low ratio means the cached members carry mostly unique values, which costs hashing,
    /// probing and eviction without saving allocations. Such members are candidates for disabling
    /// the string cache individually.
    /// </para>
    /// </summary>
    public double HitRatio
    {
        get
        {
            long total = hitCount + missCount;
            return total == 0 ? 0d : (double)hitCount / total;
        }
    }

    /// <summary>
    /// Resets the hit/miss statistics without touching the cached entries.
    /// </summary>
    public void ResetStatistics()
    {
        hitCount = 0;
        missCount = 0;
    }

    /// <summary>
    /// Initializes a new <see cref="Utf8StringCache"/>.
    /// </summary>
    /// <param name="hashSizeInBits">
    /// Cache size exponent. Effective size is <c>2^hashSizeInBits</c>, e.g. 8 for 256 entries, 10 for 1024 entries, 16 for 65536 entries.
    /// Clamped to range [8..16].
    /// To calculate the maximum size of the cache, consider the average string length and the memory overhead of each entry. 
    /// For example, with an average string length of 20 characters (40 bytes) and a cache size of 1024 entries, 
    /// the memory usage would be approximately 40 KB for the strings plus additional overhead for the cache structure itself.
    /// E.g. the worst case for a string length of max 128 characters (256 bytes) and 65536 entries would be around 16 MB for the strings plus overhead.
    /// Recommended is 12bit for 4096 entries, which provides a good balance between hit ratio and memory usage for typical scenarios and a maximum string length of around 128 characters
    /// which results in around 512 KB memory usage for the strings plus overhead.
    /// That said, the optimal size depends on the specific use case, including the expected number of unique strings, their average length, and the acceptable memory usage.
    /// </param>
    /// <param name="maxStringLength">
    /// Maximum length of strings to cache. Strings longer than this will not be cached.
    /// </param>
    public Utf8StringCache(int hashSizeInBits, int maxStringLength)
    {
        hashSizeInBits = hashSizeInBits.Clamp(8, 16);
        cache = new CacheEntry[1 << hashSizeInBits];
        mask = cache.Length - 1;
        this.maxStringLength = maxStringLength;
    }

    /// <summary>
    /// Returns the cached string for the provided segment, or creates/stores it on miss.
    /// </summary>
    /// <param name="segment">The byte segment key.</param>
    /// <param name="stringBuilder">Optional <see cref="StringBuilder"/> for decoding.</param>
    /// <returns>The cached or newly created string value.</returns>
    /// <remarks>
    /// On miss, the key is copied via <c>CropArray(true)</c> to detach from larger backing arrays.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetOrCreate(ByteSegment segment, StringBuilder stringBuilder = null)
    {
        // Small, inlinable gate: strings that are too long to be cached must not pay for the
        // call into the (much larger, non-inlinable) lookup/insert path.
        if (segment.Count > maxStringLength) return Utf8Converter.DecodeUtf8ToString(segment, stringBuilder);
        // Empty segments must not be looked up: uninitialized cache entries have length 0 and a null value,
        // so an empty key would falsely "hit" and return null.
        if (segment.Count == 0) return string.Empty;

        return GetOrCreateCached(segment, stringBuilder);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string GetOrCreateCached(ByteSegment segment, StringBuilder stringBuilder)
    {
        int len = segment.Count;

        int hash = ComputeFastHash(segment);
        segment.SetCustomHashCode(hash);     

        int index1 = hash & mask;
        ref CacheEntry entry1 = ref cache[index1];
        
        // Fast path:
        // 1. Compare length (cheap)
        // 3. Only if both match → full SIMD comparison
        if (entry1.length == len)
        {
#if !NETSTANDARD2_0
            Span<byte> span1 = segment.AsSpan();
            var span2 = entry1.key.AsSpan();
            if (span1.SequenceEqual(span2))
#else
            if (segment.Equals(entry1.key))
#endif
            {
                entry1.stamp = ++stampCounter;
                hitCount++;
                return entry1.value;
            }
        }

        int index2 = (index1 + 1) & mask;
        ref CacheEntry entry2 = ref cache[index2];

        if (entry2.length == len)
        {
#if !NETSTANDARD2_0
            Span<byte> span1 = segment.AsSpan();
            var span2 = entry2.key.AsSpan();
            if (span1.SequenceEqual(span2))
#else
            if (segment.Equals(entry2.key))
#endif
            {
                entry2.stamp = ++stampCounter;
                hitCount++;
                return entry2.value;
            }
        }

        // Cache miss → create new entry
        missCount++;
        ByteSegment cropped = segment.CropArray(true);
        string value = Utf8Converter.DecodeUtf8ToString(cropped, stringBuilder);

        // Select victim entry (simple 2-way LRU-like policy)
        ref CacheEntry victim = ref entry1;

        if (!entry1.key.IsValid)
        {
            // keep entry1
        }
        else if (!entry2.key.IsValid)
        {
            victim = ref entry2;
        }
        else if (entry2.stamp < entry1.stamp)
        {
            victim = ref entry2;
        }

        // Store new entry
        victim.key = cropped;
        victim.value = value;
        victim.stamp = ++stampCounter;

        // Store fast comparison metadata
        victim.length = len;

        return value;
    }

    /// <summary>
    /// Clears all cache entries and resets replacement state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear()
    {
        Array.Clear(cache, 0, cache.Length);
        stampCounter = 0;
        hitCount = 0;
        missCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int ComputeFastHash(ByteSegment segment)
    {
        var s = segment.AsArraySegment;
        var arr = s.Array;
        int count = s.Count;

        if (arr == null) return 0;
        if (count == 0) return 17;

        int start = s.Offset;

        unchecked
        {
            ref byte arrayRef = ref arr[0];

            // Safety proof for all Unsafe.Add(ref arrayRef, index) accesses:
            // - ByteSegment wraps ArraySegment<byte>, which guarantees:
            //   0 <= start, 0 <= count, and start + count <= arr.Length.
            // - Therefore valid segment indices are exactly [start .. start + count - 1].
            // - Short-path loop uses i in [start .. start + count - 1].
            // - Sampled path indices are:
            //   start,
            //   start + (count >> 2),
            //   start + (count >> 1),
            //   start + ((count * 3) >> 2),
            //   start + count - 1.
            //   Each offset term is in [0 .. count - 1] for count > 0, so all are in-range.
            // - arr == null and count == 0 are returned early, so no invalid dereference occurs.
            Debug.Assert(start + count <= arr.Length);

            // For very short strings, full hash keeps quality and is still cheap.
            if (count <= 8)
            {
                int h = 17;
                int end = start + count;
                for (int i = start; i < end; i++)
                {
                    h = h * 23 + Unsafe.Add(ref arrayRef, i);
                }
                return h;
            }

            // Sampled hash: much less work for larger segments.
            int h2 = 17;
            h2 = h2 * 23 + count;
            h2 = h2 * 23 + Unsafe.Add(ref arrayRef, start);                         // first
            h2 = h2 * 23 + Unsafe.Add(ref arrayRef, start + (count >> 2));          // 25%
            h2 = h2 * 23 + Unsafe.Add(ref arrayRef, start + (count >> 1));          // 50%
            h2 = h2 * 23 + Unsafe.Add(ref arrayRef, start + ((count * 3) >> 2));    // 75%
            h2 = h2 * 23 + Unsafe.Add(ref arrayRef, start + count - 1);              // last
            return h2;
        }
    }
}
using FeatureLoom.Helpers;
using System;
using System.Linq;
using Xunit;

namespace FeatureLoom.Helpers;

public class SlicedBufferTests
{
    [Fact]
    public void AllocatesSlicesWithinLimit()
    {
        var buffer = new SlicedBuffer<byte>(128, 256, 4, false, false);
        var slice = buffer.GetSlice(32);
        Assert.Equal(32, slice.Count);
        Assert.True(slice.Array.Length >= 128);
    }

    [Fact]
    public void AllocatesNewArrayForLargeSlice()
    {
        var buffer = new SlicedBuffer<byte>(128, 256, 4, false, false);
        var slice = buffer.GetSlice(128); // sliceLimit = 32
        Assert.Equal(128, slice.Count);
        Assert.NotSame(GetBufferArray(buffer), slice.Array);
    }

    [Fact]
    public void BufferGrowsAndSliceLimitRemainsFixed_WhenGrowSliceLimitFalse()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, false, false);
        for (int i = 0; i < 5; i++)
        {
            buffer.GetSlice(16); // allocate several slices to trigger growth
        }
        var slice = buffer.GetSlice(16); // should still use old sliceLimit
        int newLimit = GetSliceLimit(buffer);
        Assert.True(newLimit == 16);
    }

    [Fact]
    public void BufferGrowsAndSliceLimitIncreases_WhenGrowSliceLimitTrue()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, true, false);
        for (int i = 0; i < 5; i++)
        {
            buffer.GetSlice(16); // allocate several slices to trigger growth
        }                
        int newLimit = GetSliceLimit(buffer);
        Assert.True(newLimit > 16);
    }

    [Fact]
    public void FreeSlice_ReclaimsBufferSpaceForLatestSlice()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, false, false);
        var slice1 = buffer.GetSlice(16);
        var slice2 = buffer.GetSlice(16);
        var slice2Copy = slice2;
        buffer.FreeSlice(ref slice2);
        var slice3 = buffer.GetSlice(16);
        Assert.Equal(slice2Copy.Offset, slice3.Offset);
    }

    [Fact]
    public void FreeSlice_DoesNotReclaimIfNotLatest()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, false, false);
        var slice1 = buffer.GetSlice(16);
        var slice2 = buffer.GetSlice(16);
        buffer.FreeSlice(ref slice1);
        var slice3 = buffer.GetSlice(16);
        Assert.NotEqual(slice1.Offset, slice3.Offset);
    }

    [Fact]
    public void ExtendSlice_ExpandsLatestSliceInPlace()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, false, false);
        var slice = buffer.GetSlice(16);
        buffer.ExtendSlice(ref slice, 8);
        Assert.Equal(24, slice.Count);
    }

    [Fact]
    public void ResizeSlice_ShrinksLatestSliceAndReclaimsSpace()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, false, false);
        var slice = buffer.GetSlice(16);
        buffer.ResizeSlice(ref slice, 8);
        Assert.Equal(8, slice.Count);
        var next = buffer.GetSlice(8);
        Assert.Equal(slice.Offset + slice.Count, next.Offset);
    }

    [Fact]
    public void Reset_ReusesBuffer()
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, false, false);
        var slice1 = buffer.GetSlice(32);
        buffer.Reset(true);
        var slice2 = buffer.GetSlice(32);
        Assert.Equal(0, slice2.Offset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reset_WithoutReuse_RenewsBufferAndOptionallyResetsCapacity(bool threadSafe)
    {
        var buffer = new SlicedBuffer<byte>(64, 256, 4, true, threadSafe);
        for (int i = 0; i < 5; i++) buffer.GetSlice(16); // grow the buffer and the slice limit
        int grownLimit = GetSliceLimit(buffer);
        Assert.True(grownLimit > 16);

        var before = buffer.GetSlice(8);
        buffer.Reset(false);
        var renewed = buffer.GetSlice(8);
        // A new array is used, so slices handed out before stay untouched; the grown capacity is kept.
        Assert.NotSame(before.Array, renewed.Array);
        Assert.Equal(0, renewed.Offset);
        Assert.Equal(grownLimit, GetSliceLimit(buffer));

        buffer.Reset(false, resetCapacity: true);
        Assert.Equal(16, GetSliceLimit(buffer));
        Assert.Equal(0, buffer.GetSlice(8).Offset);
    }

    [Fact]
    public void ThreadSafe_AllowsConcurrentAccess()
    {
        int numSlices = 10;
        var buffer = new SlicedBuffer<byte>(128, 256, 4, false, true);
        var results = new int[numSlices];
        System.Threading.Tasks.Parallel.For(0, numSlices, i =>
        {
            var slice = buffer.GetSlice(8);
            slice.AsSpan()[0] = (byte)i;
            results[i] = slice.AsSpan()[0];
        });
        Assert.Equal(Enumerable.Range(0, numSlices), results);
    }

    // Helper to access private fields for testing
    private static int GetSliceLimit<T>(SlicedBuffer<T> buffer)
    {
        var field = typeof(SlicedBuffer<T>).GetField("sliceLimit", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        return (int)field.GetValue(buffer);
    }

    [Fact]
    public void Constructor_ClampsInvalidArguments()
    {
        var buffer = new SlicedBuffer<byte>(-1, 0, 0, true, false);

        var slice = buffer.GetSlice(8);

        Assert.Equal(8, slice.Count);
    }

    [Fact]
    public void ThreadSafeGetSlice_ConcurrentCallers_GetNonOverlappingSlices()
    {
        var buffer = new SlicedBuffer<int>(256, 1024, 4, false, true);
        const int threads = 8;
        const int slicesPerThread = 2000;
        var slices = new System.Collections.Concurrent.ConcurrentBag<ArraySegment<int>>();

        System.Threading.Tasks.Parallel.For(0, threads, t =>
        {
            for (int i = 0; i < slicesPerThread; i++)
            {
                var slice = buffer.GetSlice(1 + (i % 7));
                for (int j = 0; j < slice.Count; j++) slice.Array[slice.Offset + j] = t * slicesPerThread + i;
                slices.Add(slice);
            }
        });

        // Each slice must still contain only its own marker, otherwise another slice overlapped it.
        foreach (var slice in slices)
        {
            int marker = slice.Array[slice.Offset];
            for (int j = 1; j < slice.Count; j++) Assert.Equal(marker, slice.Array[slice.Offset + j]);
        }
        Assert.Equal(threads * slicesPerThread, slices.Select(s => s.Array[s.Offset]).Distinct().Count());
    }

    private static T[] GetBufferArray<T>(SlicedBuffer<T> buffer)
    {
        var field = typeof(SlicedBuffer<T>).GetField("buffer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        return (T[])field.GetValue(buffer);
    }
}
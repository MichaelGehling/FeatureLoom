using System;
using System.Collections.Generic;
using System.Linq;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Collections;

public class ByteSegmentTests
{
    [Fact]
    public void Constructor_FromArraySegment_Works()
    {
        byte[] data = { 1, 2, 3, 4, 5 };
        var seg = new ArraySegment<byte>(data, 1, 3);
        var bs = new ByteSegment(seg);

        Assert.Equal(3, bs.Count);
        Assert.Equal(2, bs[0]);
        Assert.Equal(4, bs[2]);
    }

    [Fact]
    public void Constructor_FromArray_Works()
    {
        byte[] data = { 10, 20, 30 };
        var bs = new ByteSegment(data);

        Assert.Equal(3, bs.Count);
        Assert.Equal(10, bs[0]);
        Assert.Equal(30, bs[2]);
    }

    [Fact]
    public void Constructor_FromString_Works()
    {
        string str = "abc";
        var bs = new ByteSegment(str);

        Assert.Equal(3, bs.Count);
        Assert.Equal((byte)'a', bs[0]);
        Assert.Equal((byte)'c', bs[2]);
    }

    [Fact]
    public void ImplicitConversions_Work()
    {
        byte[] data = { 1, 2, 3 };
        ByteSegment bs = data;
        ArraySegment<byte> seg = bs;
        byte[] arr = bs;

        Assert.Equal(data, arr);
        Assert.Equal(data, seg.ToArray());
    }

    [Fact]
    public void SubSegment_Works()
    {
        byte[] data = { 1, 2, 3, 4, 5 };
        var bs = new ByteSegment(data);

        var sub = bs.SubSegment(1, 3);
        Assert.Equal(3, sub.Count);
        Assert.Equal(2, sub[0]);
        Assert.Equal(4, sub[2]);
    }

    [Fact]
    public void TryFindIndex_Byte_Works()
    {
        byte[] data = { 1, 2, 3, 2, 5 };
        var bs = new ByteSegment(data);

        Assert.True(bs.TryFindIndex((byte)2, out int idx));
        Assert.Equal(1, idx);

        Assert.False(bs.TryFindIndex((byte)9, out _));
    }

    [Fact]
    public void TryFindIndex_ByteSegment_Works()
    {
        byte[] data = { 1, 2, 3, 2, 3, 4 };
        var bs = new ByteSegment(data);
        var search = new ByteSegment(new byte[] { 2, 3 });

        Assert.True(bs.TryFindIndex(search, out int idx));
        Assert.Equal(1, idx);

        var notFound = new ByteSegment(new byte[] { 9, 9 });
        Assert.False(bs.TryFindIndex(notFound, out _));
    }

    [Fact]
    public void Split_Works()
    {
        byte[] data = { 1, 2, 0, 3, 0, 4 };
        var bs = new ByteSegment(data);

        var segments = bs.Split(0).ToList();
        Assert.Equal(3, segments.Count);
        Assert.Equal(new byte[] { 1, 2 }, segments[0].ToArray());
        Assert.Equal(new byte[] { 3 }, segments[1].ToArray());
        Assert.Equal(new byte[] { 4 }, segments[2].ToArray());
    }

    [Fact]
    public void Equality_Works()
    {
        byte[] data1 = { 1, 2, 3 };
        byte[] data2 = { 1, 2, 3 };
        var bs1 = new ByteSegment(data1);
        var bs2 = new ByteSegment(data2);

        Assert.True(bs1.Equals(bs2));
        Assert.True(bs1 == bs2);
        Assert.False(bs1 != bs2);

        var bs3 = new ByteSegment(new byte[] { 1, 2 });
        Assert.False(bs1.Equals(bs3));
    }

    [Fact]
    public void ToString_UTF8()
    {
        var utf8 = new ByteSegment("abc");
        Assert.Equal("abc", utf8.ToString());
    }

    [Fact]
    public void IsValid_And_IsEmptyOrInvalid_Work()
    {
        var empty = ByteSegment.Empty;
        Assert.True(empty.IsValid);
        Assert.True(empty.IsEmptyOrInvalid);

        var bs = new ByteSegment(new byte[] { 1 });
        Assert.True(bs.IsValid);
        Assert.False(bs.IsEmptyOrInvalid);
    }

    [Fact]
    public void TryFindIndex_EmptyNeedle_IsFoundAtZero_EvenInEmptySegment()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(new ByteSegment(Array.Empty<byte>()).TryFindIndex(ByteSegment.Empty, out int index));
        Assert.Equal(0, index);
        Assert.True(new ByteSegment(new byte[] { 1, 2 }).TryFindIndex(ByteSegment.Empty, out index));
        Assert.Equal(0, index);
    }

    [Fact]
    public void TryFindIndex_Miss_ReturnsMinusOne()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bs = new ByteSegment(new byte[] { 1, 2, 3, 4 });
        Assert.False(bs.TryFindIndex(new ByteSegment(new byte[] { 3, 5 }), out int index));
        Assert.Equal(-1, index);
        Assert.False(bs.TryFindIndex((byte)9, out index));
        Assert.Equal(-1, index);

        Assert.True(bs.SubSegment(1).TryFindIndex(new ByteSegment(new byte[] { 3, 4 }), out index));
        Assert.Equal(1, index);
        Assert.True(bs.SubSegment(1).TryFindIndex((byte)4, out index));
        Assert.Equal(2, index);
    }

    [Fact]
    public void IndexerSet_InvalidatesCachedHashCode()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bs = new ByteSegment(new byte[] { 1, 2, 3 }, initHash: true);
        _ = bs.GetHashCode();
        bs[1] = 7;

        var expected = new ByteSegment(new byte[] { 1, 7, 3 });
        Assert.Equal(expected.GetHashCode(), bs.GetHashCode());
        Assert.True(bs.Equals(expected));
    }

    [Fact]
    public void CropArray_OnInvalidSegment_ReturnsInvalidSegment()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var cropped = default(ByteSegment).CropArray(true);
        Assert.False(cropped.IsValid);
    }

    [Fact]
    public void Split_Reset_ClearsCurrent()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var enumerator = new ByteSegment(new byte[] { 1, 0, 2 }).Split(0);
        Assert.True(enumerator.MoveNext());
        Assert.Equal(new byte[] { 1 }, enumerator.Current.ToArray());
        enumerator.Reset();
        Assert.True(enumerator.Current.IsEmptyOrInvalid);
        Assert.True(enumerator.MoveNext());
        Assert.Equal(new byte[] { 1 }, enumerator.Current.ToArray());
    }

#if !NETFRAMEWORK
    [Fact]
    public void Split_Foreach_DoesNotAllocate()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bs = new ByteSegment(new byte[] { 1, 0, 2, 0, 3 });
        int Sum()
        {
            int sum = 0;
            foreach (var part in bs.Split(0)) sum += part.Count;
            return sum;
        }
        Sum();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int result = Sum();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(3, result);
        Assert.Equal(0, allocated);
    }
#endif

    [Fact]
    public void ToString_InvalidUtf8_UsesReplacementCharacter()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bs = new ByteSegment(new byte[] { (byte)'a', 0xFF, (byte)'b' });
        Assert.Equal("a\uFFFDb", bs.ToString());
    }

    [Fact]
    public void ConversionsEqualityAndHashing()
    {
        using var testContext = TestHelper.PrepareTestContext();

        byte[] data = { 0, 1, 2, 3, 4 };
        ByteSegment fromArray = data;
        ByteSegment fromArraySegment = new ArraySegment<byte>(data, 1, 3);
        ArraySegment<byte> backToArraySegment = fromArraySegment;
        byte[] copy = fromArraySegment;

        Assert.Equal(5, fromArray.Length);
        Assert.Equal(1, backToArraySegment.Offset);
        Assert.Equal(new byte[] { 1, 2, 3 }, copy);
        Assert.NotSame(data, (byte[])fromArray);

        Assert.True(fromArraySegment.Equals(new byte[] { 1, 2, 3 }));
        Assert.True(fromArraySegment.Equals(new ArraySegment<byte>(new byte[] { 9, 1, 2, 3 }, 1, 3)));
        Assert.True(fromArraySegment.Equals((object)new ByteSegment(new byte[] { 1, 2, 3 })));
        Assert.False(fromArraySegment.Equals((object)"123"));
        Assert.True(fromArray.Slice(1, 3) == fromArraySegment);
        Assert.Equal(new byte[] { 3, 4 }, fromArray.Slice(3).ToArray());

        var withHash = new ByteSegment(new byte[] { 1, 2, 3 }, initHash: true);
        var withoutHash = new ByteSegment(new byte[] { 1, 2, 3 });
        Assert.True(withHash.HasHashCode());
        Assert.False(withoutHash.HasHashCode());
        withoutHash.EnsureHashCode();
        Assert.Equal(withHash.GetHashCode(), withoutHash.GetHashCode());
        Assert.Equal(fromArraySegment.GetHashCode(), withHash.GetHashCode());

        withoutHash.SetCustomHashCode(withHash.GetHashCode() + 1);
        Assert.False(withHash.Equals(withoutHash)); // differing cached hashes short-cut the comparison

        Assert.Equal(new byte[] { 1, 2, 3 }, fromArraySegment.ToList());
        Assert.Equal(new object[] { (byte)1, (byte)2, (byte)3 }, ((System.Collections.IEnumerable)fromArraySegment).Cast<object>().ToArray());
        Assert.Null(default(ByteSegment).ToString());
    }

    [Fact]
    public void OffsetCtor_EmptySearch_AndNonGenericSplitEnumeration()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bs = new ByteSegment(new byte[] { 9, 1, 0, 2 }, 1);
        Assert.Equal(new byte[] { 1, 0, 2 }, bs.ToArray());
        Assert.False(ByteSegment.Empty.TryFindIndex((byte)1, out int index));
        Assert.Equal(-1, index);

        var parts = new List<object>();
        System.Collections.IEnumerator enumerator = ((System.Collections.IEnumerable)bs.Split(0)).GetEnumerator();
        while (enumerator.MoveNext()) parts.Add(enumerator.Current);
        Assert.Equal(2, parts.Count);
        Assert.Equal(new ByteSegment(new byte[] { 1 }), parts[0]);
    }
}
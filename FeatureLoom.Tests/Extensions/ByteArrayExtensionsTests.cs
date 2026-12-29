using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using Xunit;

namespace FeatureLoom.Extensions;

public class ByteArrayExtensionsTests
{
    [Fact]
    public void CopySection_CopiesRequestedRange()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var source = new[] { 1, 2, 3, 4, 5 };
        var section = source.CopySection(1, 3);

        Assert.Equal(new[] { 2, 3, 4 }, section);
        Assert.Empty(source.CopySection(5, 0));
        Assert.Throws<ArgumentException>(() => source.CopySection(4, 2));
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3, 4, 5 }, new byte[] { 3, 4 }, 2)]
    [InlineData(new byte[] { 1, 2, 3, 4, 5 }, new byte[] { 1 }, 0)]
    [InlineData(new byte[] { 1, 2, 3, 4, 5 }, new byte[] { 4, 5 }, 3)]
    [InlineData(new byte[] { 1, 2, 1, 2, 3 }, new byte[] { 1, 2, 3 }, 2)]
    [InlineData(new byte[] { 1, 2, 3, 4, 5 }, new byte[] { 5, 6 }, -1)]
    [InlineData(new byte[] { 1, 2, 3 }, new byte[] { 1, 2, 3, 4 }, -1)]
    [InlineData(new byte[] { 1, 2, 3 }, new byte[0], -1)]
    [InlineData(new byte[0], new byte[] { 1 }, -1)]
    public void FindPatternPos_FindsFirstOccurrence(byte[] buffer, byte[] pattern, int expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, buffer.FindPatternPos(pattern));
    }

    [Fact]
    public void FindPatternPos_RespectsStartIndexAndCount()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new byte[] { 7, 8, 1, 7, 8, 2 };

        Assert.Equal(3, buffer.FindPatternPos(1, 5, new byte[] { 7, 8 }));
        Assert.Equal(-1, buffer.FindPatternPos(1, 2, new byte[] { 7, 8 }));
        // Only the start position must lie within the range; the match itself may extend beyond it.
        Assert.Equal(3, buffer.FindPatternPos(1, 3, new byte[] { 7, 8 }));
    }

    [Fact]
    public void Combine_ConcatenatesArrays()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new byte[] { 1, 2, 3 }, new byte[] { 1 }.Combine(new byte[] { 2, 3 }));
        Assert.Equal(new byte[] { 1 }, new byte[] { 1 }.Combine(new byte[0]));
        Assert.Equal(new byte[] { 1, 2 }, new byte[] { 1 }.Combine(new byte[] { 2, 3 }, 1));
        Assert.Equal(new byte[] { 1 }, new byte[] { 1 }.Combine(new byte[] { 2, 3 }, 0));
        Assert.Throws<ArgumentException>(() => new byte[] { 1 }.Combine(new byte[] { 2 }, 2));
    }

    [Fact]
    public void GetString_DecodesUtf8ByDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bytes = Encoding.UTF8.GetBytes("Grüße");

        Assert.Equal("Grüße", bytes.GetString());
        Assert.Equal("ABC", new byte[] { 65, 66, 67 }.GetString(Encoding.ASCII));
        Assert.Equal("", new byte[0].GetString());
        Assert.Throws<ArgumentNullException>(() => ((byte[])null).GetString());
    }

    [Fact]
    public void GetStringOrNull_ReturnsNullOnFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal("Grüße", Encoding.UTF8.GetBytes("Grüße").GetStringOrNull());
        Assert.Equal("AB", new byte[] { 65, 66 }.GetStringOrNull(Encoding.ASCII));
        Assert.Null(((byte[])null).GetStringOrNull());
        var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        Assert.Null(new byte[] { 0xFF, 0xFE, 0xFD }.GetStringOrNull(strictUtf8));
    }

    [Fact]
    public void ToStream_WrapsArrayWithoutCopy()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bytes = new byte[] { 1, 2, 3 };
        using var stream = bytes.ToStream();

        Assert.Equal(0, stream.Position);
        Assert.Equal(3, stream.Length);
        Assert.Equal(1, stream.ReadByte());
        stream.WriteByte(42);
        Assert.Equal(42, bytes[1]);
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3 }, new byte[] { 1, 2, 3 }, 0, 0, -1, true)]
    [InlineData(new byte[] { 1, 2, 3 }, new byte[] { 1, 2, 4 }, 0, 0, -1, false)]
    [InlineData(new byte[] { 1, 2, 3 }, new byte[] { 1, 2 }, 0, 0, -1, false)]
    [InlineData(new byte[] { 0, 1, 2 }, new byte[] { 1, 2 }, 1, 0, -1, true)]
    [InlineData(new byte[] { 1, 2, 9 }, new byte[] { 1, 2, 3 }, 0, 0, 2, true)]
    [InlineData(new byte[] { 9, 1, 2 }, new byte[] { 8, 8, 1, 2 }, 1, 2, 2, true)]
    [InlineData(new byte[] { 1, 2 }, new byte[] { 1 }, 0, 0, 2, false)]
    [InlineData(new byte[0], new byte[0], 0, 0, -1, true)]
    public void CompareTo_ComparesRanges(byte[] self, byte[] other, int ownOffset, int otherOffset, int length, bool expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, self.CompareTo(other, ownOffset, otherOffset, length));
    }

    [Fact]
    public void CompareTo_HandlesNullAndSelfLength()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var bytes = new byte[] { 1, 2 };
        Assert.True(((byte[])null).CompareTo(null));
        Assert.False(bytes.CompareTo(null));
        Assert.False(((byte[])null).CompareTo(bytes));
        Assert.True(bytes.CompareTo(bytes));
        Assert.Throws<ArgumentException>(() => bytes.CompareTo(new byte[5], 0, 0, 3));
    }

    [Fact]
    public void CompareTo_SameArrayWithDifferentOffsetsComparesContent()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: the reference-equality shortcut ignored the offsets.
        var bytes = new byte[] { 1, 2, 3, 4 };
        Assert.False(bytes.CompareTo(bytes, 0, 1, 2));
        Assert.False(bytes.CompareTo(bytes, 1, 0));

        var repeated = new byte[] { 5, 6, 5, 6 };
        Assert.True(repeated.CompareTo(repeated, 0, 2, 2));
    }

#if CORE_NETSTANDARD2_0
    [Fact]
    public void CopyTo_NetStandard20_CopiesSegment()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var segment = new ArraySegment<int>(new[] { 1, 2, 3, 4 }, 1, 2);
        var target = new int[4];

        ByteArrayExtensions.CopyTo(segment, target, 1);

        Assert.Equal(new[] { 0, 2, 3, 0 }, target);
        Assert.Throws<ArgumentNullException>(() => ByteArrayExtensions.CopyTo(segment, null, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteArrayExtensions.CopyTo(segment, target, -1));
        Assert.Throws<ArgumentException>(() => ByteArrayExtensions.CopyTo(segment, target, 3));
    }

    [Fact]
    public void CopyTo_NetStandard20_AllowsEmptySegmentAtDestinationEnd()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: destinationIndex == destination.Length was rejected even for an empty source (BCL allows it).
        var target = new int[2];
        ByteArrayExtensions.CopyTo(new ArraySegment<int>(new int[0]), target, 2);
        Assert.Equal(new int[2], target);
    }
#endif

    [Fact]
    public void CopyFrom_Array_CopiesIntoSlice()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new int[6];
        var slice = new ArraySegment<int>(buffer, 2, 3);

        slice.CopyFrom(new[] { 9, 1, 2, 3 }, 1, 3);

        Assert.Equal(new[] { 0, 0, 1, 2, 3, 0 }, buffer);
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(new[] { 1, 2, 3, 4 }, 0, 4));
    }

    public static IEnumerable<object[]> ListSources()
    {
        yield return new object[] { new[] { 9, 1, 2, 3 } };
        yield return new object[] { new List<int> { 9, 1, 2, 3 } };
        yield return new object[] { new Collection<int> { 9, 1, 2, 3 } };
        yield return new object[] { new ArraySegment<int>(new[] { 8, 9, 1, 2, 3 }, 1, 4) };
    }

    [Theory]
    [MemberData(nameof(ListSources))]
    public void CopyFrom_List_CopiesIntoSliceOffset(IList<int> source)
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: for IList sources other than arrays and List<T> the slice offset was ignored.
        var buffer = new int[6];
        var slice = new ArraySegment<int>(buffer, 2, 3);

        slice.CopyFrom(source, 1, 3);

        Assert.Equal(new[] { 0, 0, 1, 2, 3, 0 }, buffer);
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(source, 0, 4));
    }

    [Fact]
    public void CopyFrom_Segment_CopiesIntoSlice()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new int[6];
        var slice = new ArraySegment<int>(buffer, 2, 3);

        slice.CopyFrom(new ArraySegment<int>(new[] { 9, 1, 2, 9 }, 1, 2));

        Assert.Equal(new[] { 0, 0, 1, 2, 0, 0 }, buffer);
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(new ArraySegment<int>(new int[4])));
    }

    [Fact]
    public void CopyFrom_WithOffset_Array_CopiesIntoSlice()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new int[6];
        var slice = new ArraySegment<int>(buffer, 1, 4);

        slice.CopyFrom(2, new[] { 9, 1, 2 }, 1, 2);

        Assert.Equal(new[] { 0, 0, 0, 1, 2, 0 }, buffer);
    }

    [Theory]
    [MemberData(nameof(ListSources))]
    public void CopyFrom_WithOffset_List_CopiesIntoSlice(IList<int> source)
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: for IList sources other than arrays and List<T> the slice offset was ignored.
        var buffer = new int[6];
        var slice = new ArraySegment<int>(buffer, 1, 4);

        slice.CopyFrom(1, source, 1, 3);

        Assert.Equal(new[] { 0, 0, 1, 2, 3, 0 }, buffer);
    }

    [Fact]
    public void CopyFrom_WithOffset_Segment_CopiesIntoSlice()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new int[6];
        var slice = new ArraySegment<int>(buffer, 1, 4);

        slice.CopyFrom(1, new ArraySegment<int>(new[] { 9, 1, 2, 9 }, 1, 2));

        Assert.Equal(new[] { 0, 0, 1, 2, 0, 0 }, buffer);
    }

    [Fact]
    public void CopyFrom_WithOffset_RejectsWritesBeyondSlice()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: the target offset was not considered in the range check, so data was written behind the slice.
        var buffer = new int[8];
        var slice = new ArraySegment<int>(buffer, 1, 4);

        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(2, new[] { 1, 2, 3 }, 0, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(2, new List<int> { 1, 2, 3 }, 0, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(2, (IList<int>)new Collection<int> { 1, 2, 3 }, 0, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(2, new ArraySegment<int>(new[] { 1, 2, 3 })));
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(-1, new[] { 1 }, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.CopyFrom(5, new int[0], 0, 0));
        Assert.Equal(new int[8], buffer);

        slice.CopyFrom(4, new int[0], 0, 0);
    }

    [Fact]
    public void ToArray_CopiesSegment()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var array = new[] { 1, 2, 3, 4 };
        var result = ByteArrayExtensions.ToArray(new ArraySegment<int>(array, 1, 2));

        Assert.Equal(new[] { 2, 3 }, result);
        Assert.Throws<ArgumentNullException>(() => ByteArrayExtensions.ToArray(default(ArraySegment<int>)));
    }

    [Fact]
    public void GetAndSet_AccessSegmentRelativeIndex()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var array = new[] { 1, 2, 3, 4, 5 };
        var segment = new ArraySegment<int>(array, 1, 2);

        Assert.Equal(2, segment.Get(0));
        Assert.Equal(3, segment.Get(1));
        segment.Set(1, 42);
        Assert.Equal(42, array[2]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void GetAndSet_RejectIndexOutsideSegment(int index)
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: the netstandard2.0 build accessed the underlying array outside the segment.
        var array = new[] { 1, 2, 3, 4, 5 };
        var segment = new ArraySegment<int>(array, 1, 2);

        Assert.Throws<ArgumentOutOfRangeException>(() => segment.Get(index));
        Assert.Throws<ArgumentOutOfRangeException>(() => segment.Set(index, 42));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, array);
    }

    [Fact]
    public void GetAndSet_DefaultSegmentThrows()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.ThrowsAny<Exception>(() => default(ArraySegment<int>).Get(0));
        Assert.ThrowsAny<Exception>(() => default(ArraySegment<int>).Set(0, 1));
    }

    [Fact]
    public void Slice_ReturnsSubSegment()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var array = new[] { 1, 2, 3, 4, 5 };
        var segment = new ArraySegment<int>(array, 1, 3);

        var tail = ByteArrayExtensions.Slice(segment, 1);
        Assert.Equal(new[] { 3, 4 }, (IEnumerable<int>)tail);
        Assert.Equal(2, tail.Offset);

        var middle = ByteArrayExtensions.Slice(segment, 1, 1);
        Assert.Equal(new[] { 3 }, (IEnumerable<int>)middle);

        Assert.Empty(ByteArrayExtensions.Slice(segment, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteArrayExtensions.Slice(segment, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteArrayExtensions.Slice(segment, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteArrayExtensions.Slice(segment, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteArrayExtensions.Slice(segment, 0, -1));
    }
}

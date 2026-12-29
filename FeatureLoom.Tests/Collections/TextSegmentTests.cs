using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Collections;

public class TextSegmentTests
{
    [Fact]
    public void Constructor_FromString_Works()
    {
        var seg = new TextSegment("hello");
        Assert.Equal(5, seg.Count);
        Assert.Equal('h', seg[0]);
        Assert.Equal('o', seg[4]);
    }

    [Fact]
    public void Constructor_FromString_And_StartIndex_Works()
    {
        var seg = new TextSegment("hello", 2);
        Assert.Equal(3, seg.Count);
        Assert.Equal('l', seg[0]);
        Assert.Equal('o', seg[2]);
    }

    [Fact]
    public void Constructor_FromString_StartIndex_Length_Works()
    {
        var seg = new TextSegment("hello", 1, 3);
        Assert.Equal(3, seg.Count);
        Assert.Equal('e', seg[0]);
        Assert.Equal('l', seg[2]);
    }

    [Fact]
    public void Constructor_Throws_OnNull()
    {
        Assert.Throws<ArgumentNullException>(() => new TextSegment(null));
        Assert.Throws<ArgumentNullException>(() => new TextSegment(null, 0));
        Assert.Throws<ArgumentNullException>(() => new TextSegment(null, 0, 0));
    }

    [Fact]
    public void Constructor_Throws_OnOutOfBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSegment("abc", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSegment("abc", 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSegment("abc", 1, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSegment("abc", -1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSegment("abc", 2, -1));
    }

    [Fact]
    public void IsValid_And_IsEmptyOrInvalid_Work()
    {
        var empty = TextSegment.Empty;
        Assert.True(empty.IsValid);
        Assert.True(empty.IsEmptyOrInvalid);

        var seg = new TextSegment("a");
        Assert.True(seg.IsValid);
        Assert.False(seg.IsEmptyOrInvalid);
    }

    [Fact]
    public void SubSegment_Works()
    {
        var seg = new TextSegment("abcdef");
        var sub = seg.SubSegment(2, 3);
        Assert.Equal(3, sub.Count);
        Assert.Equal('c', sub[0]);
        Assert.Equal('e', sub[2]);
    }

    [Fact]
    public void TryFindIndex_Char_Works()
    {
        var seg = new TextSegment("abacad");
        Assert.True(seg.TryFindIndex('c', out int idx));
        Assert.Equal(3, idx);

        Assert.False(seg.TryFindIndex('z', out _));
    }

    [Fact]
    public void TryFindIndex_TextSegment_Works()
    {
        var seg = new TextSegment("ababcabc");
        var search = new TextSegment("abc");
        Assert.True(seg.TryFindIndex(search, out int idx));
        Assert.Equal(2, idx);

        var notFound = new TextSegment("xyz");
        Assert.False(seg.TryFindIndex(notFound, out _));
    }

    [Fact]
    public void TryFindIndex_WithStartIndex_Works()
    {
        var seg = new TextSegment("ababcabc");
        var search = new TextSegment("abc");
        Assert.True(seg.TryFindIndex(search, 3, out int idx));
        Assert.Equal(5, idx);

        Assert.False(seg.TryFindIndex(search, 6, out _));
    }

    [Theory]
    [InlineData("abc", "", 0)]
    [InlineData("", "", 0)]
    [InlineData("abc", "c", 0)]
    [InlineData("abc", "bc", 0)]
    [InlineData("abc", "abcd", 0)]
    [InlineData("abcabc", "abc", 1)]
    [InlineData("abc", "", 3)]
    [InlineData("abc", "c", 3)]
    public void TryFindIndex_TextSegment_MatchesStringIndexOf(string text, string search, int firstIndex)
    {
        int expected = text.IndexOf(search, firstIndex, StringComparison.Ordinal);
        var seg = new TextSegment("xx" + text + "yy", 2, text.Length);

        Assert.Equal(expected >= 0, seg.TryFindIndex(new TextSegment(search), firstIndex, out int index));
        Assert.Equal(expected, index);
        if (firstIndex == 0)
        {
            Assert.Equal(expected >= 0, seg.TryFindIndex(new TextSegment(search), out index));
            Assert.Equal(expected, index);
        }
    }

    [Theory]
    [InlineData("abc", 'c', 0)]
    [InlineData("abc", 'z', 0)]
    [InlineData("", 'a', 0)]
    [InlineData("abcabc", 'a', 1)]
    [InlineData("abc", 'c', 3)]
    public void TryFindIndex_Char_MatchesStringIndexOf(string text, char c, int firstIndex)
    {
        int expected = text.IndexOf(c, firstIndex);
        var seg = new TextSegment("xx" + text + "yy", 2, text.Length);

        Assert.Equal(expected >= 0, seg.TryFindIndex(c, firstIndex, out int index));
        Assert.Equal(expected, index);
        if (firstIndex == 0)
        {
            Assert.Equal(expected >= 0, seg.TryFindIndex(c, out index));
            Assert.Equal(expected, index);
        }
    }

    [Fact]
    public void TryFindIndex_Char_ThrowsOnOutOfRangeFirstIndex()
    {
        var seg = new TextSegment("xxabcyy", 2, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindIndex('a', -1, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindIndex('a', 4, out _));
    }

    [Theory]
    [InlineData("abcabc", "abc", 5, 3)]
    [InlineData("abcabc", "abc", 4, 0)]
    [InlineData("abcabc", "abc", 1, -1)]
    [InlineData("abc", "abcd", 2, -1)]
    [InlineData("abc", "", 2, 3)]
    [InlineData("abc", "", 0, 1)]
    [InlineData("abc", "", -1, 0)]
    [InlineData("", "", -1, 0)]
    [InlineData("", "a", -1, -1)]
    public void TryFindLastIndex_TextSegment_WithLastIndex_EdgeCases(string text, string search, int lastIndex, int expected)
    {
        var seg = new TextSegment("xx" + text + "yy", 2, text.Length);
        Assert.Equal(expected >= 0, seg.TryFindLastIndex(new TextSegment(search), lastIndex, out int index));
        Assert.Equal(expected, index);
        if (lastIndex == text.Length - 1)
        {
            Assert.Equal(expected >= 0, seg.TryFindLastIndex(new TextSegment(search), out index));
            Assert.Equal(expected, index);
        }
    }

    [Theory]
    [InlineData("abacad", 'a', 5, 4)]
    [InlineData("abacad", 'a', 3, 2)]
    [InlineData("abacad", 'z', 5, -1)]
    [InlineData("abc", 'a', -1, -1)]
    [InlineData("", 'a', -1, -1)]
    public void TryFindLastIndex_Char_WithLastIndex_EdgeCases(string text, char c, int lastIndex, int expected)
    {
        var seg = new TextSegment("xx" + text + "yy", 2, text.Length);
        Assert.Equal(expected >= 0, seg.TryFindLastIndex(c, lastIndex, out int index));
        Assert.Equal(expected, index);
        if (lastIndex == text.Length - 1)
        {
            Assert.Equal(expected >= 0, seg.TryFindLastIndex(c, out index));
            Assert.Equal(expected, index);
        }
    }

    [Fact]
    public void TryFindLastIndex_ThrowsOnOutOfRangeLastIndex()
    {
        var seg = new TextSegment("xxabcyy", 2, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindLastIndex(new TextSegment("a"), -2, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindLastIndex(new TextSegment("a"), 3, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindLastIndex('a', -2, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindLastIndex('a', 3, out _));
    }

    [Fact]
    public void TryFindIndex_TextSegment_ThrowsOnOutOfRangeFirstIndex()
    {
        var seg = new TextSegment("xxabcyy", 2, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindIndex(new TextSegment("a"), -1, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.TryFindIndex(new TextSegment("a"), 4, out _));
    }

    [Fact]
    public void TryFindIndex_Char_WithStartIndex_Works()
    {
        var seg = new TextSegment("abacad");
        Assert.True(seg.TryFindIndex('a', 2, out int idx));
        Assert.Equal(2, idx);

        Assert.False(seg.TryFindIndex('z', 0, out _));
    }

    [Fact]
    public void TryFindLastIndex_TextSegment_Works()
    {
        var seg = new TextSegment("ababcabc");
        var search = new TextSegment("abc");
        Assert.True(seg.TryFindLastIndex(search, out int idx));
        Assert.Equal(5, idx);

        var notFound = new TextSegment("xyz");
        Assert.False(seg.TryFindLastIndex(notFound, out _));
    }

    [Fact]
    public void TryFindLastIndex_TextSegment_WithLastIndex_Works()
    {
        var seg = new TextSegment("ababcabcabc");
        var search = new TextSegment("abc");
        Assert.True(seg.TryFindLastIndex(search, 6, out int idx));
        Assert.Equal(2, idx);

        Assert.True(seg.TryFindLastIndex(search, 10, out int idx2));
        Assert.Equal(8, idx2);

        Assert.False(seg.TryFindLastIndex(search, 2, out _));
    }

    [Fact]
    public void TryFindLastIndex_Char_Works()
    {
        var seg = new TextSegment("abacad");
        Assert.True(seg.TryFindLastIndex('a', out int idx));
        Assert.Equal(4, idx);

        Assert.False(seg.TryFindLastIndex('z', out _));
    }

    [Fact]
    public void TryFindLastIndex_Char_WithLastIndex_Works()
    {
        var seg = new TextSegment("abacad");
        Assert.True(seg.TryFindLastIndex('a', 3, out int idx));
        Assert.Equal(2, idx);

        Assert.False(seg.TryFindLastIndex('z', 5, out _));
    }

    [Fact]
    public void Split_Works()
    {
        var seg = new TextSegment("a,b,,c");
        var parts = seg.Split(',').ToList();
        Assert.Equal(4, parts.Count);
        Assert.Equal("a", parts[0].ToString());
        Assert.Equal("b", parts[1].ToString());
        Assert.Equal("", parts[2].ToString());
        Assert.Equal("c", parts[3].ToString());
    }

    [Fact]
    public void Split_SkipEmpty_Works()
    {
        var seg = new TextSegment("a,b,,c");
        var parts = seg.Split(',', skipEmpty: true).ToList();
        Assert.Equal(3, parts.Count);
        Assert.Equal("a", parts[0].ToString());
        Assert.Equal("b", parts[1].ToString());
        Assert.Equal("c", parts[2].ToString());
    }

    [Fact]
    public void Trim_Works()
    {
        var seg = new TextSegment("  hello  ");
        var trimmed = seg.Trim();
        Assert.Equal("hello", trimmed.ToString());
    }

    [Fact]
    public void Trim_WithCharArray_Works()
    {
        var seg = new TextSegment(".,,hello,,");
        var trimmed = seg.Trim(',', '.');
        Assert.Equal("hello", trimmed.ToString());
    }

    [Fact]
    public void Trim_WithChar_Works()
    {
        var seg = new TextSegment("xxhelloxx");
        var trimmed = seg.Trim('x');
        Assert.Equal("hello", trimmed.ToString());
    }

    [Fact]
    public void TrimStart_Works()
    {
        var seg = new TextSegment("  hello  ");
        var trimmed = seg.TrimStart();
        Assert.Equal("hello  ", trimmed.ToString());
    }

    [Fact]
    public void TrimEnd_Works()
    {
        var seg = new TextSegment("  hello  ");
        var trimmed = seg.TrimEnd();
        Assert.Equal("  hello", trimmed.ToString());
    }

    [Fact]
    public void TrimStart_WithCharArray_Works()
    {
        var seg = new TextSegment(".,,hello,,");
        var trimmed = seg.TrimStart(',', '.');
        Assert.Equal("hello,,", trimmed.ToString());
    }

    [Fact]
    public void TrimEnd_WithCharArray_Works()
    {
        var seg = new TextSegment(".,,hello,,");
        var trimmed = seg.TrimEnd(',', '.');
        Assert.Equal(".,,hello", trimmed.ToString());
    }

    [Fact]
    public void TrimStart_WithChar_Works()
    {
        var seg = new TextSegment("xxhelloxx");
        var trimmed = seg.TrimStart('x');
        Assert.Equal("helloxx", trimmed.ToString());
    }

    [Fact]
    public void TrimEnd_WithChar_Works()
    {
        var seg = new TextSegment("xxhelloxx");
        var trimmed = seg.TrimEnd('x');
        Assert.Equal("xxhello", trimmed.ToString());
    }

    [Fact]
    public void StartsWith_Char_Works()
    {
        var seg = new TextSegment("abc");
        Assert.True(seg.StartsWith('a'));
        Assert.False(seg.StartsWith('b'));
    }

    [Fact]
    public void EndsWith_Char_Works()
    {
        var seg = new TextSegment("abc");
        Assert.True(seg.EndsWith('c'));
        Assert.False(seg.EndsWith('b'));
    }

    [Fact]
    public void Contains_Char_Works()
    {
        var seg = new TextSegment("abc");
        Assert.True(seg.Contains('b'));
        Assert.False(seg.Contains('z'));
    }

    [Fact]
    public void Equality_Works()
    {
        var seg1 = new TextSegment("hello");
        var seg2 = new TextSegment("hello");
        var seg3 = new TextSegment("hell");
        Assert.True(seg1.Equals(seg2));
        Assert.True(seg1 == seg2);
        Assert.False(seg1 != seg2);
        Assert.False(seg1.Equals(seg3));
    }

    [Fact]
    public void Equals_String_Works()
    {
        var seg = new TextSegment("test");
        Assert.True(seg.Equals("test"));
        Assert.False(seg.Equals("other"));
    }

    [Fact]
    public void ToString_ReturnsExpected()
    {
        var seg = new TextSegment("abcdef", 2, 3);
        Assert.Equal("cde", seg.ToString());
    }

#if !CORE_NETSTANDARD2_0
    [Fact]
    public void AsSpan_Works()
    {
        var seg = new TextSegment("abcdef", 2, 3);
        var span = seg.AsSpan();
        Assert.Equal("cde", span.ToString());
    }
#endif

    [Fact]
    public void ImplicitConversions_Work()
    {
        TextSegment seg = "abc";
        string str = seg;
        Assert.Equal("abc", str);
    }

    [Theory]
    [InlineData("true", typeof(bool), true)]
    [InlineData("123", typeof(byte), (byte)123)]
    [InlineData("A", typeof(char), 'A')]
    [InlineData("2024-06-19", typeof(DateTime), "2024-06-19")] // DateTime parsed below
    [InlineData("123.45", typeof(decimal), 123.45)]
    [InlineData("123.45", typeof(double), 123.45)]
    [InlineData("12345", typeof(short), (short)12345)]
    [InlineData("123456", typeof(int), 123456)]
    [InlineData("1234567890123", typeof(long), 1234567890123L)]
    [InlineData("42", typeof(sbyte), (sbyte)42)]
    [InlineData("3.14", typeof(float), 3.14f)]
    [InlineData("54321", typeof(ushort), (ushort)54321)]
    [InlineData("1234567890", typeof(uint), 1234567890u)]
    [InlineData("1234567890123456789", typeof(ulong), 1234567890123456789ul)]
    [InlineData("test", typeof(string), "test")]
    public void ToType_ConvertsToSupportedTypes(string input, Type targetType, object expected)
    {
        var seg = new TextSegment(input);

        object result = seg.ToType(targetType, System.Globalization.CultureInfo.InvariantCulture);

        if (targetType == typeof(DateTime))
        {
            // DateTime needs to be parsed for expected value
            var expectedDate = DateTime.Parse((string)expected, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(expectedDate, result);
        }
        else if (targetType == typeof(float))
        {
            Assert.Equal((float)expected, (float)result, 3);
        }
        else if (targetType == typeof(double))
        {
            Assert.Equal((double)expected, (double)result, 6);
        }
        else if (targetType == typeof(decimal))
        {
            // The expected value is a double (attributes can't hold decimals); .NET 11 converts doubles to decimal with more digits
            // (123.45 -> 123.45000000000000284...), so compare rounded.
            Assert.Equal(Convert.ToDecimal(expected), Convert.ToDecimal(result), 10);
        }
        else
        {
            Assert.Equal(expected, result);
        }
    }

    [Fact]
    public void ToType_ReturnsSelfForTextSegment()
    {
        var seg = new TextSegment("abc");
        var result = seg.ToType(typeof(TextSegment), null);
        Assert.IsType<TextSegment>(result);
        Assert.Equal(seg, (TextSegment)result);
    }

    [Fact]
    public void ToType_ThrowsOnNullType()
    {
        var seg = new TextSegment("abc");
        Assert.Throws<ArgumentNullException>(() => seg.ToType(null, null));
    }

    [Fact]
    public void ToType_FallbacksToChangeTypeForUnknownType()
    {
        var seg = new TextSegment("abc");
        // object is not handled explicitly, so this will fallback to Convert.ChangeType
        var result = seg.ToType(typeof(object), null);
        Assert.Equal("abc", result);
    }

    [Fact]
    public void ToType_NullOnInvalidConversion()
    {
        var seg = new TextSegment("notanumber");
        Assert.Null(seg.ToType(typeof(int), null));
    }

    [Fact]
    public void TrimStart_String_Works()
    {
        var seg = new TextSegment("foobarfoobarhellofoobar");
        var trimmed = seg.TrimStart("foobar");
        Assert.Equal("hellofoobar", trimmed.ToString());

        // Should trim multiple occurrences
        var seg2 = new TextSegment("abcabcabcxyz");
        var trimmed2 = seg2.TrimStart("abc");
        Assert.Equal("xyz", trimmed2.ToString());

        // Should not trim if not at start
        var seg3 = new TextSegment("xabcabc");
        var trimmed3 = seg3.TrimStart("abc");
        Assert.Equal("xabcabc", trimmed3.ToString());

        // Should return empty if all trimmed
        var seg4 = new TextSegment("abcabc");
        var trimmed4 = seg4.TrimStart("abc");
        Assert.Equal("", trimmed4.ToString());

        // Should return original if trimStr is empty
        var seg5 = new TextSegment("abcabc");
        var trimmed5 = seg5.TrimStart("");
        Assert.Equal("abcabc", trimmed5.ToString());

        // Should return original if trimStr is null
        var seg6 = new TextSegment("abcabc");
        var trimmed6 = seg6.TrimStart((string)null);
        Assert.Equal("abcabc", trimmed6.ToString());
    }

    [Fact]
    public void TrimEnd_String_Works()
    {
        var seg = new TextSegment("foobarhellofoobarfoobar");
        var trimmed = seg.TrimEnd("foobar");
        Assert.Equal("foobarhello", trimmed.ToString());

        // Should trim multiple occurrences
        var seg2 = new TextSegment("xyzabcabcabc");
        var trimmed2 = seg2.TrimEnd("abc");
        Assert.Equal("xyz", trimmed2.ToString());

        // Should not trim if not at end
        var seg3 = new TextSegment("abcabcx");
        var trimmed3 = seg3.TrimEnd("abc");
        Assert.Equal("abcabcx", trimmed3.ToString());

        // Should return empty if all trimmed
        var seg4 = new TextSegment("abcabc");
        var trimmed4 = seg4.TrimEnd("abc");
        Assert.Equal("", trimmed4.ToString());

        // Should return original if trimStr is empty
        var seg5 = new TextSegment("abcabc");
        var trimmed5 = seg5.TrimEnd("");
        Assert.Equal("abcabc", trimmed5.ToString());

        // Should return original if trimStr is null
        var seg6 = new TextSegment("abcabc");
        var trimmed6 = seg6.TrimEnd((string)null);
        Assert.Equal("abcabc", trimmed6.ToString());
    }

    [Fact]
    public void SubSegment_BasicExtraction_Works()
    {
        var seg = new TextSegment("abc[START]middle[END]xyz");
        int rest;
        var result = seg.SubSegment(0, "[START]", "[END]", out rest);
        Assert.NotNull(result);
        Assert.Equal("middle", result.Value.ToString());
        Assert.Equal(seg.ToString().IndexOf("[END]"), rest);
    }

    [Fact]
    public void SubSegment_IncludeSearchStrings_Works()
    {
        var seg = new TextSegment("abc[START]middle[END]xyz");
        int rest;
        var result = seg.SubSegment(0, "[START]", "[END]", out rest, includeSearchStrings: true);
        Assert.NotNull(result);
        Assert.Equal("[START]middle[END]", result.Value.ToString());
    }

    [Fact]
    public void SubSegment_EmptyStartAfter_Works()
    {
        var seg = new TextSegment("foo:bar;baz");
        int rest;
        var result = seg.SubSegment(0, TextSegment.Empty, ";", out rest);
        Assert.NotNull(result);
        Assert.Equal("foo:bar", result.Value.ToString());
    }

    [Fact]
    public void SubSegment_EmptyEndBefore_Works()
    {
        var seg = new TextSegment("foo:bar;baz");
        int rest;
        var result = seg.SubSegment(0, ";", TextSegment.Empty, out rest);
        Assert.NotNull(result);
        Assert.Equal("baz", result.Value.ToString());
    }

    [Fact]
    public void SubSegment_NotFound_ReturnsNull()
    {
        var seg = new TextSegment("foo:bar;baz");
        int rest;
        var result = seg.SubSegment(0, "[", "]", out rest);
        Assert.Null(result);
    }

    [Fact]
    public void SubSegment_StartAfterNotFound_ReturnsNull()
    {
        var seg = new TextSegment("foo:bar;baz");
        int rest;
        var result = seg.SubSegment(0, "NOPE", ";", out rest);
        Assert.Null(result);
    }

    [Fact]
    public void SubSegment_EndBeforeNotFound_ReturnsNull()
    {
        var seg = new TextSegment("foo:bar;baz");
        int rest;
        var result = seg.SubSegment(0, "foo:", "NOPE", out rest);
        Assert.Null(result);
    }

    [Fact]
    public void SubSegment_Handles_OverlappingMarkers()
    {
        var seg = new TextSegment("xx[START][END]yy");
        int rest;
        var result = seg.SubSegment(0, "[START]", "[END]", out rest);
        Assert.NotNull(result);
        Assert.Equal("", result.Value.ToString());
    }

    [Fact]
    public void SubSegment_Handles_NestedMarkers()
    {
        var seg = new TextSegment("a[START]b[START]c[END]d[END]e");
        int rest;
        var result = seg.SubSegment(0, "[START]", "[END]", out rest);
        Assert.NotNull(result);
        Assert.Equal("b[START]c", result.Value.ToString());
    }

    [Fact]
    public void ToStringCached_ReturnsContentValue()
    {
        var cache = new StringInternCache(8, 1024);
        var seg = new TextSegment("hello world", 6, 5); // "world"

        Assert.Equal("world", seg.ToStringCached(cache));
    }

    [Fact]
    public void ToStringCached_EmptySegment_ReturnsEmptyString()
    {
        var cache = new StringInternCache(8, 1024);
        var seg = TextSegment.Empty;

        Assert.Equal("", seg.ToStringCached(cache));
    }

    [Fact]
    public void ToStringCached_ReturnsSameInstance_ForEqualContentFromDifferentSources()
    {
        var cache = new StringInternCache(8, 1024);

        var seg1 = new TextSegment("abc123");
        var seg2 = new TextSegment("xx-abc123-yy", 3, 6); // "abc123" from a different backing string

        string first = seg1.ToStringCached(cache);
        string second = seg2.ToStringCached(cache);

        Assert.Equal("abc123", first);
        Assert.Same(first, second);
    }

    [Fact]
    public void ToStringCached_UsesSharedCache_WhenCacheIsNull()
    {
        var previous = StringInternCache.Shared;
        try
        {
            StringInternCache.Shared = new StringInternCache(8, 1024);

            string viaSegment = new TextSegment("shared_segment").ToStringCached();
            string viaShared = StringInternCache.Shared.Intern("shared_segment");

            Assert.Same(viaSegment, viaShared);
        }
        finally
        {
            StringInternCache.Shared = previous;
        }
    }

    [Theory]
    [InlineData("Objects/Machine/", "/", true)]
    [InlineData("a/b/*", "/*", true)]
    [InlineData("abab", "ab", true)]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "", true)]
    [InlineData("ab", "abc", false)]
    [InlineData("a/b", "/", false)]
    public void EndsWith_ChecksOnlyTheSuffix(string text, string suffix, bool expected)
    {
        Assert.Equal(text.EndsWith(suffix, StringComparison.Ordinal), expected);
        Assert.Equal(expected, new TextSegment(text).EndsWith(new TextSegment(suffix)));
        // Also on a subsegment, so the offset into the underlying string is honored.
        Assert.Equal(expected, new TextSegment("xx" + text + "yy", 2, text.Length).EndsWith(new TextSegment(suffix)));
    }

    [Theory]
    [InlineData("/Objects/Machine", "/", true)]
    [InlineData("abab", "ab", true)]
    [InlineData("abc", "", true)]
    [InlineData("xab", "ab", false)]
    [InlineData("ab", "abc", false)]
    public void StartsWith_ChecksOnlyThePrefix(string text, string prefix, bool expected)
    {
        Assert.Equal(text.StartsWith(prefix, StringComparison.Ordinal), expected);
        Assert.Equal(expected, new TextSegment(text).StartsWith(new TextSegment(prefix)));
        Assert.Equal(expected, new TextSegment("xx" + text + "yy", 2, text.Length).StartsWith(new TextSegment(prefix)));
    }

    [Fact]
    public void SubSegment_StartIndexOnly_StaysWithinSegment()
    {
        var seg = new TextSegment("xxabcdefyy", 2, 6); // "abcdef"
        Assert.Equal("cdef", seg.SubSegment(2).ToString());
        Assert.Equal("", seg.SubSegment(6).ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => seg.SubSegment(7));
    }

    [Fact]
    public void Split_OnSubSegment_DoesNotExceedSegment()
    {
        var seg = new TextSegment("a,b|c,d", 0, 3); // "a,b"
        var parts = seg.Split(',').Select(s => s.ToString()).ToArray();
        Assert.Equal(new[] { "a", "b" }, parts);
    }

    [Fact]
    public void Split_Reset_RestartsEnumeration()
    {
        var enumerator = new TextSegment("a,b").Split(',');
        Assert.True(enumerator.MoveNext());
        Assert.True(enumerator.MoveNext());
        Assert.False(enumerator.MoveNext());
        enumerator.Reset();
        Assert.Equal("", enumerator.Current.ToString());
        Assert.True(enumerator.MoveNext());
        Assert.Equal("a", enumerator.Current.ToString());
    }

    [Fact]
    public void SubSegment_IncludeSearchStrings_SameMarker_FindsNextOccurrence()
    {
        var seg = new TextSegment("x'abc'y");
        var result = seg.SubSegment(0, "'", "'", out int rest, includeSearchStrings: true);
        Assert.NotNull(result);
        Assert.Equal("'abc'", result.Value.ToString());
        Assert.Equal(5, rest);
    }

    [Fact]
    public void SubSegment_RestStartIndex_PointsToEndMarker()
    {
        var seg = new TextSegment("a=1;b=2;");
        var result = seg.SubSegment(0, "=", ";", out int rest);
        Assert.Equal("1", result.Value.ToString());
        Assert.Equal(3, rest);
        result = seg.SubSegment(rest, "=", ";", out rest);
        Assert.Equal("2", result.Value.ToString());
        Assert.Equal(7, rest);
    }

    [Fact]
    public void SubSegment_StringOverloads_Work()
    {
        var seg = new TextSegment("key=[value]");
        Assert.Equal("value", seg.SubSegment("[", "]"));
        Assert.Equal("[value]", seg.SubSegment("[", "]", true));
        Assert.Equal("value]", seg.SubSegment("["));
        Assert.Null(seg.SubSegment("{", "}"));
    }

    [Fact]
    public void TryExtract_Works()
    {
        var seg = new TextSegment("x=42;y=3.5;");
        Assert.True(seg.TryExtract("x=", ";", out int x));
        Assert.Equal(42, x);
        Assert.True(seg.TryExtract("y=", ";", out double y, out int rest));
        Assert.Equal(3.5, y);
        Assert.Equal(10, rest);
        Assert.True(seg.TryExtract(5, "=", ";", out double y2));
        Assert.Equal(3.5, y2);
        Assert.False(seg.TryExtract("x=", ";", out DateTime _));
        Assert.False(seg.TryExtract("z=", ";", out int _));
    }

    [Fact]
    public void TryFindIndex_SingleCharSegment_AtEndOfString_Works()
    {
        var seg = new TextSegment("ab;");
        Assert.True(seg.TryFindIndex(new TextSegment(";"), 0, out int index));
        Assert.Equal(2, index);
        Assert.True(seg.TryFindLastIndex(new TextSegment(";"), 2, out index));
        Assert.Equal(2, index);
    }

    [Fact]
    public void Contains_TextSegment_Works()
    {
        var seg = new TextSegment("xxhelloyy", 2, 5);
        Assert.True(seg.Contains(new TextSegment("ell")));
        Assert.False(seg.Contains(new TextSegment("yy")));
        Assert.True(seg.Contains(TextSegment.Empty));
        Assert.True(TextSegment.Empty.Contains(TextSegment.Empty));
    }

    [Fact]
    public void Equals_NullString_ReturnsFalse()
    {
        var seg = new TextSegment("abc");
        Assert.False(seg.Equals((string)null));
        Assert.False(seg.Equals((object)null));
    }

    [Fact]
    public void Equality_IsIndependentOfUnderlyingString()
    {
        var a = new TextSegment("xxabc", 2, 3);
        var b = new TextSegment("abcyy", 0, 3);
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(a.Equals((object)"abc"));
        Assert.False(a == new TextSegment("abd"));
    }

    [Fact]
    public void Enumerator_YieldsOnlySegmentChars()
    {
        var seg = new TextSegment("xxabcyy", 2, 3);
        Assert.Equal("abc", new string(seg.ToArray()));
        Assert.Equal(3, seg.Count);
        Assert.Equal(3, seg.Length);
        Assert.Equal(2, seg.Offset);
        Assert.Equal("xxabcyy", seg.UnderlyingString);
    }

    [Fact]
    public void Default_IsInvalid()
    {
        TextSegment seg = default;
        Assert.False(seg.IsValid);
        Assert.True(seg.IsEmptyOrInvalid);
        Assert.Equal("", seg.ToString());
    }

    [Fact]
    public void Trim_OnSubSegment_RespectsBounds()
    {
        var seg = new TextSegment("  a  |  b  ", 0, 5); // "  a  "
        Assert.Equal("a", seg.Trim().ToString());
        Assert.Equal("a  ", seg.TrimStart().ToString());
        Assert.Equal("  a", seg.TrimEnd().ToString());
        Assert.Equal("", new TextSegment("   ").Trim().ToString());
        Assert.Equal("abc", new TextSegment("abc").Trim(new char[0]).ToString());
    }

#if !NETFRAMEWORK
    [Fact]
    public void Split_Foreach_DoesNotAllocate()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var seg = new TextSegment("a,bb,ccc");
        int Sum()
        {
            int sum = 0;
            foreach (var part in seg.Split(',')) sum += part.Count;
            return sum;
        }
        Sum();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int result = Sum();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(6, result);
        Assert.Equal(0, allocated);
    }
#endif

    public static IEnumerable<object[]> PrimitiveConversionCases() => new[]
    {
        new object[] { typeof(bool), "true", true },
        new object[] { typeof(byte), "7", (byte)7 },
        new object[] { typeof(char), "x", 'x' },
        new object[] { typeof(DateTime), "2024-01-02T03:04:05", new DateTime(2024, 1, 2, 3, 4, 5) },
        new object[] { typeof(decimal), "1.5", 1.5m },
        new object[] { typeof(double), "1.5", 1.5 },
        new object[] { typeof(short), "-3", (short)-3 },
        new object[] { typeof(int), "42", 42 },
        new object[] { typeof(long), "43", 43L },
        new object[] { typeof(sbyte), "-4", (sbyte)-4 },
        new object[] { typeof(float), "2.5", 2.5f },
        new object[] { typeof(ushort), "5", (ushort)5 },
        new object[] { typeof(uint), "6", 6u },
        new object[] { typeof(ulong), "8", 8ul },
    };

    [Theory]
    [MemberData(nameof(PrimitiveConversionCases))]
    public void TryToType_ConvertsPrimitivesAndNullables_GenericAndNonGeneric(Type type, string text, object expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        var provider = CultureInfo.InvariantCulture;
        var seg = new TextSegment("[" + text + "]", 1, text.Length);
        var empty = new TextSegment("[]", 1, 0);
        var invalid = new TextSegment("[##]", 1, 2);
        Type nullableType = typeof(Nullable<>).MakeGenericType(type);

        Assert.True(seg.TryToType(type, out object result, provider));
        Assert.Equal(expected, result);
        Assert.True(seg.TryToType(nullableType, out result, provider));
        Assert.Equal(expected, result);
        Assert.True(empty.TryToType(nullableType, out result, provider));
        Assert.Null(result);
        Assert.False(empty.TryToType(type, out _, provider));
        Assert.False(invalid.TryToType(type, out _, provider));
        Assert.False(invalid.TryToType(nullableType, out _, provider));

        Assert.Equal((true, expected), TryGeneric(type, seg));
        Assert.Equal((true, expected), TryGeneric(nullableType, seg));
        Assert.Equal((true, (object)null), TryGeneric(nullableType, empty));
        Assert.False(TryGeneric(type, empty).ok);
        Assert.False(TryGeneric(type, invalid).ok);
        Assert.False(TryGeneric(nullableType, invalid).ok);
    }

    [Fact]
    public void TryToType_StringTextSegmentAndFallback()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var seg = new TextSegment("abc");
        var empty = new TextSegment("");

        Assert.True(seg.TryToType(typeof(string), out object result));
        Assert.Equal("abc", result);
        Assert.True(default(TextSegment).TryToType(typeof(string), out result));
        Assert.Null(result);
        Assert.True(seg.TryToType(typeof(TextSegment), out result));
        Assert.Equal(seg, result);
        Assert.True(seg.TryToType(typeof(TextSegment?), out result));
        Assert.Equal(seg, result);
        Assert.True(empty.TryToType(typeof(TextSegment?), out result));
        Assert.Null(result);
        Assert.True(seg.TryToType(typeof(object), out result));
        Assert.Equal("abc", result);
        Assert.False(seg.TryToType(typeof(Guid), out result));
        Assert.Null(result);
        Assert.Throws<ArgumentNullException>(() => seg.TryToType(null, out _));

        Assert.True(seg.TryToType(out string str));
        Assert.Equal("abc", str);
        Assert.True(seg.TryToType(out TextSegment textSegment));
        Assert.Equal(seg, textSegment);
        Assert.True(seg.TryToType(out TextSegment? nullableSegment));
        Assert.Equal(seg, nullableSegment);
        Assert.True(empty.TryToType(out nullableSegment));
        Assert.Null(nullableSegment);
        Assert.True(seg.TryToType(out object obj));
        Assert.Equal("abc", obj);
        Assert.False(seg.TryToType(out Guid _));
    }

    [Fact]
    public void IConvertible_Members()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var seg = new TextSegment("ab");
        Assert.Equal(TypeCode.String, seg.GetTypeCode());
        Assert.Throws<FormatException>(() => seg.ToChar(null));
        Assert.Equal("ab", seg.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Split_NonGenericEnumeration()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var parts = new List<object>();
        System.Collections.IEnumerator enumerator = ((System.Collections.IEnumerable)new TextSegment("a,b").Split(',')).GetEnumerator();
        while (enumerator.MoveNext()) parts.Add(enumerator.Current);
        Assert.Equal(new object[] { new TextSegment("a"), new TextSegment("b") }, parts);
    }

    private static (bool ok, object value) TryGeneric(Type type, TextSegment segment)
    {
        var method = typeof(TextSegmentTests).GetMethod(nameof(TryGenericTyped), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(type);
        return ((bool, object))method.Invoke(null, new object[] { segment });
    }

    private static (bool, object) TryGenericTyped<T>(TextSegment segment)
    {
        bool ok = segment.TryToType(out T value, CultureInfo.InvariantCulture);
        return (ok, value);
    }
}

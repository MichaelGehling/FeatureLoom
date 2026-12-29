using FeatureLoom.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;
using FeatureLoom.UndoRedo;
using FeatureLoom.Helpers;

namespace FeatureLoom.Extensions
{
    
    public class StringExtensionsTests
    {

        [Fact]
        public void TrimStartCanRemoveMultipleFragments()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("XyzAbc", "XyzAbc".TrimStart("Abc"));
            Assert.Equal("Xyz", "AbcXyz".TrimStart("Abc"));
            Assert.Equal("Xyz", "AbcAbcXyz".TrimStart("Abc"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void TrimEndCanRemoveMultipleFragments()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("XyzAbc", "XyzAbc".TrimEnd("Xyz"));
            Assert.Equal("Abc", "AbcXyz".TrimEnd("Xyz"));
            Assert.Equal("Abc", "AbcXyzXyz".TrimEnd("Xyz"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void TrimStartCanRemoveWholeString()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("", "Abc".TrimStart("Abc"));            

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void TrimEndCanRemoveWholeString()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("", "Abc".TrimEnd("Abc"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildWithCache_NullBuilder_ReturnsNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            StringBuilder sb = null;
            Assert.Null(sb.BuildWithCache());

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildWithCache_EmptyBuilder_ReturnsStringEmpty()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder();
            Assert.Same(string.Empty, sb.BuildWithCache());

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildWithCache_ReturnsContentValue()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var cache = new Collections.StringInternCache(8, 1024);
            var sb = new StringBuilder().Append("Hello").Append(' ').Append("World");

            Assert.Equal("Hello World", sb.BuildWithCache(cache));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildWithCache_ReturnsSameInstance_ForEqualContent()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var cache = new Collections.StringInternCache(8, 1024);

            string first = new StringBuilder().Append("abc").Append(123).BuildWithCache(cache);
            string second = new StringBuilder().Append("abc").Append(123).BuildWithCache(cache);

            Assert.Equal("abc123", first);
            Assert.Same(first, second);

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildWithCache_UsesSharedCache_WhenCacheIsNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var previous = Collections.StringInternCache.Shared;
            try
            {
                Collections.StringInternCache.Shared = new Collections.StringInternCache(8, 1024);

                string viaBuilder = new StringBuilder().Append("shared_content").BuildWithCache();
                string viaShared = Collections.StringInternCache.Shared.Intern("shared_content");

                Assert.Same(viaBuilder, viaShared);
            }
            finally
            {
                Collections.StringInternCache.Shared = previous;
            }

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildWithCache_HandlesContentLongerThanStackLimit()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var cache = new Collections.StringInternCache(8, 4096);
            string longContent = new string('x', 1000);

            string first = new StringBuilder(longContent).BuildWithCache(cache);
            string second = new StringBuilder(longContent).BuildWithCache(cache);

            Assert.Equal(longContent, first);
            Assert.Same(first, second);

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void Intern_Null_ReturnsNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string str = null;
            Assert.Null(str.Intern());

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void Intern_ReturnsSameInstance_ForEqualContent()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var cache = new Collections.StringInternCache(8, 1024);

            string a = new string("dedup".ToCharArray());
            string b = new string("dedup".ToCharArray());
            Assert.NotSame(a, b);

            string first = a.Intern(cache);
            string second = b.Intern(cache);

            Assert.Same(first, second);
            Assert.Same(a, second); // first deduplicated instance wins

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void Intern_UsesSharedCache_WhenCacheIsNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var previous = Collections.StringInternCache.Shared;
            try
            {
                Collections.StringInternCache.Shared = new Collections.StringInternCache(8, 1024);

                string viaExtension = new string("shared_str".ToCharArray()).Intern();
                string viaShared = Collections.StringInternCache.Shared.Intern("shared_str");

                Assert.Same(viaExtension, viaShared);
            }
            finally
            {
                Collections.StringInternCache.Shared = previous;
            }

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void Append_TextSegment_AppendsSegmentContent()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var segment = new Collections.TextSegment("hello world", 6, 5); // "world"
            var sb = new StringBuilder("say ");

            sb.Append(segment);

            Assert.Equal("say world", sb.ToString());

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void Append_TextSegment_IgnoresEmptyOrInvalidSegment()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder("base");

            sb.Append(Collections.TextSegment.Empty);
            sb.Append(default(Collections.TextSegment));

            Assert.Equal("base", sb.ToString());

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void Append_TextSegment_ReturnsSameBuilder_ForChaining()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder();

            var result = sb.Append(new Collections.TextSegment("ab"))
                           .Append(new Collections.TextSegment("xcdy", 1, 2)); // "cd"

            Assert.Same(sb, result);
            Assert.Equal("abcd", sb.ToString());

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Theory]
        [InlineData("aaa bbb ccc", 5, "aaa \nbbb \nccc")]
        [InlineData("aaa bbb ccc", 8, "aaa bbb \nccc")]
        [InlineData("aaa bbb", 20, "aaa bbb")]
        [InlineData("averylongword next", 5, "averylongword \nnext")]
        [InlineData("", 5, "")]
        public void TextWrap_BreaksBeforeWordsThatExceedTheLineLength(string input, int maxCharsPerLine, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, input.TextWrap(maxCharsPerLine, "\n"));
            Assert.Null(((string)null).TextWrap(maxCharsPerLine, "\n"));
        }

        // ----- Regression tests -----

        [Fact]
        public void RemoveLastPathElement_UsesOrdinalSeparatorCheck()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // '\0' is ignorable for culture-sensitive comparisons, so a culture-aware EndsWith wrongly reports a trailing separator.
            Assert.Equal("a", "a\0b".RemoveLastPathElement('\0'));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AddToPath_DoesNotDuplicateSeparator()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("a\\b", "a\\".AddToPath("\\b"));
            Assert.Equal("a/b", "a/".AddToPath("/b", '/'));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ReplaceBetween_AcceptsNullMarkers()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("X]def", "abc]def".ReplaceBetween(null, "]", "X"));
            Assert.Equal("abX", "ab[cd".ReplaceBetween("[", null, "X", true));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ReplaceBetween_SearchesOrdinal()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // The soft hyphen is ignorable for culture-sensitive comparisons and would be "found" at index 0.
            Assert.Equal("a[b]c", "a[b]c".ReplaceBetween("\u00AD", "]", "X"));
            Assert.Equal("a\r\nX\r\nc", "a\r\nb\r\nc".ReplaceBetween("\n", "\r", "X"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ReplaceBetween_EndMarkerIsSearchedAfterStartMarker()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // With removeAlsoSearchStrings the end marker must not be found inside the start marker.
            Assert.Equal("xRz", "x<!y!z".ReplaceBetween("<!", "!", "R", true));
            Assert.Equal("RR", "<!a!<!b!".ReplaceAllBetween("<!", "!", "R", true));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ReplaceAllBetween_AcceptsNullReplacement()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("[][]", "[a][b]".ReplaceAllBetween("[", "]", null));
            Assert.Equal("", "[a][b]".ReplaceAllBetween("[", "]", null, true));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ReplaceAllBetween_SearchesOrdinal()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("[a]", "[a]".ReplaceAllBetween("\u00AD", "]", "X"));
            Assert.Equal("x\n-\r\n-\r", "x\ny\r\nz\r".ReplaceAllBetween("\n", "\r", "-"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void InsertAfter_ThrowsIfMarkerIsMissing()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentOutOfRangeException>(() => "abc".InsertAfter("xyz", "!"));
            Assert.Throws<ArgumentOutOfRangeException>(() => "abc".InsertAfter("xyz", "!", true));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void InsertBeforeAndAfter_SearchOrdinal()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentOutOfRangeException>(() => "abc".InsertBefore("\u00AD", "X"));
            Assert.Throws<ArgumentOutOfRangeException>(() => "abc".InsertAfter("\u00AD", "X", true));
            Assert.Equal("a\rX\nb", "a\r\nb".InsertBefore("\n", "X"));
            Assert.Equal("a\r\nXb", "a\r\nb".InsertAfter("\n", "X"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ContainsBefore_EmptyEndMarkerSearchesWholeString()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True("abc".ContainsBefore("c", null));
            Assert.True("abc".ContainsBefore("c", ""));

            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void ContainsBefore_SearchesOrdinal()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.False("abc".ContainsBefore("\u00AD", "c"));
            Assert.True("a\r\nb;".ContainsBefore("\n", ";"));

            Assert.False(TestHelper.HasAnyLogError());
        }

        // ----- Coverage tests -----

        [Theory]
        [InlineData("abc", 'a', true)]
        [InlineData("abc", 'b', false)]
        [InlineData("", 'a', false)]
        [InlineData(null, 'a', false)]
        public void StartsWith_Char(string str, char c, bool expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            // Called explicitly, because the instance method takes precedence on most frameworks.
            Assert.Equal(expected, StringExtensions.StartsWith(str, c));
        }

        [Theory]
        [InlineData("abc", 'a', true)]
        [InlineData("abc", 'c', true)]
        [InlineData("abc", 'x', false)]
        [InlineData("", 'a', false)]
        public void Contains_Char(string str, char c, bool expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, StringExtensions.Contains(str, c));
            Assert.Throws<NullReferenceException>(() => StringExtensions.Contains(null, c));
        }

        [Fact]
        public void ToByteArray_UsesUtf8ByDefault()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(new byte[] { 0x61, 0xC3, 0xA4 }, "aä".ToByteArray());
            Assert.Equal(new byte[] { 0x61, 0x00, 0xE4, 0x00 }, "aä".ToByteArray(Encoding.Unicode));
            Assert.Empty("".ToByteArray());
            Assert.Throws<ArgumentNullException>(() => ((string)null).ToByteArray());
        }

        [Fact]
        public void BuildWithCacheAndClear_ReturnsContentAndClearsBuilder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var cache = new Collections.StringInternCache(8, 1024);
            var sb = new StringBuilder("abc");
            string first = sb.BuildWithCacheAndClear(cache);
            Assert.Equal("abc", first);
            Assert.Equal(0, sb.Length);

            sb.Append("abc");
            Assert.Same(first, sb.BuildWithCacheAndClear(cache));
            Assert.Equal(0, sb.Length);

            Assert.Equal("", sb.BuildWithCacheAndClear(cache));
            Assert.Null(((StringBuilder)null).BuildWithCacheAndClear());
        }

        [Theory]
        [InlineData("a", "b", '\\', "a\\b")]
        [InlineData("a\\", "b", '\\', "a\\b")]
        [InlineData("a", "\\b", '\\', "a\\b")]
        [InlineData("a\\", "\\b", '\\', "a\\b")]
        [InlineData("", "b", '\\', "b")]
        [InlineData("", "\\b", '\\', "\\b")]
        [InlineData("a", "", '\\', "a\\")]
        [InlineData("a", null, '\\', "a\\")]
        [InlineData("a/", "b", '/', "a/b")]
        [InlineData("a\\", "b", '/', "a\\/b")]
        public void AddToPath_JoinsWithExactlyOneSeparator(string pathBase, string pathExtension, char seperator, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, pathBase.AddToPath(pathExtension, seperator));
        }

        [Fact]
        public void AddToPath_UsesBackslashByDefault_AndThrowsForNullBase()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("a\\b", "a".AddToPath("b"));
            Assert.Throws<NullReferenceException>(() => ((string)null).AddToPath("b"));
        }

        [Theory]
        [InlineData("a\\b\\c", '\\', "a\\b")]
        [InlineData("a\\b\\c\\", '\\', "a\\b\\")]
        [InlineData("a\\\\b", '\\', "a")]
        [InlineData("c", '\\', "")]
        [InlineData("\\c", '\\', "")]
        [InlineData("c\\", '\\', "\\")]
        [InlineData("", '\\', "")]
        [InlineData("a/b/c", '/', "a/b")]
        [InlineData("a\\b", '/', "")]
        public void RemoveLastPathElement_Table(string path, char seperator, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, path.RemoveLastPathElement(seperator));
        }

        [Theory]
        [InlineData("a\\b\\c", '\\', "c")]
        [InlineData("a\\b\\c\\", '\\', "c")]
        [InlineData("c", '\\', "c")]
        [InlineData("\\\\", '\\', "")]
        [InlineData("", '\\', "")]
        [InlineData("a/b", '/', "b")]
        public void GetLastPathElement_Table(string path, char seperator, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, path.GetLastPathElement(seperator));
        }

        [Fact]
        public void PathElements_UseBackslashByDefault_AndRejectNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("a", "a\\b".RemoveLastPathElement());
            Assert.Equal("b", "a\\b".GetLastPathElement());
            Assert.Throws<NullReferenceException>(() => ((string)null).RemoveLastPathElement());
            Assert.Throws<ArgumentNullException>(() => ((string)null).GetLastPathElement());
        }

        [Fact]
        public void MakeValidFilename_ReplacesInvalidChars()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("abc.txt", "abc.txt".MakeValidFilename());
            Assert.Equal("a_b_c", "a/b\0c".MakeValidFilename());
            Assert.Equal("a-b", "a/b".MakeValidFilename('-'));
            Assert.Equal("", "".MakeValidFilename());
            Assert.Throws<NullReferenceException>(() => ((string)null).MakeValidFilename());
        }

        [Fact]
        public void MakeValidFilePath_ReplacesInvalidCharsButKeepsSeparators()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("a\\b/c.txt", "a\\b/c.txt".MakeValidFilePath());
            Assert.Equal("a\\_b", "a\\\0b".MakeValidFilePath());
            Assert.Equal("a-b", "a\0b".MakeValidFilePath('-'));
            Assert.Throws<NullReferenceException>(() => ((string)null).MakeValidFilePath());
        }

        [Fact]
        public void TextWrap_UsesProvidedLineBreak()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("aaa <br>bbb", "aaa bbb".TextWrap(4, "<br>"));
            Assert.Equal("aaa bbb", "aaa bbb".TextWrap(4, null));
            Assert.Equal("aaa", "aaa".TextWrap(1, "\n"));
        }

        [Theory]
        [InlineData("xxaxx", 'x', "a", "axx", "xxa")]
        [InlineData("xaxbx", 'x', "axb", "axbx", "xaxb")]
        [InlineData("xxx", 'x', "", "", "")]
        [InlineData("abc", 'x', "abc", "abc", "abc")]
        [InlineData("", 'x', "", "", "")]
        public void TrimChar_TrimCharStart_TrimCharEnd(string str, char trimChar, string expectedBoth, string expectedStart, string expectedEnd)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expectedBoth, str.TrimChar(trimChar));
            Assert.Equal(expectedStart, str.TrimCharStart(trimChar));
            Assert.Equal(expectedEnd, str.TrimCharEnd(trimChar));
        }

        [Fact]
        public void TrimCharMethods_ThrowForNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentNullException>(() => ((string)null).TrimChar('x'));
            Assert.Throws<ArgumentNullException>(() => ((string)null).TrimCharStart('x'));
            Assert.Throws<ArgumentNullException>(() => ((string)null).TrimCharEnd('x'));
        }

        [Theory]
        [InlineData("abab", "ab", "", "")]
        [InlineData("abXab", "ab", "Xab", "abX")]
        [InlineData("abc", "", "abc", "abc")]
        [InlineData("abc", null, "abc", "abc")]
        [InlineData("abc", "abcd", "abc", "abc")]
        [InlineData("", "ab", "", "")]
        public void TrimStart_TrimEnd_String(string str, string trimStr, string expectedStart, string expectedEnd)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expectedStart, str.TrimStart(trimStr));
            Assert.Equal(expectedEnd, str.TrimEnd(trimStr));
        }

        [Fact]
        public void TryExtract_Pattern_ExtractsOneToEightValues()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True("id=42;".TryExtract("id={id};", out int i1));
            Assert.Equal(42, i1);

            Assert.True("x=1, y=abc".TryExtract("x={x}, y={y}", out int x, out string y));
            Assert.Equal((1, "abc"), (x, y));

            Assert.True("1/2/3".TryExtract("{a}/{b}/{c}", out int a3, out int b3, out int c3));
            Assert.Equal((1, 2, 3), (a3, b3, c3));

            Assert.True("1/2/3/4".TryExtract("{a}/{b}/{c}/{d}", out int a4, out int b4, out int c4, out int d4));
            Assert.Equal((1, 2, 3, 4), (a4, b4, c4, d4));

            Assert.True("1/2/3/4/5".TryExtract("{a}/{b}/{c}/{d}/{e}", out int a5, out int b5, out int c5, out int d5, out int e5));
            Assert.Equal((1, 2, 3, 4, 5), (a5, b5, c5, d5, e5));

            Assert.True("1/2/3/4/5/6".TryExtract("{a}/{b}/{c}/{d}/{e}/{f}", out int a6, out int b6, out int c6, out int d6, out int e6, out int f6));
            Assert.Equal((1, 2, 3, 4, 5, 6), (a6, b6, c6, d6, e6, f6));

            Assert.True("1/2/3/4/5/6/7".TryExtract("{a}/{b}/{c}/{d}/{e}/{f}/{g}", out int a7, out int b7, out int c7, out int d7, out int e7, out int f7, out int g7));
            Assert.Equal((1, 2, 3, 4, 5, 6, 7), (a7, b7, c7, d7, e7, f7, g7));

            Assert.True("1/2/3/4/5/6/7/8".TryExtract("{a}/{b}/{c}/{d}/{e}/{f}/{g}/{h}", out int a8, out int b8, out int c8, out int d8, out int e8, out int f8, out int g8, out int h8));
            Assert.Equal((1, 2, 3, 4, 5, 6, 7, 8), (a8, b8, c8, d8, e8, f8, g8, h8));
        }

        [Fact]
        public void TryExtract_Pattern_ReturnsFalseOnMismatch()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.False("id=abc;".TryExtract("id={id};", out int _));
            Assert.False("key=42;".TryExtract("id={id}!", out int _));
            // More requested values than placeholders.
            Assert.False("1/2".TryExtract("{a}/{b}", out int _, out int _, out int _));
        }

        [Fact]
        public void TryExtract_Pattern_UsesInvariantCulture()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var oldCulture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                Assert.True("v=1.5;".TryExtract("v={v};", out double v));
                Assert.Equal(1.5, v);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = oldCulture;
            }
        }

        [Fact]
        public void TryExtract_Pattern_ThrowsForInvalidArguments()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentNullException>(() => "x".TryExtract(null, out int _));
            Assert.Throws<ArgumentNullException>(() => ((string)null).TryExtract("{a}", out int _));
            Assert.ThrowsAny<Exception>(() => "12".TryExtract("{a}{b}", out int _, out int _));
        }

        [Fact]
        public void TryExtract_Markers()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True("id=42;".TryExtract("id=", ";", out int v1));
            Assert.Equal(42, v1);

            Assert.False("id=42;".TryExtract("key=", ";", out int _));
            Assert.False("id=42;".TryExtract("id=", "!", out int _));
            Assert.False("id=abc;".TryExtract("id=", ";", out int _));

            Assert.True("42".TryExtract(null, null, out int v2));
            Assert.Equal(42, v2);
            Assert.True("id=42".TryExtract("id=", "", out int v3));
            Assert.Equal(42, v3);

            Assert.True("a=1;a=2;".TryExtract(4, "a=", ";", out int v4));
            Assert.Equal(2, v4);

            Assert.True("a=1;a=2;".TryExtract("a=", ";", out int v5, out int rest5));
            Assert.Equal(1, v5);
            Assert.Equal(3, rest5);

            Assert.True("a=1;a=2;".TryExtract(rest5, "a=", ";", out int v6, out int rest6));
            Assert.Equal(2, v6);
            Assert.Equal(7, rest6);

            Assert.True("x[ab]y".TryExtract(0, "[", "]", out string s, out _, true));
            Assert.Equal("[ab]", s);

            Assert.True("v=1.5;".TryExtract("v=", ";", out double d));
            Assert.Equal(1.5, d);

            Assert.Throws<ArgumentNullException>(() => ((string)null).TryExtract("a", "b", out int _));
        }

        [Fact]
        public void Substring_Markers()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("b", "a[b]c".Substring("[", "]"));
            Assert.Equal("b]c", "a[b]c".Substring("["));
            Assert.Equal("a[b", "a[b]c".Substring(null, "]"));
            Assert.Equal("a[b]c", "a[b]c".Substring("", ""));
            Assert.Equal("", "a[]c".Substring("[", "]"));
            Assert.Null("a[b]c".Substring("{", "]"));
            Assert.Null("a[b]c".Substring("[", "}"));

            Assert.Equal("c", "[a][b][c]".Substring(6, "[", "]", out int rest));
            Assert.Equal(8, rest);
            Assert.Equal("[b]", "[a][b][c]".Substring(1, "[", "]", out rest, true));

            Assert.Throws<ArgumentNullException>(() => ((string)null).Substring("[", "]"));
        }

        [Theory]
        [InlineData("a[b]c", "[", "]", "x", false, "a[x]c")]
        [InlineData("a[b]c", "[", "]", "x", true, "axc")]
        [InlineData("a[b]c", "[", "]", "", false, "a[]c")]
        [InlineData("a[b]c", "[", "]", null, true, "ac")]
        [InlineData("a[b]c", "{", "]", "x", false, "a[b]c")]
        [InlineData("a[b]c", "[", "}", "x", false, "a[b]c")]
        [InlineData("a]b[c", "[", "]", "x", false, "a]b[c")]
        [InlineData("a[b]c", "", "", "x", false, "x")]
        [InlineData("a[b]c", "[", null, "x", false, "a[x")]
        [InlineData("[a][b]", "[", "]", "x", false, "[x][b]")]
        public void ReplaceBetween_Table(string str, string startAfter, string endBefore, string replacement, bool removeAlsoSearchStrings, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, str.ReplaceBetween(startAfter, endBefore, replacement, removeAlsoSearchStrings));
        }

        [Theory]
        [InlineData("[a][b]", "[", "]", "x", false, "[x][x]")]
        [InlineData("[a][b]", "[", "]", "x", true, "xx")]
        [InlineData("[a]-[b]", "[", "]", "", true, "-")]
        [InlineData("[a][b", "[", "]", "x", false, "[x][b")]
        [InlineData("abc", "[", "]", "x", false, "abc")]
        [InlineData("[a]", "[", "]", "[b]", false, "[[b]]")]
        [InlineData("<<a>><<b>>", "<<", ">>", "x", false, "<<x>><<x>>")]
        [InlineData("a]b]", null, "]", "x", false, "x]b]")]
        [InlineData("[a][b", "[", "", "x", false, "[x")]
        public void ReplaceAllBetween_Table(string str, string startAfter, string endBefore, string replacement, bool removeAlsoSearchStrings, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, str.ReplaceAllBetween(startAfter, endBefore, replacement, removeAlsoSearchStrings));
        }

        [Theory]
        [InlineData("a-b-c", "-", false, "a+-b-c", "a-+b-c")]
        [InlineData("a-b-c", "-", true, "a-b+-c", "a-b-+c")]
        [InlineData("a--b", "--", false, "a+--b", "a--+b")]
        [InlineData("abc", "", false, "+abc", "+abc")]
        [InlineData("abc", null, true, "+abc", "+abc")]
        [InlineData("abc", "abc", false, "+abc", "abc+")]
        public void InsertBefore_InsertAfter_Table(string str, string marker, bool backwardSearch, string expectedBefore, string expectedAfter)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expectedBefore, str.InsertBefore(marker, "+", backwardSearch));
            Assert.Equal(expectedAfter, str.InsertAfter(marker, "+", backwardSearch));
        }

        [Fact]
        public void InsertBefore_ThrowsIfMarkerIsMissing()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => "abc".InsertBefore("x", "+"));
            Assert.Equal("marker", ex.ParamName);
            Assert.Throws<ArgumentOutOfRangeException>(() => "abc".InsertBefore("x", "+", true));
        }

        [Theory]
        [InlineData("ab;c", "b", ";", true)]
        [InlineData("ab;c", "c", ";", false)]
        [InlineData("ab;c", "b;", ";", false)]
        [InlineData("ab;c", "", ";", true)]
        [InlineData("ab;c;", "c", ";", false)]
        [InlineData("abc", "x", null, false)]
        public void ContainsBefore_Table(string str, string searchStr, string endBefore, bool expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(expected, str.ContainsBefore(searchStr, endBefore));
        }

        [Fact]
        public void ContainsBefore_ThrowsIfEndMarkerIsMissing()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentOutOfRangeException>(() => "abc".ContainsBefore("a", ";"));
        }

        [Fact]
        public void ConvertTo_ConvertsWithProvidedCulture()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(42, "42".ConvertTo<int>());
            Assert.Equal(-7L, "-7".ConvertTo<long>(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(1.5, "1.5".ConvertTo<double>(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(1.5, "1,5".ConvertTo<double>(new System.Globalization.CultureInfo("de-DE")));
            Assert.True("true".ConvertTo<bool>());
            Assert.Equal("abc", "abc".ConvertTo<string>());
        }

        [Fact]
        public void ConvertTo_UsesCurrentCultureIfProviderIsNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var oldCulture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                Assert.Equal(1.5, "1,5".ConvertTo<double>());
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = oldCulture;
            }
        }

        [Fact]
        public void ConvertTo_ThrowsForInvalidInput()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<InvalidCastException>(() => "abc".ConvertTo<int>(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Throws<ArgumentNullException>(() => ((string)null).ConvertTo<int>());
        }

        [Fact]
        public void GetStringAndClear_ReturnsContentAndClearsBuilder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder("abc");
            Assert.Equal("abc", sb.GetStringAndClear());
            Assert.Equal(0, sb.Length);
            Assert.Equal("", sb.GetStringAndClear());
            Assert.Throws<NullReferenceException>(() => ((StringBuilder)null).GetStringAndClear());
        }

        [Fact]
        public void Append_TextSegment_ThrowsForNullBuilder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<NullReferenceException>(() => StringExtensions.Append(null, new Collections.TextSegment("a")));
            var sb = new StringBuilder();
            StringExtensions.Append(sb, new Collections.TextSegment("abcd", 1, 2));
            Assert.Equal("bc", sb.ToString());
        }

#if CORE_NETSTANDARD2_0
        [Fact]
        public void Split_Polyfills()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(new[] { "a", "b" }, StringExtensions.Split("a,,b", ',', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(new[] { "a", "", "b" }, StringExtensions.Split("a,,b", ',', StringSplitOptions.None));
            Assert.Equal(new[] { "a", ",b" }, StringExtensions.Split("a,,b", ',', 2, StringSplitOptions.None));
        }
#endif

    }
}

using System;
using System.Globalization;
using System.Text;
using FeatureLoom.Collections;
using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Extensions
{
    public class StringBuilderExtensionsTests
    {
        [Fact]
        public void AppendInterpolatedAppendsLiteralsAndValues()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string name = "World";
            int count = 3;
            var sb = new StringBuilder();
            sb.Append($"Hello {name}, you have {count} messages");

            Assert.Equal("Hello World, you have 3 messages", sb.ToString());
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedPreservesExistingContentAndReturnsSameInstance()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder("start-");
            var returned = sb.Append($"{1}{2}{3}");

            Assert.Same(sb, returned);
            Assert.Equal("start-123", sb.ToString());
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedHandlesVariousPrimitiveTypes()
        {
            using var testContext = TestHelper.PrepareTestContext();

            byte b = 1;
            sbyte sb2 = -2;
            short s = -3;
            ushort us = 4;
            int i = -5;
            uint ui = 6;
            long l = -7;
            ulong ul = 8;
            bool flag = true;
            char c = 'X';

            // Routed through our handler (BuildString) rather than the built-in one used by sb.Append on net6+.
            string result = StringBuilder.BuildString($"{b},{sb2},{s},{us},{i},{ui},{l},{ul},{flag},{c}");

            Assert.Equal("1,-2,-3,4,-5,6,-7,8,True,X", result);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedAppliesFormat()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int value = 255;
            double d = 3.14159;
            var sb = new StringBuilder();
            sb.Append($"{value:X2}|{d.ToString("F2", CultureInfo.InvariantCulture)}");

            Assert.Equal("FF|3.14", sb.ToString());
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedAppliesAlignment()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int value = 42;
            string result = StringBuilder.BuildString($"[{value,5}]-[{value,-5}]");

            Assert.Equal("[   42]-[42   ]", result);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedHandlesNullValue()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string nullString = null;
            var sb = new StringBuilder();
            sb.Append($"a{nullString}b");

            Assert.Equal("ab", sb.ToString());
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedHandlesTextSegment()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var segment = new TextSegment("abcXYZdef", 3, 3);
            string result = StringBuilder.BuildString($"<{segment}>");

            Assert.Equal("<XYZ>", result);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void AppendInterpolatedHandlesArraySegmentOfChar()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var chars = new char[] { 'a', 'b', 'c', 'd' };
            var segment = new ArraySegment<char>(chars, 1, 2);
            // Uses our custom handler via BuildString; the built-in sb.Append handler would call ArraySegment.ToString().
            string result = StringBuilder.BuildString($"<{segment}>");

            Assert.Equal("<bc>", result);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildCachedStringProducesExpectedResult()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string name = "World";
            int count = 3;
            string result = StringBuilder.BuildCachedString($"Hello {name}, you have {count} messages");

            Assert.Equal("Hello World, you have 3 messages", result);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildCachedStringReturnsSharedInstanceForEqualContent()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int id = 12345;
            string first = StringBuilder.BuildCachedString($"user:{id}");
            string second = StringBuilder.BuildCachedString($"user:{id}");

            Assert.Equal("user:12345", first);
            Assert.Equal(first, second);
            Assert.Same(first, second);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildCachedStringUsesProvidedCache()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var cache = new StringInternCache(13, 128);
            int id = 999;
            string first = StringBuilder.BuildCachedString($"item:{id}", cache);
            string second = StringBuilder.BuildCachedString($"item:{id}", cache);

            Assert.Equal("item:999", first);
            Assert.Same(first, second);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public void BuildStringProducesExpectedResult()
        {
            using var testContext = TestHelper.PrepareTestContext();

            string name = "World";
            int count = 3;
            string result = StringBuilder.BuildString($"Hello {name}, you have {count} messages");

            Assert.Equal("Hello World, you have 3 messages", result);
            Assert.False(TestHelper.HasAnyLogError());
        }

        // ----- Regression tests -----

        [Fact]
        public void PooledBuilderIsNotRetainedAfterBuildingAHugeString()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var slot = typeof(StringBuilderExtensions).GetField("threadStaticBuilder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(slot);

            string huge = new string('x', 100_000);
            string result = StringBuilder.BuildString($"<{huge}>");
            Assert.Equal(100_002, result.Length);

            var retained = (StringBuilder)slot.GetValue(null);
            Assert.True(retained == null || retained.Capacity < 100_000, "A huge pooled StringBuilder is kept alive by the thread-static slot.");

            // A small build afterwards still works and may repopulate the slot.
            Assert.Equal("<a>", StringBuilder.BuildString($"<{"a"}>"));
            Assert.False(TestHelper.HasAnyLogError());
        }

        // ----- Coverage tests -----

        private static void WithCulture(CultureInfo culture, Action action)
        {
            var oldCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = culture;
                action();
            }
            finally
            {
                CultureInfo.CurrentCulture = oldCulture;
            }
        }

        private enum Color { Red, Green }

        private sealed class CustomFormattable : IFormattable
        {
            public string ToString(string format, IFormatProvider formatProvider) => "F:" + format;
            public override string ToString() => "plain";
        }

        private sealed class Plain
        {
            public override string ToString() => "plain";
        }

#if NET6_0_OR_GREATER && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
        // Needs more than the handler's 256 char stack buffer, so TryFormat fails and the IFormattable fallback is used.
        private readonly struct LongSpanFormattable : ISpanFormattable
        {
            public string ToString(string format, IFormatProvider formatProvider) => new string('x', 300);

            public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider provider)
            {
                charsWritten = 0;
                if (destination.Length < 300) return false;
                destination.Slice(0, 300).Fill('x');
                charsWritten = 300;
                return true;
            }
        }
#endif

        [Fact]
        public void HandlerAppendsAllPrimitiveTypesWithCurrentCulture()
        {
            using var testContext = TestHelper.PrepareTestContext();

            WithCulture(CultureInfo.InvariantCulture, () =>
            {
                string result = StringBuilder.BuildString($"{1}|{2L}|{1.5}|{2.5f}|{3.5m}|{true}|{'c'}|{(byte)4}|{(sbyte)-5}|{(short)6}|{(ushort)7}|{8u}|{9ul}");
                Assert.Equal("1|2|1.5|2.5|3.5|True|c|4|-5|6|7|8|9", result);
            });

            WithCulture(new CultureInfo("de-DE"), () =>
            {
                Assert.Equal("1,5|2,5|3,5", StringBuilder.BuildString($"{1.5}|{2.5f}|{3.5m}"));
                Assert.Equal("1,50", StringBuilder.BuildString($"{1.5:F2}"));
            });
        }

        [Fact]
        public void HandlerAppliesFormatAndAlignment()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int value = 255;
            string str = "ab";
            string nullStr = null;
            object nullObj = null;

            Assert.Equal("00FF", StringBuilder.BuildString($"{value:X4}"));
            Assert.Equal("[    FF]", StringBuilder.BuildString($"[{value,6:X2}]"));
            Assert.Equal("[FF    ]", StringBuilder.BuildString($"[{value,-6:X2}]"));
            Assert.Equal("[  ab]", StringBuilder.BuildString($"[{str,4}]"));
            Assert.Equal("[ab  ]", StringBuilder.BuildString($"[{str,-4}]"));
            Assert.Equal("[abcdef]", StringBuilder.BuildString($"[{"abcdef",3}]"));
            Assert.Equal("[ab]", StringBuilder.BuildString($"[{str:X}]"));
            Assert.Equal("[ab]", StringBuilder.BuildString($"[{str,0}]"));
            Assert.Equal("[   ]", StringBuilder.BuildString($"[{nullStr,3}]"));
            Assert.Equal("[  ]", StringBuilder.BuildString($"[{nullObj,-2}]"));
            Assert.Equal("[]", StringBuilder.BuildString($"[{nullObj}]"));
            Assert.Equal("[]", StringBuilder.BuildString($"[{nullObj:X}]"));
            Assert.Equal("[   FF]", StringBuilder.BuildString($"[{(object)value,5:X}]"));
        }

        [Fact]
        public void HandlerAppendsReferenceTypesAndOtherValues()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var other = new StringBuilder("sb");
            char[] chars = { 'c', 'h' };
            int? some = 5;
            int? none = null;
            TextSegment invalidSegment = default;
            ArraySegment<char> defaultArraySegment = default;

            Assert.Equal("sb|ch|5||Green||", StringBuilder.BuildString($"{other}|{chars}|{some}|{none}|{Color.Green}|{invalidSegment}|{defaultArraySegment}"));
            Assert.Equal("plain|F:x|plain|plain", StringBuilder.BuildString($"{new CustomFormattable()}|{new CustomFormattable():x}|{new Plain()}|{new Plain():x}"));
            Assert.Equal("2024-01-02", StringBuilder.BuildString($"{new DateTime(2024, 1, 2):yyyy-MM-dd}"));
            Assert.Equal("[ ch]", StringBuilder.BuildString($"[{chars,3}]"));
        }

#if NET6_0_OR_GREATER && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
        [Fact]
        public void HandlerFallsBackIfSpanFormattableExceedsStackBuffer()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(new string('x', 300), StringBuilder.BuildString($"{new LongSpanFormattable()}"));
        }
#endif

#if NET && !CORE_NETSTANDARD2_0
        [Fact]
        public void HandlerAppendsCharSpans()
        {
            using var testContext = TestHelper.PrepareTestContext();

            ReadOnlySpan<char> span = "abc".AsSpan(1);
            Assert.Equal("[bc]", StringBuilder.BuildString($"[{span}]"));
            Assert.Equal("[  bc]", StringBuilder.BuildString($"[{span,4}]"));
            Assert.Equal("[bc  ]", StringBuilder.BuildString($"[{span,-4}]"));
            Assert.Equal("[bc]", StringBuilder.BuildString($"[{span,1}]"));

            var sb = new StringBuilder("<");
            StringBuilderExtensions.Append(sb, $"{span}|{span,3}");
            Assert.Equal("<bc| bc", sb.ToString());
        }
#endif

        [Fact]
        public void AppendExtensionUsesCustomHandlerAndReturnsSameBuilder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder("start:");
            var segment = new ArraySegment<char>(new[] { 'a', 'b', 'c' }, 1, 2);
            int value = 255;
            string str = "s";
            // Called explicitly, because on .NET 6+ sb.Append($"...") binds to the built-in instance method.
            var result = StringBuilderExtensions.Append(sb, $"{segment}|{value:X}|{value,4}|{str,-2}|{str}|{value,3:X}|{value}");

            Assert.Same(sb, result);
            Assert.Equal("start:bc|FF| 255|s |s| FF|255", sb.ToString());
        }

        [Fact]
        public void BuildStringSupportsNestedCalls()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int value = 1;
            string result = StringBuilder.BuildString($"a{StringBuilder.BuildString($"b{value}")}c{StringBuilder.BuildCachedString($"d{value}")}");

            Assert.Equal("ab1cd1", result);
            Assert.Equal("x1", StringBuilder.BuildString($"x{value}"));
        }

        [Fact]
        public void SmallPooledBuilderIsReusedAndCleared()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var slot = typeof(StringBuilderExtensions).GetField("threadStaticBuilder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            int value = 7;
            Assert.Equal("v7", StringBuilder.BuildString($"v{value}"));
            var retained = (StringBuilder)slot.GetValue(null);
            Assert.NotNull(retained);
            Assert.Equal(0, retained.Length);

            Assert.Equal("w7", StringBuilder.BuildCachedString($"w{value}"));
            Assert.Same(retained, slot.GetValue(null));
        }

#if NET5_0_OR_GREATER && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
        [Fact]
        public void TryAsSpanReturnsContiguousContent()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True(new StringBuilder().TryAsSpan(out var empty));
            Assert.True(empty.IsEmpty);

            Assert.True(new StringBuilder("abc").TryAsSpan(out var span));
            Assert.Equal("abc", span.ToString());

            var multiChunk = new StringBuilder(4).Append("abcd").Append(new string('x', 100));
            Assert.False(multiChunk.TryAsSpan(out var none));
            Assert.True(none.IsEmpty);
        }
#endif
    }
}

using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Text;
using Xunit;
using static FeatureLoom.Serialization.JsonDeserializerCoverageHelpers;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Coverage tests for value parsing: strings and escapes, literals, date/time slow paths,
    /// skipping and whitespace handling, incl. values that span buffer windows.
    /// </summary>
    public class JsonDeserializerCoverageParsingTests
    {
        public class Holder
        {
            public int A;
            public string S;
        }

        private static string Repeat(string s, int count)
        {
            var sb = new StringBuilder(s.Length * count);
            for (int i = 0; i < count; i++) sb.Append(s);
            return sb.ToString();
        }

        [Theory]
        [InlineData("\"\\/\\b\\f\\n\\r\\t\\\"\\\\\"", "/\b\f\n\r\t\"\\")]
        [InlineData("\"\\u00e9\\u20AC\"", "\u00e9\u20ac")]
        [InlineData("\"\\ud83d\\ude00\"", "\ud83d\ude00")]
        [InlineData("\"caf\u00e9 \u20ac \ud83d\ude00\"", "caf\u00e9 \u20ac \ud83d\ude00")]
        [InlineData("\"\"", "")]
        [InlineData("  \"x\"", "x")]
        public void String_EscapesAndUnicode(string json, string expected)
        {
            var withCache = Create();
            Assert.True(withCache.TryDeserialize(json, out string value));
            Assert.Equal(expected, value);

            var withoutCache = Create(configure: s => s.useStringCache = false);
            Assert.True(withoutCache.TryDeserialize(json, out string value2));
            Assert.Equal(expected, value2);
        }

        [Theory]
        [InlineData("\"abc")]
        [InlineData("\"abc\\")]
        [InlineData("\"abc\\\"")]
        [InlineData("abc\"")]
        [InlineData("\"")]
        public void String_Unterminated_Fails(string json)
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize(json, out string _));
            Assert.False(deserializer.TryDeserialize(Utf8Stream(json), out string _));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(4096)]
        public void String_LongerThanBuffer_WithEscapesAcrossChunks(int chunkSize)
        {
            // > 16KB so the value cannot be buffered at once, escapes are spread so that some end up on window borders
            string raw = Repeat("abc\\n\\\"x\\u00e9", 3000) + Repeat("z", 20000);
            string expected = Repeat("abc\n\"x\u00e9", 3000) + Repeat("z", 20000);
            string json = "{\"S\":\"" + raw + "\",\"A\":5}";

            var deserializer = Create(configure: s => s.initialBufferSize = 16 * 1024);
            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, chunkSize), out Holder holder));
            Assert.Equal(expected, holder.S);
            Assert.Equal(5, holder.A);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        [InlineData(1000)]
        public void SkippedUnknownFields_LongValuesAcrossChunks(int chunkSize)
        {
            string longPlain = Repeat("p", 20000);
            string longEscaped = Repeat("e\\\"\\\\", 6000);
            string json = "{\"u1\":\"" + longPlain + "\",\"u2\":\"" + longEscaped + "\",\"u3\":[true,false,null,1.5e3,{\"k\":\"v\"}]," +
                "\"u4\":" + Repeat(" ", 20000) + "true,\"A\":42,\"S\":\"end\"}";

            var deserializer = Create(configure: s => s.initialBufferSize = 16 * 1024);
            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, chunkSize), out Holder holder));
            Assert.Equal(42, holder.A);
            Assert.Equal("end", holder.S);
        }

        [Fact]
        public void Whitespace_LongerThanBuffer_IsSkipped()
        {
            string json = Repeat(" \t\r\n", 10000) + "123" + Repeat("\n", 20000);
            var deserializer = Create(configure: s => s.initialBufferSize = 16 * 1024);
            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, 7), out int value));
            Assert.Equal(123, value);
            Assert.False(deserializer.IsAnyDataLeft());
        }

        [Theory]
        [InlineData("true", true)]
        [InlineData("false", false)]
        [InlineData("  true", true)]
        [InlineData("false ", false)]
        [InlineData("[true]", true)]
        [InlineData("[false]", false)]
        public void Bool_FastAndFallbackPaths(string json, bool expected)
        {
            var deserializer = Create();
            if (json.StartsWith("["))
            {
                Assert.True(deserializer.TryDeserialize(json, out bool[] arr));
                Assert.Equal(expected, arr[0]);
                Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, 1), out bool[] arr2));
                Assert.Equal(expected, arr2[0]);
            }
            else
            {
                Assert.True(deserializer.TryDeserialize(json, out bool value));
                Assert.Equal(expected, value);
                Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, 1), out bool value2));
                Assert.Equal(expected, value2);
                Assert.True(deserializer.TryDeserialize(json, out object boxed));
                Assert.Equal(expected, boxed);
            }
        }

        [Theory]
        [InlineData("tru")]
        [InlineData("trux")]
        [InlineData("truex")]
        [InlineData("t")]
        [InlineData("fals")]
        [InlineData("falsy")]
        [InlineData("falsex")]
        [InlineData("fxlse")]
        [InlineData("txue")]
        [InlineData("x")]
        [InlineData("\"true\"")]
        public void Bool_Invalid_Fails(string json)
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize(json, out bool _), json);
            Assert.False(deserializer.TryDeserialize(new ChunkedStream(json, 1), out bool _), json);
        }

        [Theory]
        [InlineData("nul")]
        [InlineData("nulx")]
        [InlineData("nullx")]
        [InlineData("nxll")]
        [InlineData("nuxl")]
        [InlineData("n")]
        public void Null_Invalid_Fails(string json)
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize(json, out object _), json);
            Assert.False(deserializer.TryDeserialize(new ChunkedStream(json, 1), out string _), json);
        }

        [Fact]
        public void Null_ForVariousTargets()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(new ChunkedStream("null", 1), out object o));
            Assert.Null(o);
            Assert.True(deserializer.TryDeserialize("null", out Holder h));
            Assert.Null(h);
            Assert.True(deserializer.TryDeserialize(" null ", out string s));
            Assert.Null(s);
            Assert.True(deserializer.TryDeserialize("[null,\"a\"]", out string[] arr));
            Assert.Equal(new string[] { null, "a" }, arr);
        }

        [Theory]
        [InlineData("\"x\"", 'x')]
        [InlineData("\"\\u00e9\"", '\u00e9')]
        [InlineData("\"\\n\"", '\n')]
        public void Char_Values(string json, char expected)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out char c));
            Assert.Equal(expected, c);
            Assert.True(deserializer.TryDeserialize(json, out char? nc));
            Assert.Equal(expected, nc);
        }

        [Fact]
        public void Char_EmptyAndNull()
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize("\"\"", out char _));
            Assert.True(deserializer.TryDeserialize("\"\"", out char? empty));
            Assert.Null(empty);
            Assert.True(deserializer.TryDeserialize("null", out char? nul));
            Assert.Null(nul);
        }

        [Fact]
        public void DateTypes_EmptyStringIsDefault_NonStrict()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("\"\"", out DateTime dt)); Assert.Equal(default, dt);
            Assert.True(deserializer.TryDeserialize("\"\"", out DateTimeOffset dto)); Assert.Equal(default, dto);
            Assert.True(deserializer.TryDeserialize("\"\"", out TimeSpan ts)); Assert.Equal(default, ts);
            Assert.True(deserializer.TryDeserialize("\"\"", out DateTime? ndt)); Assert.Null(ndt);
            Assert.True(deserializer.TryDeserialize("\"\"", out DateTimeOffset? ndto)); Assert.Null(ndto);
            Assert.True(deserializer.TryDeserialize("\"\"", out TimeSpan? nts)); Assert.Null(nts);
            Assert.True(deserializer.TryDeserialize("null", out Guid? ng)); Assert.Null(ng);

            TestHelper.PrepareTestContext();
            var strict = Create(strict: true);
            Assert.False(strict.TryDeserialize("\"\"", out DateTime _));
            Assert.False(strict.TryDeserialize("\"\"", out DateTimeOffset _));
            Assert.False(strict.TryDeserialize("\"\"", out TimeSpan _));
        }

        [Fact]
        public void DateTime_NonIsoFormats_UseFrameworkParser()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("\"12/31/2020 10:00:00\"", out DateTime dt));
            Assert.Equal(new DateTime(2020, 12, 31, 10, 0, 0), dt);
            Assert.True(deserializer.TryDeserialize("\"2020-01-02T03:04:05.123+0100\"", out DateTime dtOffsetNoColon));
            Assert.Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, 123, TimeSpan.FromHours(1)).UtcDateTime, dtOffsetNoColon.ToUniversalTime());
            Assert.True(deserializer.TryDeserialize("\"12/31/2020 10:00:00 +02:00\"", out DateTimeOffset dto));
            Assert.Equal(new DateTimeOffset(2020, 12, 31, 10, 0, 0, TimeSpan.FromHours(2)), dto);
            Assert.Equal(TimeSpan.FromHours(2), dto.Offset);
            Assert.True(deserializer.TryDeserialize("\"{01234567-89ab-cdef-0123-456789abcdef}\"", out Guid g));
            Assert.Equal(new Guid("01234567-89ab-cdef-0123-456789abcdef"), g);
            Assert.True(deserializer.TryDeserialize("\"-1:02:03\"", out TimeSpan negative));
            Assert.Equal(-new TimeSpan(1, 2, 3), negative);
            Assert.True(deserializer.TryDeserialize("\"1.02:03:04.12345678\"".Replace("12345678", "1234567"), out TimeSpan withDays));
            Assert.Equal(new TimeSpan(1, 2, 3, 4) + TimeSpan.FromTicks(1234567), withDays);
        }

        [Fact]
        public void DateTimeOffset_WithoutDesignator_UsesLocalOffset()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("\"2020-06-15T12:30:00\"", out DateTimeOffset dto));
            var local = new DateTime(2020, 6, 15, 12, 30, 0, DateTimeKind.Unspecified);
            Assert.Equal(local, dto.DateTime);
            Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(local), dto.Offset);
            Assert.True(deserializer.TryDeserialize("\"2020-06-15T12:30:00Z\"", out DateTimeOffset utc));
            Assert.Equal(TimeSpan.Zero, utc.Offset);
            Assert.True(deserializer.TryDeserialize("\"2020-06-15T12:30:00-03:30\"", out DateTimeOffset withOffset));
            Assert.Equal(new TimeSpan(-3, -30, 0), withOffset.Offset);
        }

        [Theory]
        [InlineData("\"5\"", 5, 0, 0, 0)]
        [InlineData("\"10:20\"", 0, 10, 20, 0)]
        [InlineData("\"3.04:05:06\"", 3, 4, 5, 6)]
        public void TimeSpan_InvariantLayouts(string json, int d, int h, int m, int s)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out TimeSpan ts));
            Assert.Equal(new TimeSpan(d, h, m, s), ts);
        }

        [Theory]
        [InlineData("\"1x\"")]
        [InlineData("\"25:00:00:00:00\"")]
        [InlineData("\"not a time\"")]
        public void TimeSpan_Invalid_Fails(string json)
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize(json, out TimeSpan _));
        }

        [Fact]
        public void DateAndGuid_Invalid_Fails()
        {
            TestHelper.PrepareTestContext();
            Assert.False(Create().TryDeserialize("\"not a date\"", out DateTime _));
            Assert.False(Create().TryDeserialize("\"not a date\"", out DateTimeOffset _));
            Assert.False(Create().TryDeserialize("\"not a guid\"", out Guid _));
            Assert.False(Create().TryDeserialize("5", out DateTime _));
        }

        [Fact]
        public void DateTypes_SurroundedByMuchWhitespace_UseCopyFallback()
        {
            // The framework parsers ignore surrounding whitespace. A value larger than the decoding
            // builder's first chunk exercises the copy fallback of the slow paths.
            string pad = Repeat(" ", 20000);
            Assert.True(Create().TryDeserialize("\"" + pad + "2020-01-02T03:04:05" + pad + "\"", out DateTime dt));
            Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5), dt);
            Assert.True(Create().TryDeserialize("\"" + pad + "2020-01-02T03:04:05+02:00" + pad + "\"", out DateTimeOffset dto));
            Assert.Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)), dto);
            Assert.True(Create().TryDeserialize("\"" + pad + "01:02:03" + pad + "\"", out TimeSpan ts));
            Assert.Equal(new TimeSpan(1, 2, 3), ts);
            Assert.True(Create().TryDeserialize("\"" + pad + "01234567-89ab-cdef-0123-456789abcdef" + pad + "\"", out Guid g));
            Assert.Equal(new Guid("01234567-89ab-cdef-0123-456789abcdef"), g);
        }

#if NET6_0_OR_GREATER && !CORE_NETSTANDARD2_0
        [Fact]
        public void DateOnlyAndTimeOnly_EmptyNullAndInvalid()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("\"\"", out DateOnly emptyD));
            Assert.Equal(default, emptyD);
            Assert.True(deserializer.TryDeserialize("\"\"", out TimeOnly emptyT));
            Assert.Equal(default, emptyT);
            Assert.True(deserializer.TryDeserialize("\"\"", out DateOnly? nd));
            Assert.Null(nd);
            Assert.True(deserializer.TryDeserialize("null", out TimeOnly? nt));
            Assert.Null(nt);

            TestHelper.PrepareTestContext();
            Assert.False(Create().TryDeserialize("\"no date\"", out DateOnly _));
            Assert.False(Create().TryDeserialize("\"no time\"", out TimeOnly _));
            Assert.False(Create(strict: true).TryDeserialize("\"\"", out DateOnly _));
        }

        // The non-ISO fallback passes DateTimeStyles.RoundtripKind to DateOnly/TimeOnly.Parse, which only accept
        // whitespace styles and therefore throw for every value that misses the ISO fast path.
        [Fact(Skip = "Open bug C60: DateOnly/TimeOnly non-ISO fallback always fails (RoundtripKind not supported)")]
        public void DateOnlyAndTimeOnly_NonIsoFallbackParses()
        {
            TestHelper.PrepareTestContext();
            Assert.True(Create().TryDeserialize("\"12/31/2020\"", out DateOnly d));
            Assert.Equal(new DateOnly(2020, 12, 31), d);
            Assert.True(Create().TryDeserialize("\"10:20:30 PM\"", out TimeOnly t));
            Assert.Equal(new TimeOnly(22, 20, 30), t);
            string pad = Repeat(" ", 20000);
            Assert.True(Create().TryDeserialize("\"" + pad + "2020-01-02" + pad + "\"", out DateOnly pd));
            Assert.Equal(new DateOnly(2020, 1, 2), pd);
            Assert.True(Create().TryDeserialize("\"" + pad + "03:04:05" + pad + "\"", out TimeOnly pt));
            Assert.Equal(new TimeOnly(3, 4, 5), pt);
        }
#endif

        [Fact]
        public void JsonFragment_NullableAndPlain()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("{\"a\":[1,2]}", out JsonFragment? fragment));
            Assert.True(fragment.HasValue);
            Assert.Equal("{\"a\":[1,2]}", fragment.Value.JsonString);
            Assert.True(deserializer.TryDeserialize("null", out JsonFragment? nullFragment));
            Assert.Null(nullFragment);
        }

        [Fact]
        public void UnknownValue_WithLeadingWhitespace_AndInvalidStart()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("{\"a\":   \"x\",\"b\": \n[1, \"y\"],\"c\":\ttrue}", out Dictionary<string, object> dict));
            Assert.Equal("x", dict["a"]);
            Assert.Equal(new object[] { 1, "y" }, (object[])dict["b"]);
            Assert.Equal(true, dict["c"]);

            TestHelper.PrepareTestContext();
            Assert.False(deserializer.TryDeserialize("{\"a\": #}", out Dictionary<string, object> _));
            Assert.False(deserializer.TryDeserialize("{\"a\": ]}", out object _));
        }

        [Fact]
        public void ByteArray_InvalidStart_Fails()
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize("true", out byte[] _));
            Assert.True(deserializer.TryDeserialize("\"AQID\"", out byte[] base64));
            Assert.Equal(new byte[] { 1, 2, 3 }, base64);
            Assert.True(deserializer.TryDeserialize("[1,2,3]", out byte[] numbers));
            Assert.Equal(new byte[] { 1, 2, 3 }, numbers);
        }

        // ---- open bugs (C57-C59) ----

        [Fact(Skip = "Open bug C59: StringBuilder not cleared after a failed date/time parse")]
        public void FailedDateParse_DoesNotContaminateLaterReads()
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create();
            Assert.False(deserializer.TryDeserialize("\"not a date\"", out DateTime _));
            Assert.True(deserializer.TryDeserialize("\"x\"", out char c));
            Assert.Equal('x', c);
            Assert.True(deserializer.TryDeserialize("\"2020-01-02 03:04:05.5 +1\"", out DateTime dt));
            Assert.Equal(2020, dt.Year);
        }

        [Fact(Skip = "Open bug C58: strict mode accepts missing and trailing commas")]
        public void Strict_RejectsMissingAndTrailingCommas()
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create(strict: true);
            Assert.False(deserializer.TryDeserialize("{\"A\":1 \"S\":\"x\"}", out Holder _));
            Assert.False(deserializer.TryDeserialize("{\"A\":1,}", out Holder _));
            Assert.False(deserializer.TryDeserialize("[1,2,]", out List<int> _));
            Assert.False(deserializer.TryDeserialize("{\"x\":{\"a\":1 \"b\":2},\"A\":1}", out Holder _));
        }

        [Fact(Skip = "Open bug C57: invalid escape sequences and raw control characters are accepted (also in strict mode)")]
        public void Strict_RejectsInvalidEscapesAndControlCharacters()
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create(strict: true);
            Assert.False(deserializer.TryDeserialize("\"a\\xb\"", out string _));
            Assert.False(deserializer.TryDeserialize("\"a\\u00\"", out string _));
            Assert.False(deserializer.TryDeserialize("\"a\nb\"", out string _));
        }
    }
}

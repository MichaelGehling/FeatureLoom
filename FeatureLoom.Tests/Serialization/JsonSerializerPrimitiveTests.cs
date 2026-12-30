using FeatureLoom.Collections;
using FeatureLoom.Serialization;
using System;
using System.Globalization;
using Xunit;

namespace FeatureLoom.Serialization
{
    public class JsonSerializerPrimitiveTests
    {
        private static void AssertSerialized<T>(T value, string expected)
        {
            var serializer = new JsonSerializer();
            string json = serializer.Serialize(value);
            Assert.Equal(expected, json);
        }

        private static void AssertSerialized<T>(T value, string expected, JsonSerializer.Settings settings)
        {
            var serializer = new JsonSerializer(settings);
            string json = serializer.Serialize(value);
            Assert.Equal(expected, json);
        }

        private static string FormatExpectedDateTime(DateTime value)
        {
            if (value == default) return "\"0001-01-01T00:00:00\"";

            string text = value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            int fractionalTicks = (int)(value.Ticks % TimeSpan.TicksPerSecond);
            if (fractionalTicks > 0)
            {
                text += "." + fractionalTicks.ToString("D7", CultureInfo.InvariantCulture);
            }

            if (value.Kind == DateTimeKind.Utc)
            {
                text += "Z";
            }
            else if (value.Kind == DateTimeKind.Local)
            {
                TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(value);
                int hours = (int)Math.Abs(offset.TotalHours);
                int minutes = Math.Abs(offset.Minutes);
                string sign = offset.Ticks < 0 ? "-" : "+";
                text += $"{sign}{hours:00}:{minutes:00}";
            }

            return $"\"{text}\"";
        }

        private static string FormatExpectedDateTimeOffset(DateTimeOffset value)
        {
            if (value == default) return "\"0001-01-01T00:00:00+00:00\"";

            string text = value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            int fractionalTicks = (int)(value.Ticks % TimeSpan.TicksPerSecond);
            if (fractionalTicks > 0)
            {
                text += "." + fractionalTicks.ToString("D7", CultureInfo.InvariantCulture);
            }

            TimeSpan offset = value.Offset;
            string sign = offset.Ticks < 0 ? "-" : "+";
            text += $"{sign}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00}";

            return $"\"{text}\"";
        }

        [Fact]
        public void Serialize_NullReference_ReturnsNullLiteral()
        {
            string value = null;
            AssertSerialized(value, "null");
        }

        [Theory]
        [InlineData(true, "true")]
        [InlineData(false, "false")]
        public void Serialize_Bool(bool value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(true, "true")]
        [InlineData(false, "false")]
        public void Serialize_NullableBool(bool? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData((sbyte)-128, "-128")]
        [InlineData((sbyte)127, "127")]
        public void Serialize_Sbyte(sbyte value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData((sbyte)-128, "-128")]
        [InlineData((sbyte)127, "127")]
        public void Serialize_NullableSbyte(sbyte? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData((byte)0, "0")]
        [InlineData((byte)255, "255")]
        public void Serialize_Byte(byte value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData((byte)0, "0")]
        [InlineData((byte)255, "255")]
        public void Serialize_NullableByte(byte? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData((short)-32768, "-32768")]
        [InlineData((short)32767, "32767")]
        public void Serialize_Short(short value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData((short)-32768, "-32768")]
        [InlineData((short)32767, "32767")]
        public void Serialize_NullableShort(short? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData((ushort)0, "0")]
        [InlineData((ushort)65535, "65535")]
        public void Serialize_Ushort(ushort value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData((ushort)0, "0")]
        [InlineData((ushort)65535, "65535")]
        public void Serialize_NullableUshort(ushort? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(int.MinValue, "-2147483648")]
        [InlineData(int.MaxValue, "2147483647")]
        public void Serialize_Int(int value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(int.MinValue, "-2147483648")]
        [InlineData(int.MaxValue, "2147483647")]
        public void Serialize_NullableInt(int? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(uint.MinValue, "0")]
        [InlineData(uint.MaxValue, "4294967295")]
        public void Serialize_Uint(uint value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(uint.MinValue, "0")]
        [InlineData(uint.MaxValue, "4294967295")]
        public void Serialize_NullableUint(uint? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(long.MinValue, "-9223372036854775808")]
        [InlineData(long.MaxValue, "9223372036854775807")]
        public void Serialize_Long(long value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(long.MinValue, "-9223372036854775808")]
        [InlineData(long.MaxValue, "9223372036854775807")]
        public void Serialize_NullableLong(long? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(ulong.MinValue, "0")]
        [InlineData(ulong.MaxValue, "18446744073709551615")]
        public void Serialize_Ulong(ulong value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(ulong.MinValue, "0")]
        [InlineData(ulong.MaxValue, "18446744073709551615")]
        public void Serialize_NullableUlong(ulong? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(0f, "0")]
        [InlineData(1.5f, "1.5")]
        [InlineData(0.1f, "0.1")]
        [InlineData(123.456f, "123.456")]
        [InlineData(1f / 3f, "0.33333334")]
        [InlineData(16777216f, "16777216")]
        [InlineData(1e20f, "1E+20")]
        [InlineData(-2.5e-7f, "-2.5E-07")]
        public void Serialize_Float(float value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_Float_RoundTripsExactly()
        {
            // Floats used to be written with at most 7 significant digits, so most values did not
            // round-trip and float.MaxValue was written as 3.402824E+38, which reads back as Infinity.
            var serializer = new JsonSerializer();
            var deserializer = new JsonDeserializer();
            var random = new Random(12345);
            var buffer = new byte[4];

            void AssertRoundTrip(float value)
            {
                string json = serializer.Serialize(value);
                Assert.True(deserializer.TryDeserialize(json, out float read), json);
                Assert.Equal(value, read);
                Assert.True(float.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed), json);
                Assert.Equal(value, parsed);
            }

            foreach (float value in new[]
            {
                1f/3f, 3.33f, 0.1f, 1e-7f, 1e20f, 16777217f, 12345.678f,
                float.Epsilon, float.MaxValue, float.MinValue, -1f, 1f, 1.17549435E-38f
            })
            {
                AssertRoundTrip(value);
            }

            for (int i = 0; i < 10000; i++)
            {
                random.NextBytes(buffer);
                float value = BitConverter.ToSingle(buffer, 0);
                if (float.IsNaN(value) || float.IsInfinity(value)) continue;
                AssertRoundTrip(value);
            }

            for (int i = 0; i < 10000; i++)
            {
                float value = (float)((random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-5, 8)));
                AssertRoundTrip(value);
            }
        }

        [Theory]
        [InlineData(float.NaN, "\"NaN\"")]
        [InlineData(float.PositiveInfinity, "\"Infinity\"")]
        [InlineData(float.NegativeInfinity, "\"-Infinity\"")]
        public void Serialize_Float_SpecialCases(float value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(0f, "0")]
        [InlineData(1.5f, "1.5")]
        public void Serialize_NullableFloat(float? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(float.NaN, "\"NaN\"")]
        [InlineData(float.PositiveInfinity, "\"Infinity\"")]
        [InlineData(float.NegativeInfinity, "\"-Infinity\"")]
        public void Serialize_NullableFloat_SpecialCases(float? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(0d, "0")]
        [InlineData(1.5d, "1.5")]
        [InlineData(1.012345678901234d, "1.012345678901234")]
        [InlineData(0.1d, "0.1")]
        [InlineData(0.01234d, "0.01234")]
        [InlineData(0.0001d, "0.0001")]
        [InlineData(0.00012d, "0.00012")]
        [InlineData(0.00001d, "1E-05")]
        [InlineData(-0.00015890432405285535d, "-0.00015890432405285535")]
        [InlineData(0.100001d, "0.100001")]
        [InlineData(1234567890123456d, "1234567890123456")]
        [InlineData(999999999999999d, "999999999999999")]
        public void Serialize_Double(double value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(1e20d, "1E+20")]
        [InlineData(1e-6d, "1E-06")]
        [InlineData(1.5e-5d, "1.5E-05")]
        [InlineData(5e-5d, "5E-05")]
        [InlineData(9.9e-5d, "9.9E-05")]
        [InlineData(-5e-5d, "-5E-05")]
        [InlineData(1e15d, "1E+15")]
        [InlineData(1.23e15d, "1.23E+15")]
        public void Serialize_Double_ExponentNotation(double value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(double.NaN, "\"NaN\"")]
        [InlineData(double.PositiveInfinity, "\"Infinity\"")]
        [InlineData(double.NegativeInfinity, "\"-Infinity\"")]
        public void Serialize_Double_SpecialCases(double value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_Double_RoundTripsExactly()
        {
            var serializer = new JsonSerializer();
            var random = new Random(12345);
            var buffer = new byte[8];

            void AssertRoundTrip(double value)
            {
                string json = serializer.Serialize(value);
                Assert.True(double.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed), json);
                Assert.Equal(value, parsed);
            }

            foreach (double value in new[]
            {
                1d/3d, 3.33d, 0.1d, 1e-7d, 1e21d, 12345678.9d, 1234567890123456d,
                double.Epsilon, double.MaxValue, double.MinValue, -1d, 1d
            })
            {
                AssertRoundTrip(value);
            }

            for (int i = 0; i < 10000; i++)
            {
                random.NextBytes(buffer);
                double value = BitConverter.ToDouble(buffer, 0);
                if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                AssertRoundTrip(value);
            }

            // Values within the range that is written in fixed point notation.
            for (int i = 0; i < 10000; i++)
            {
                double value = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-5, 14));
                AssertRoundTrip(value);
                AssertRoundTrip(Math.Round(value, random.Next(0, 10)));
            }
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(0d, "0")]
        [InlineData(1.5d, "1.5")]
        public void Serialize_NullableDouble(double? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(double.NaN, "\"NaN\"")]
        [InlineData(double.PositiveInfinity, "\"Infinity\"")]
        [InlineData(double.NegativeInfinity, "\"-Infinity\"")]
        public void Serialize_NullableDouble_SpecialCases(double? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(0.0, "0")]
        [InlineData(1.25, "1.25")]
        public void Serialize_Decimal_AsDouble(decimal value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData("0", "0")]
        [InlineData("-1", "-1")]
        [InlineData("1.25", "1.25")]
        [InlineData("12345.6789", "12345.6789")]
        // The scale is part of the value, so trailing zeros are preserved.
        [InlineData("1.250", "1.250")]
        [InlineData("0.00", "0.00")]
        [InlineData("0.0000", "0.0000")]
        // Values below 1 need leading zeros in the fractional part.
        [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
        [InlineData("-0.5", "-0.5")]
        // Full 96-bit mantissa, which cannot be represented exactly as a double.
        [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
        [InlineData("-79228162514264337593543950335", "-79228162514264337593543950335")]
        public void Serialize_Decimal_ExactPrecision(string valueText, string expected)
        {
            decimal value = decimal.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_Decimal_NegativeZero_WritesUnsignedZero()
        {
            // A zero mantissa carries no sign, matching decimal.ToString().
            AssertSerialized(decimal.Negate(0m), "0");
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(0.0, "0")]
        [InlineData(1.25, "1.25")]
        public void Serialize_NullableDecimal_AsDouble(double? value, string expected)
        {
            decimal? decimalValue = (decimal?)value;
            AssertSerialized(decimalValue, expected);
        }

        [Theory]
        [InlineData('A', "\"A\"")]
        [InlineData('\n', "\"\\n\"")]
        [InlineData('\u0001', "\"\\u0001\"")]
        public void Serialize_Char(char value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData('A', "\"A\"")]
        [InlineData('\n', "\"\\n\"")]
        [InlineData('\u0001', "\"\\u0001\"")]
        public void Serialize_NullableChar(char? value, string expected)
        {
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_String_EscapesSpecialCharacters()
        {
            var value = "Line1\nLine2\t\"quote\"\\backslash";
            const string expected = "\"Line1\\nLine2\\t\\\"quote\\\"\\\\backslash\"";

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_String_EscapesControlCharacters()
        {
            var value = "Start\u0001End";
            const string expected = "\"Start\\u0001End\"";

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_Guid()
        {
            var value = Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF");
            const string expected = "\"6f9619ff-8b86-d011-b42d-00c04fc964ff\"";

            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF", "\"6f9619ff-8b86-d011-b42d-00c04fc964ff\"")]
        public void Serialize_NullableGuid(string valueText, string expected)
        {
            Guid? value = valueText == null ? null : Guid.Parse(valueText);
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData("0001-01-01T00:00:00", "\"0001-01-01T00:00:00\"")]
        [InlineData("2024-01-02T03:04:05Z", "\"2024-01-02T03:04:05Z\"")]
        public void Serialize_DateTime(string valueText, string expected)
        {
            var value = DateTime.Parse(valueText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_DateTime_Utc_WithFractionalSeconds()
        {
            var value = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
            string expected = FormatExpectedDateTime(value);

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_DateTime_Unspecified_NoOffset()
        {
            var value = DateTime.SpecifyKind(new DateTime(2024, 1, 2, 3, 4, 5), DateTimeKind.Unspecified);
            string expected = FormatExpectedDateTime(value);

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_DateTime_Local_WithOffset()
        {
            var value = DateTime.SpecifyKind(new DateTime(2024, 1, 2, 3, 4, 5), DateTimeKind.Local);
            string expected = FormatExpectedDateTime(value);

            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData("2024-01-02T03:04:05Z", "\"2024-01-02T03:04:05Z\"")]
        public void Serialize_NullableDateTime(string valueText, string expected)
        {
            DateTime? value = valueText == null ? null : DateTime.Parse(valueText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_NullableDateTime_Local_WithOffset()
        {
            DateTime? value = DateTime.SpecifyKind(new DateTime(2024, 1, 2, 3, 4, 5), DateTimeKind.Local);
            string expected = FormatExpectedDateTime(value.Value);

            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData("0001-01-01T00:00:00+00:00", "\"0001-01-01T00:00:00+00:00\"")]
        [InlineData("2024-01-02T03:04:05+05:30", "\"2024-01-02T03:04:05+05:30\"")]
        public void Serialize_DateTimeOffset(string valueText, string expected)
        {
            var value = DateTimeOffset.Parse(valueText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_DateTimeOffset_WithFractionalSeconds()
        {
            var value = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(-7)).AddTicks(1234567);
            string expected = FormatExpectedDateTimeOffset(value);

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_NullableDateTimeOffset_Null()
        {
            DateTimeOffset? value = null;
            AssertSerialized(value, "null");
        }

        [Fact]
        public void Serialize_NullableDateTimeOffset_WithValue_AsObjectMember()
        {
            DateTimeOffset? memberValue = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)).AddTicks(7654321);
            var value = new NullableDateTimeOffsetContainer { NullableDateTimeOffset = memberValue };
            string expectedValue = FormatExpectedDateTimeOffset(memberValue.Value);
            // A nullable value type is not a deviating type, so no $type/$value envelope is written.
            string expected = $"{{\"NullableDateTimeOffset\":{expectedValue}}}";

            AssertSerialized(value, expected);
        }

        // System.DateOnly/TimeOnly are only recognized by the net8.0+ Core build.
#if !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
        [Theory]
        [InlineData("0001-01-01", "\"0001-01-01\"")]
        [InlineData("2024-01-02", "\"2024-01-02\"")]
        public void Serialize_DateOnly(string valueText, string expected)
        {
            var value = DateOnly.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData("2024-01-02", "\"2024-01-02\"")]
        public void Serialize_NullableDateOnly(string valueText, string expected)
        {
            DateOnly? value = valueText == null ? null : DateOnly.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData("00:00:00", "\"00:00:00\"")]
        [InlineData("03:04:05", "\"03:04:05\"")]
        public void Serialize_TimeOnly(string valueText, string expected)
        {
            var value = TimeOnly.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_TimeOnly_WithFractionalSeconds()
        {
            var value = new TimeOnly(3, 4, 5).Add(TimeSpan.FromTicks(1234567));
            string text = value.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            int fractionalTicks = (int)(value.Ticks % TimeSpan.TicksPerSecond);
            string expected = $"\"{text}.{fractionalTicks:D7}\"";

            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData("03:04:05", "\"03:04:05\"")]
        public void Serialize_NullableTimeOnly(string valueText, string expected)
        {
            TimeOnly? value = valueText == null ? null : TimeOnly.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }
#endif

        [Fact]
        public void Serialize_Uri_UsesOriginalString()
        {
            var value = new Uri("path/%2fresource?x=1", UriKind.Relative);
            AssertSerialized(value, "\"path/%2fresource?x=1\"");
        }

        [Fact]
        public void Serialize_Uri_Null_WritesNullLiteral()
        {
            Uri value = null;
            AssertSerialized(value, "null");
        }

        [Fact]
        public void Serialize_Uri_AsObjectMember()
        {
            var value = new UriContainer { Uri = new Uri("path/%2fresource?x=1", UriKind.Relative) };
            const string expected = "{\"Uri\":\"path/%2fresource?x=1\"}";

            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData("00:00:00", "\"00:00:00\"")]
        [InlineData("01:02:03", "\"01:02:03\"")]
        [InlineData("2.03:04:05", "\"2.03:04:05\"")]
        public void Serialize_TimeSpan(string valueText, string expected)
        {
            var value = TimeSpan.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData("01:02:03", "\"01:02:03\"")]
        public void Serialize_NullableTimeSpan(string valueText, string expected)
        {
            TimeSpan? value = valueText == null ? null : TimeSpan.Parse(valueText, CultureInfo.InvariantCulture);
            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_JsonFragment_Raw()
        {
            var value = new JsonFragment("{\"a\":1}");
            const string expected = "{\"a\":1}";

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_JsonFragment_Invalid_WritesNull()
        {
            var value = new JsonFragment((string)null);
            const string expected = "null";

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_NullableJsonFragment_Null()
        {
            JsonFragment? value = null;
            const string expected = "null";

            AssertSerialized(value, expected);
        }

        [Theory]
        [InlineData(TestEnum.Zero, "0")]
        [InlineData(TestEnum.Two, "2")]
        public void Serialize_Enum_AsNumber(TestEnum value, string expected)
        {
            AssertSerialized(value, expected, new JsonSerializer.Settings { enumAsString = false });
        }

        [Theory]
        [InlineData(TestEnum.Zero, "\"Zero\"")]
        [InlineData(TestEnum.Two, "\"Two\"")]
        public void Serialize_Enum_AsString(TestEnum value, string expected)
        {
            AssertSerialized(value, expected, new JsonSerializer.Settings { enumAsString = true });
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(TestEnum.One, "1")]
        public void Serialize_NullableEnum_AsNumber(TestEnum? value, string expected)
        {
            AssertSerialized(value, expected, new JsonSerializer.Settings { enumAsString = false });
        }

        [Theory]
        [InlineData(null, "null")]
        [InlineData(TestEnum.One, "\"One\"")]
        public void Serialize_NullableEnum_AsString(TestEnum? value, string expected)
        {
            AssertSerialized(value, expected, new JsonSerializer.Settings { enumAsString = true });
        }

        [Flags]
        public enum TestFlags { None = 0, A = 1, B = 2, C = 4 }

        [Fact]
        public void Serialize_EnumWithoutDefinedName_AsString_RoundTrips()
        {
            var settings = new JsonSerializer.Settings { enumAsString = true };
            AssertSerialized(TestFlags.A | TestFlags.C, "\"A, C\"", settings);
            AssertSerialized((TestEnum)42, "\"42\"", settings);

            var deserializer = new JsonDeserializer();
            Assert.True(deserializer.TryDeserialize("\"A, C\"", out TestFlags flags));
            Assert.Equal(TestFlags.A | TestFlags.C, flags);
            Assert.True(deserializer.TryDeserialize("\"42\"", out TestEnum undefined));
            Assert.Equal((TestEnum)42, undefined);
        }

        [Fact]
        public void Serialize_String_UnicodeAndSurrogates()
        {
            var value = "Emoji 😀 and e\u0301";
            const string expected = "\"Emoji 😀 and e\u0301\"";

            AssertSerialized(value, expected);
        }

        [Fact]
        public void Serialize_String_LoneSurrogate_IsEscapedLosslessly()
        {
            // A lone surrogate cannot be encoded as UTF-8. It used to throw, while the same surrogate
            // as char value was written as escape; now strings escape it as well and round-trip.
            // The cases are built in code, because attribute arguments (InlineData) are stored as
            // UTF-8 in metadata, which silently replaces lone surrogates by U+FFFD.
            var cases = new (string value, string expected)[]
            {
                ("\uD800", "\"\\uD800\""),
                ("\uDC00", "\"\\uDC00\""),
                ("a\uD83Db", "\"a\\uD83Db\""),
                ("\uDE00\uD83D", "\"\\uDE00\\uD83D\""),
                ("x\uD83D", "\"x\\uD83D\""),
                ("\uD83D\uD83D\uDE00\"", "\"\\uD83D\uD83D\uDE00\\\"\""),
                ("\u00E4\uDBFF\u00E4", "\"\u00E4\\uDBFF\u00E4\""),
            };
            var serializer = new JsonSerializer();
            foreach (var (value, expected) in cases)
            {
                Assert.Equal(expected, serializer.Serialize(value));

                string longValue = new string('a', 100) + value + "\u00E4" + new string('b', 100);
                string json = serializer.Serialize(longValue);
                Assert.True(new JsonDeserializer().TryDeserialize(json, out string roundTripped));
                Assert.Equal(longValue, roundTripped);

                var dict = new System.Collections.Generic.Dictionary<string, string> { [value] = value };
                json = serializer.Serialize(dict);
                Assert.True(new JsonDeserializer().TryDeserialize(json, out System.Collections.Generic.Dictionary<string, string> dictRoundTripped));
                Assert.Equal(value, dictRoundTripped[value]);
            }

            Assert.Equal("\"\\uD800\"", serializer.Serialize('\uD800'));
            Assert.Equal("\"\\uDFFF\"", serializer.Serialize('\uDFFF'));
            Assert.True(new JsonDeserializer().TryDeserialize(serializer.Serialize('\uDC01'), out char c));
            Assert.Equal('\uDC01', c);
        }

        [Fact]
        public void Serialize_TextSegment()
        {
            var value = new TextSegment("__hello__", 2, 5);
            const string expected = "\"hello\"";

            AssertSerialized(value, expected);
        }

        public enum TestEnum
        {
            Zero = 0,
            One = 1,
            Two = 2
        }

        [Fact]
        public void Serialize_CustomTypeHandler_WriteRawJsonFragment_Null_WritesNullLiteral()
        {
            var settings = new JsonSerializer.Settings();
            settings.ConfigureType<RawJsonFragmentWrapper>(ts => ts.SetCustomTypeWriter(
                prep => prep.PrepareValueWriter<RawJsonFragmentWrapper>((write, value) => write.WriteRawJson(value.RawJson))));

            var serializer = new JsonSerializer(settings);
            var value = new RawJsonFragmentWrapper { RawJson = null };
    
            string json = serializer.Serialize(value);

            Assert.Equal("null", json);
        }

        [Fact]
        public void Serialize_CustomTypeHandler_WriteRawJsonFragment_DoesNotEscapeOrQuote()
        {
            var settings = new JsonSerializer.Settings();
            settings.ConfigureType<RawJsonFragmentWrapper>(ts => ts.SetCustomTypeWriter(
                prep => prep.PrepareValueWriter<RawJsonFragmentWrapper>((write, value) => write.WriteRawJson(value.RawJson))));

            var serializer = new JsonSerializer(settings);
            var value = new RawJsonFragmentWrapper { RawJson = "{\"text\":\"line1\\nline2\"}" };

            string json = serializer.Serialize(value);

            Assert.Equal("{\"text\":\"line1\\nline2\"}", json);
        }

        private class RawJsonFragmentWrapper
        {
            public string RawJson;
        }

        private class NullableDateTimeOffsetContainer
        {
            public DateTimeOffset? NullableDateTimeOffset;
        }

        private class UriContainer
        {
            public Uri Uri;
        }
    }
}
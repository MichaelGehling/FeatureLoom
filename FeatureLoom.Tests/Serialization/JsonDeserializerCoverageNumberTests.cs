using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Xunit;
using static FeatureLoom.Serialization.JsonDeserializerCoverageHelpers;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Coverage tests for the number bulk reader (arrays and lists of every supported primitive)
    /// and for integer/floating point parsing edge cases.
    /// </summary>
    public class JsonDeserializerCoverageNumberTests
    {
        private static T[] ReadArray<T>(string json, bool strict = false)
        {
            var deserializer = Create(strict);
            Assert.True(deserializer.TryDeserialize(json, out T[] result), json);
            return result;
        }

        private static List<T> ReadList<T>(string json)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out List<T> result), json);
            return result;
        }

        private static bool Fails<T>(string json, bool strict = false)
        {
            TestHelper.PrepareTestContext();
            var deserializer = Create(strict);
            return !deserializer.TryDeserialize(json, out T _);
        }

        private static string BigArray(int count, Func<int, string> element)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(i % 7 == 0 ? " , " : ",");
                sb.Append(element(i));
            }
            sb.Append(']');
            return sb.ToString();
        }

        [Fact]
        public void SByteArray_CompactGeneralAndInvalid()
        {
            Assert.Equal(new sbyte[] { -128, 0, 127, 5 }, ReadArray<sbyte>("[-128, 0 ,127,5]"));
            // decimals, exponents and quoted numbers leave the compact path and use the general reader
            Assert.Equal(new sbyte[] { 1, 100, 7 }, ReadArray<sbyte>("[1.9,1e2,\"7\"]"));
            Assert.Equal(new List<sbyte> { -1, 2 }, ReadList<sbyte>("[-1,2]"));
            Assert.True(Fails<sbyte[]>("[128]"));
            Assert.True(Fails<sbyte[]>("[-129]"));
            Assert.True(Fails<sbyte[]>("[1,x]"));
        }

        [Fact]
        public void Int16Array_CompactGeneralAndInvalid()
        {
            Assert.Equal(new short[] { short.MinValue, short.MaxValue, 0 }, ReadArray<short>("[-32768,32767,0]"));
            Assert.Equal(new short[] { 12, 300 }, ReadArray<short>("[12.5,3e2]"));
            Assert.Equal(new List<short> { -5, 6 }, ReadList<short>("[-5, 6]"));
            Assert.True(Fails<short[]>("[32768]"));
            Assert.True(Fails<short[]>("[-32769]"));
        }

        [Fact]
        public void UInt16Array_CompactGeneralAndInvalid()
        {
            Assert.Equal(new ushort[] { 0, ushort.MaxValue }, ReadArray<ushort>("[0,65535]"));
            Assert.Equal(new ushort[] { 2, 50 }, ReadArray<ushort>("[\"2\",5e1]"));
            Assert.Equal(new List<ushort> { 1, 2 }, ReadList<ushort>("[1,2]"));
            Assert.True(Fails<ushort[]>("[65536]"));
            Assert.True(Fails<ushort[]>("[-1]"));
        }

        [Fact]
        public void UInt32Array_CompactGeneralAndInvalid()
        {
            Assert.Equal(new uint[] { 0, uint.MaxValue }, ReadArray<uint>("[0,4294967295]"));
            Assert.Equal(new uint[] { 9, 1000 }, ReadArray<uint>("[9.99,1E3]"));
            Assert.Equal(new List<uint> { 3 }, ReadList<uint>("[3]"));
            Assert.True(Fails<uint[]>("[4294967296]"));
            Assert.True(Fails<uint[]>("[-2]"));
        }

        [Fact]
        public void Int64Array_CompactGeneralAndInvalid()
        {
            Assert.Equal(new long[] { long.MinValue, long.MaxValue, -1 }, ReadArray<long>("[-9223372036854775808,9223372036854775807,-1]"));
            // 20 digits (leading zeros) leave the compact path, the general reader still accepts them
            Assert.Equal(new long[] { 42, 1000000 }, ReadArray<long>("[00000000000000000042,1e6]"));
            Assert.Equal(new List<long> { -7, 8 }, ReadList<long>("[-7,8]"));
            Assert.True(Fails<long[]>("[9223372036854775808]"));
            Assert.True(Fails<long[]>("[-9223372036854775809]"));
            Assert.True(Fails<long[]>("[123456789012345678901234]"));
        }

        [Fact]
        public void UInt64Array_CompactGeneralAndInvalid()
        {
            Assert.Equal(new ulong[] { 0, 9999999999999999999 }, ReadArray<ulong>("[0,9999999999999999999]"));
            // 20 digits are always handled by the general path
            Assert.Equal(new ulong[] { ulong.MaxValue, 5 }, ReadArray<ulong>("[18446744073709551615,\"5\"]"));
            Assert.Equal(new List<ulong> { 1, 2 }, ReadList<ulong>("[1,2]"));
            Assert.True(Fails<ulong[]>("[18446744073709551616]"));
            Assert.True(Fails<ulong[]>("[-1]"));
        }

        [Fact]
        public void ByteAndIntLists_UseBulkReader()
        {
            Assert.Equal(new List<byte> { 0, 255 }, ReadList<byte>("[0,255]"));
            Assert.Equal(new List<int> { int.MinValue, int.MaxValue }, ReadList<int>("[-2147483648,2147483647]"));
            Assert.True(Fails<List<byte>>("[256]"));
            Assert.True(Fails<List<int>>("[2147483648]"));
        }

        [Fact]
        public void DoubleArray_CompactShapes()
        {
            double[] result = ReadArray<double>("[1.5, -2.25e2,0.125E+1 ,1e-3,-0,7,3.0e0]");
            Assert.Equal(new double[] { 1.5, -225, 1.25, 0.001, 0, 7, 3 }, result);
            Assert.True(double.IsNegativeInfinity(1 / result[4]), "-0 must keep its sign");
        }

        [Fact]
        public void DoubleArray_GeneralPathShapes()
        {
            double[] result = ReadArray<double>(
                "[\"NaN\",\"Infinity\",\"-Infinity\",9007199254740993,1e300,1e0300,0.12345678901234567890123,1.5e-40]");
            Assert.True(double.IsNaN(result[0]));
            Assert.Equal(double.PositiveInfinity, result[1]);
            Assert.Equal(double.NegativeInfinity, result[2]);
            Assert.Equal(9007199254740993d, result[3]);
            Assert.Equal(1e300, result[4], 1e286);
            Assert.Equal(1e300, result[5], 1e286);
            Assert.Equal(0.12345678901234568, result[6], 15);
            Assert.Equal(1.5e-40, result[7], 1e-54);
        }

        [Fact]
        public void DoubleList_AndFloatContainers()
        {
            Assert.Equal(new List<double> { 0.5, -1 }, ReadList<double>("[0.5,-1]"));
            Assert.Equal(new float[] { 1.5f, -0.25f, 1e10f }, ReadArray<float>("[1.5,-0.25,1e10]"));
            Assert.Equal(new List<float> { 2f, 3.5f }, ReadList<float>("[2,3.5]"));
            float[] special = ReadArray<float>("[\"NaN\",123456789012345678901234567890]");
            Assert.True(float.IsNaN(special[0]));
            Assert.Equal(1.2345679e29f, special[1]);
            Assert.True(Fails<double[]>("[1.5,abc]"));
            Assert.True(Fails<float[]>("[--1]"));
        }

        [Fact]
        public void NumberArrays_NullEmptyAndWhitespace()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("null", out long[] nullArray));
            Assert.Null(nullArray);
            Assert.True(deserializer.TryDeserialize("null", out List<double> nullList));
            Assert.Null(nullList);
            Assert.True(deserializer.TryDeserialize("[ ]", out short[] empty));
            Assert.Empty(empty);
            Assert.True(deserializer.TryDeserialize("[]", out List<uint> emptyList));
            Assert.Empty(emptyList);
            Assert.True(deserializer.TryDeserialize("[\n\t1 ,\r\n 2 ]", out ushort[] spaced));
            Assert.Equal(new ushort[] { 1, 2 }, spaced);
        }

        [Fact]
        public void NumberArrays_InvalidStructure_Fails()
        {
            Assert.True(Fails<int[]>("{}"));
            Assert.True(Fails<long[]>("[1 2]"));
            Assert.True(Fails<double[]>("[1.5;2]"));
            Assert.True(Fails<List<short>>("[1,"));
            Assert.True(Fails<byte[]>("[1"));
            Assert.True(Fails<float[]>("["));
        }

        [Fact]
        public void LargeArrays_GrowScratchOnBulkAndGeneralPath()
        {
            // more than the initial scratch size of 128 elements, all compact
            string compact = BigArray(1000, i => (i - 500).ToString());
            long[] longs = ReadArray<long>(compact);
            Assert.Equal(1000, longs.Length);
            Assert.Equal(-500, longs[0]);
            Assert.Equal(499, longs[999]);

            // every element forces the general path, so growth happens in the per-element loop
            string general = BigArray(300, i => "\"" + i + "\"");
            uint[] uints = ReadArray<uint>(general);
            Assert.Equal(300, uints.Length);
            Assert.Equal(299u, uints[299]);

            // reusing the same reader must not leak elements of the previous (larger) array
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(BigArray(200, i => i.ToString()), out double[] first));
            Assert.True(deserializer.TryDeserialize("[1.5,2.5]", out double[] second));
            Assert.Equal(200, first.Length);
            Assert.Equal(new[] { 1.5, 2.5 }, second);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(7)]
        [InlineData(64)]
        public void NumberArrays_FromChunkedStream_MatchesInMemoryResult(int chunkSize)
        {
            string ints = BigArray(3000, i => ((i * 7919) % 200001 - 100000).ToString());
            string doubles = BigArray(3000, i => (i % 3 == 0 ? "-" : "") + i + "." + (i % 97) + (i % 5 == 0 ? "e-2" : ""));
            string json = "{\"Item1\":" + ints + ",\"Item2\":" + doubles + "}";

            var expected = Create();
            Assert.True(expected.TryDeserialize(json, out ArrayPair reference));

            var deserializer = Create(configure: s => s.initialBufferSize = 16 * 1024);
            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, chunkSize), out ArrayPair actual));
            Assert.Equal(reference.Item1, actual.Item1);
            Assert.Equal(reference.Item2.Length, actual.Item2.Length);
            for (int i = 0; i < reference.Item2.Length; i++)
            {
                // the compact and the general path may differ by 1 ULP (see skipped determinism test)
                Assert.True(Math.Abs(reference.Item2[i] - actual.Item2[i]) <= Math.Abs(reference.Item2[i]) * 1e-15, $"index {i}");
            }
            Assert.Equal(3000, actual.Item1.Length);
        }

        public class ArrayPair
        {
            public int[] Item1;
            public double[] Item2;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        public void TypedNumberArrays_FromChunkedStream(int chunkSize)
        {
            string json = "{\"Longs\":" + BigArray(5000, i => (i * 1234567L - 3000000000L).ToString()) +
                ",\"Floats\":" + BigArray(5000, i => (i / 8.0).ToString(System.Globalization.CultureInfo.InvariantCulture)) +
                ",\"Bytes\":" + BigArray(5000, i => (i % 256).ToString()) +
                ",\"ULongs\":" + BigArray(5000, i => ((ulong)i * 3689348814741910UL).ToString()) + "}";

            var deserializer = Create(configure: s => s.initialBufferSize = 16 * 1024);
            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, chunkSize), out NumberContainers result));
            Assert.Equal(5000, result.Longs.Length);
            Assert.Equal(4999 * 1234567L - 3000000000L, result.Longs[4999]);
            Assert.Equal(4999 / 8.0f, result.Floats[4999]);
            Assert.Equal((byte)(4999 % 256), result.Bytes[4999]);
            Assert.Equal(4999UL * 3689348814741910UL, result.ULongs[4999]);
        }

        public class NumberContainers
        {
            public long[] Longs;
            public List<float> Floats;
            public byte[] Bytes;
            public List<ulong> ULongs;
        }

        [Theory]
        [InlineData("1e2", 100)]
        [InlineData("150e-1", 15)]
        [InlineData("1.99", 1)]
        [InlineData("-1.99", -1)]
        [InlineData("\"-12\"", -12)]
        [InlineData("\"\"", 0)]
        [InlineData("-0000000000000000001", -1)]
        [InlineData(" 9223372036854775807 ", long.MaxValue)]
        [InlineData("-9223372036854775808", long.MinValue)]
        [InlineData("1E+3", 1000)]
        public void Long_NonStrictShapes(string json, long expected)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out long value), json);
            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData("1.5")]
        [InlineData("\"5\"")]
        [InlineData("--1")]
        [InlineData("1x")]
        [InlineData("-")]
        [InlineData("9223372036854775808")]
        [InlineData("-9223372036854775809")]
        [InlineData("1e19")]
        [InlineData("99999999999999999999999")]
        public void Long_StrictOrOutOfRange_Fails(string json)
        {
            bool strict = json == "1.5" || json == "\"5\"";
            Assert.True(Fails<long>(json, strict), json);
        }

        [Theory]
        [InlineData("1e2", 100UL)]
        [InlineData("\"7\"", 7UL)]
        [InlineData("2.7", 2UL)]
        [InlineData("18446744073709551615", ulong.MaxValue)]
        [InlineData("1000e-3", 1UL)]
        public void ULong_NonStrictShapes(string json, ulong expected)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out ulong value), json);
            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData("-1")]
        [InlineData("18446744073709551616")]
        [InlineData("123456789012345678901234")]
        public void ULong_Invalid_Fails(string json)
        {
            Assert.True(Fails<ulong>(json), json);
        }

        [Fact]
        public void SmallIntegers_OutOfRange_Fail()
        {
            Assert.True(Fails<int>("2147483648"));
            Assert.True(Fails<short>("40000"));
            Assert.True(Fails<sbyte>("-200"));
            Assert.True(Fails<uint>("4294967296"));
            Assert.True(Fails<ushort>("70000"));
            Assert.True(Fails<byte>("256"));
            Assert.True(Fails<byte>("-1"));
        }

        [Fact]
        public void NullableIntegers_NullEmptyStringAndValue()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("\"\"", out sbyte? sb)); Assert.Null(sb);
            Assert.True(deserializer.TryDeserialize("\"\"", out short? s)); Assert.Null(s);
            Assert.True(deserializer.TryDeserialize("\"\"", out ushort? us)); Assert.Null(us);
            Assert.True(deserializer.TryDeserialize("\"\"", out uint? ui)); Assert.Null(ui);
            Assert.True(deserializer.TryDeserialize("\"\"", out ulong? ul)); Assert.Null(ul);
            Assert.True(deserializer.TryDeserialize("\"\"", out long? l)); Assert.Null(l);
            Assert.True(deserializer.TryDeserialize("\"\"", out byte? b)); Assert.Null(b);
            Assert.True(deserializer.TryDeserialize("\"\"", out double? d)); Assert.Null(d);
            Assert.True(deserializer.TryDeserialize("null", out ushort? nus)); Assert.Null(nus);
            Assert.True(deserializer.TryDeserialize("-3", out sbyte? vsb)); Assert.Equal((sbyte)-3, vsb);
            Assert.True(deserializer.TryDeserialize("3", out ushort? vus)); Assert.Equal((ushort)3, vus);
            Assert.True(deserializer.TryDeserialize("3", out ulong? vul)); Assert.Equal(3UL, vul);

            var strict = Create(strict: true);
            TestHelper.PrepareTestContext();
            Assert.False(strict.TryDeserialize("\"\"", out short? _));
        }

        [Theory]
        [InlineData("1", typeof(int), 1d)]
        [InlineData("-3000000000", typeof(long), -3000000000d)]
        [InlineData("3000000000", typeof(long), 3000000000d)]
        [InlineData("10000000000000000000", typeof(ulong), 1e19)]
        [InlineData("1e3", typeof(int), 1000d)]
        [InlineData("1.5", typeof(double), 1.5)]
        [InlineData("1e-2", typeof(double), 0.01)]
        [InlineData("123456789012345678901234", typeof(double), 1.2345678901234568e23)]
        public void Object_NumberTypes(string json, Type expectedType, double expected)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out object value), json);
            Assert.IsType(expectedType, value);
            Assert.True(Math.Abs(expected - Convert.ToDouble(value)) <= Math.Abs(expected) * 1e-15, json);
        }

        [Theory]
        [InlineData("1e-50", 1e-50)]
        [InlineData("-2.5e-25", -2.5e-25)]
        [InlineData("1e25", 1e25)]
        [InlineData("1e400", double.PositiveInfinity)]
        [InlineData("-1e400", double.NegativeInfinity)]
        [InlineData("1e-400", 0d)]
        [InlineData("4.9e-324", double.Epsilon)]
        [InlineData("1234567890123456789012345.5", 1.2345678901234568e24)]
        [InlineData(".5", 0.5)]
        public void Double_ExponentAndScaleEdgeCases(string json, double expected)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out double value), json);
            if (double.IsInfinity(expected) || expected == 0 || expected == double.Epsilon) Assert.Equal(expected, value);
            else Assert.True(Math.Abs(value - expected) <= Math.Abs(expected) * 1e-15, $"{json}: {value:R}");
        }

        [Fact]
        public void Double_NegativeUnderflow_KeepsSign()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("-1e-400", out double value));
            Assert.Equal(0d, value);
            Assert.True(double.IsNegativeInfinity(1 / value));
        }

        [Theory]
        [InlineData("\"NaN\"")]
        [InlineData("\"Infinity\"")]
        [InlineData("\"-Infinity\"")]
        public void Double_SpecialStrings(string json)
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out double value));
            Assert.Equal(double.Parse(json.Trim('"'), System.Globalization.CultureInfo.InvariantCulture), value);
            Assert.True(deserializer.TryDeserialize(json, out float f));
            Assert.Equal(float.Parse(json.Trim('"'), System.Globalization.CultureInfo.InvariantCulture), f);
        }

        [Theory]
        [InlineData("1.5.5")]
        [InlineData("1e5x")]
        [InlineData("abc")]
        [InlineData("-x")]
        public void Double_Invalid_Fails(string json)
        {
            Assert.True(Fails<double>(json), json);
        }

        [Fact]
        public void Double_StrictRejectsQuotedNumbers()
        {
            Assert.True(Fails<double>("\"1\"", strict: true));
            Assert.True(Fails<int>("\"1\"", strict: true));
            Assert.True(Fails<int>("1.5", strict: true));
        }

        [Fact]
        public void Int_QuotedNumberInObject_NonStrict()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("{\"A\":\"12\",\"B\":\"-3\",\"C\":\"\"}", out IntHolder holder));
            Assert.Equal(12, holder.A);
            Assert.Equal(-3L, holder.B);
            Assert.Equal(0u, holder.C);
        }

        public class IntHolder
        {
            public int A;
            public long B;
            public uint C = 99;
        }

        // ---- regressions (E124, E131) and open bugs (C55, C56) ----

        [Theory]
        [InlineData("2e19")]
        [InlineData("1e20")]
        [InlineData("5e30")]
        public void Long_ExponentOverflow_Fails(string json)
        {
            Assert.True(Fails<long>(json), json);
            Assert.True(Fails<ulong>(json), json);
        }

        [Fact]
        public void Object_ExponentOverflow_IsNotWrapped()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("2e19", out object value));
            Assert.Equal(2e19, Convert.ToDouble(value));
        }

        [Fact]
        public void Object_NegativeBelowLongMin_KeepsSign()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("-9223372036854775809", out object value));
            Assert.Equal(-9223372036854775809d, Convert.ToDouble(value));
        }

        [Fact]
        public void Double_QuotedNumber_NonStrict()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("\"1.5\"", out double value));
            Assert.Equal(1.5, value);
            Assert.True(deserializer.TryDeserialize("{\"D\":\"2.5\"}", out DoubleHolder holder));
            Assert.Equal(2.5, holder.D);
        }

        [Fact]
        public void Double_ResultIsIndependentOfReadPath()
        {
            // The scalar reader (general path) yielded 15.357999999999999 while the number array bulk
            // reader (compact path) yielded the correctly rounded 15.358, so an array read from a stream
            // could produce different values depending on where the buffer windows end.
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("1535.80e-2", out double scalar));
            Assert.True(deserializer.TryDeserialize("[1535.80e-2]", out double[] array));
            Assert.True(deserializer.TryDeserialize(new ChunkedStream("[1535.80e-2]", 1), out double[] chunked));
            Assert.Equal(15.358, scalar);
            Assert.Equal(array[0], scalar);
            Assert.Equal(array[0], chunked[0]);
        }

        /// <summary>
        /// Returns the double closest to digits * 10^exponent (ties to even), computed with exact integer
        /// arithmetic. Only valid for results in the normal double range.
        /// </summary>
        private static double RoundExactly(long digits, int exponent)
        {
            if (digits == 0) return 0.0;
            BigInteger numerator = digits;
            BigInteger denominator = BigInteger.One;
            if (exponent >= 0) numerator *= BigInteger.Pow(10, exponent);
            else denominator = BigInteger.Pow(10, -exponent);

            // Scale by powers of two until the quotient has exactly 53 bits.
            int binaryExponent = 0;
            while (numerator < (denominator << 52)) { numerator <<= 1; binaryExponent--; }
            while (numerator >= (denominator << 53)) { denominator <<= 1; binaryExponent++; }

            BigInteger mantissa = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
            int comparedToHalf = (remainder * 2).CompareTo(denominator);
            if (comparedToHalf > 0 || (comparedToHalf == 0 && !mantissa.IsEven)) mantissa += 1;
            return (double)(long)mantissa * Math.Pow(2, binaryExponent);
        }

        [Fact]
        public void Double_ShortMantissa_IsCorrectlyRoundedOnAllReadPaths()
        {
            // Values with up to 15 significant digits and a net decimal exponent within ±22 (the exact
            // fast path range) must be correctly rounded, whether read as scalar, via the bulk array
            // reader or from a stream that splits numbers across buffer windows.
            // double.Parse is no valid reference on .NET Framework: it is off by 1 ULP for some values,
            // e.g. -3166.63e-4 yields -0.31666300000000003 instead of -0.316663.
            var random = new Random(4711);
            var texts = new List<string>();
            var expectedValues = new List<double>();
            for (int i = 0; i < 2000; i++)
            {
                long digits = (long)(random.NextDouble() * Math.Pow(10, random.Next(1, 16)));
                string text = digits.ToString(System.Globalization.CultureInfo.InvariantCulture);
                int point = random.Next(0, text.Length + 1);
                int netExponent = point - text.Length;
                if (point < text.Length) text = text.Substring(0, point) + "." + text.Substring(point);
                if (text.StartsWith(".")) text = "0" + text;
                if (random.Next(3) == 0)
                {
                    int exponent = random.Next(-7, 8);
                    netExponent += exponent;
                    text += "e" + exponent.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                double expected = RoundExactly(digits, netExponent);
                if (random.Next(2) == 0)
                {
                    text = "-" + text;
                    expected = -expected;
                }
                texts.Add(text);
                expectedValues.Add(expected);
            }

            var deserializer = Create();
            string json = "[" + string.Join(",", texts) + "]";
            Assert.True(deserializer.TryDeserialize(json, out double[] array));
            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, 7), out double[] chunked));
            for (int i = 0; i < texts.Count; i++)
            {
                double expected = expectedValues[i];
#if NET
                double parsed = double.Parse(texts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(expected == parsed, $"{texts[i]}: expected {expected:R}, framework parser {parsed:R}");
#endif
                Assert.True(deserializer.TryDeserialize(texts[i], out double scalar), texts[i]);
                Assert.True(expected == scalar, $"{texts[i]}: expected {expected:R}, scalar {scalar:R}");
                Assert.True(expected == array[i], $"{texts[i]}: expected {expected:R}, array {array[i]:R}");
                Assert.True(expected == chunked[i], $"{texts[i]}: expected {expected:R}, chunked {chunked[i]:R}");
            }
        }

        [Theory]
        [InlineData("0.{z400}1e400", 0.1)]
        [InlineData("-0.{z400}1e400", -0.1)]
        [InlineData("1{z400}e-400", 1.0)]
        [InlineData("125{z400}e-401", 12.5)]
        [InlineData("1{z400}", double.PositiveInfinity)]
        [InlineData("-1{z400}", double.NegativeInfinity)]
        public void Double_HundredsOfDigitsWithCompensatingExponent(string pattern, double expected)
        {
            // The arithmetic path scaled the digits first, so the intermediate value underflowed to 0
            // or overflowed to infinity before the exponent could compensate.
            string json = pattern.Replace("{z400}", new string('0', 400));
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out double scalar));
            Assert.Equal(expected, scalar);
            Assert.True(deserializer.TryDeserialize("[" + json + "]", out double[] array));
            Assert.Equal(expected, array[0]);
        }

        [Theory]
        [InlineData("1.0287272E+09", 1.02872717E+09f)]
        [InlineData("1028727200", 1.02872717E+09f)]
        public void Float_ExactMidpoint_RoundsToEven(string json, float expected)
        {
            // The decimal lies exactly halfway between two floats. The former multi-step double
            // composition was slightly above the midpoint, so the float conversion rounded up.
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out float value));
            Assert.Equal(expected, value);
            Assert.True(deserializer.TryDeserialize("[" + json + "]", out float[] array));
            Assert.Equal(expected, array[0]);
        }

        public class DoubleHolder
        {
            public double D;
        }

        [Theory]
        [InlineData("1e4294967297", double.PositiveInfinity)]
        [InlineData("-1e4294967297", double.NegativeInfinity)]
        [InlineData("1e99999999999999999999999", double.PositiveInfinity)]
        [InlineData("1.5e2147483648", double.PositiveInfinity)]
        [InlineData("1e-4294967295", 0.0)]
        [InlineData("1e-99999999999999999999999", 0.0)]
        [InlineData("0e99999999999", 0.0)]
        [InlineData("1e000000000000000000000002", 100.0)]
        public void Double_HugeExponent_DoesNotWrap(string json, double expected)
        {
            // Exponents beyond the int range were cast with wrap-around, e.g. 1e4294967297 became 10.
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(json, out double value), json);
            Assert.Equal(expected, value);
            Assert.True(deserializer.TryDeserialize(json, out object boxed), json);
            Assert.Equal(expected, Convert.ToDouble(boxed));
            Assert.True(deserializer.TryDeserialize("[" + json + "]", out double[] array), json);
            Assert.Equal(expected, array[0]);
            Assert.True(deserializer.TryDeserialize("{\"D\":" + json + "}", out DoubleHolder holder), json);
            Assert.Equal(expected, holder.D);
        }

        [Fact]
        public void Double_HugeNegativeExponent_KeepsSignOfZero()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("-1e-4294967297", out double value));
            Assert.Equal(0.0, value);
            Assert.True(BitConverter.DoubleToInt64Bits(value) < 0);
        }

        [Fact]
        public void Double_HugeExponent_SaturatesQuickly()
        {
            // The arithmetic exponent loop advances 19 powers per step and used to run to the end even
            // after the value had saturated, i.e. about 50 million steps for the largest exponents.
            var deserializer = Create();
            var json = "[" + string.Join(",", Enumerable.Repeat("1e999999999,1e-999999999,1.5e-999999999", 200)) + "]";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(deserializer.TryDeserialize(json, out double[] values));
            sw.Stop();
            Assert.Equal(600, values.Length);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
        }

        [Theory]
        [InlineData(40)]
        [InlineData(100)]
        [InlineData(1000)]
        public void Double_CorrectlyRoundedPath_ManyFractionDigits(int zeros)
        {
            // Subnormal-range values are recomposed into a digit buffer; many leading fraction zeros
            // behind a nonzero integer part used to overflow its fixed stack size.
            string withInteger = "1." + new string('0', zeros) + "1e-300";
            string withoutInteger = "0." + new string('0', zeros) + "25e-300";
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize(withInteger, out double a), withInteger);
            Assert.Equal(double.Parse(withInteger, System.Globalization.CultureInfo.InvariantCulture), a);
            Assert.True(deserializer.TryDeserialize(withoutInteger, out double b), withoutInteger);
            Assert.Equal(double.Parse(withoutInteger, System.Globalization.CultureInfo.InvariantCulture), b);
        }
    }
}

using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Covers the per-primitive item writers (JsonSerializer.PrimitiveWriters.cs) for every
    /// combination of type info handling, nullability and declared-vs-runtime type.
    /// A value is written through the item writer whenever it is a root value, an element of an
    /// object-typed or nullable container, a dictionary value or a non-primitive member.
    /// </summary>
    public class JsonSerializerCoveragePrimitiveMatrixTests
    {
        private static JsonSerializer Create(JsonSerializer.TypeInfoHandling handling, bool enumAsString = false)
        {
            return new JsonSerializer(new JsonSerializer.Settings { typeInfoHandling = handling, enumAsString = enumAsString });
        }

        private static string N(Type type) => TypeNameHelper.Shared.GetSimplifiedTypeName(type);

        private static string TI(Type type, string value) => $"{{\"$type\":\"{N(type)}\",\"$value\":{value}}}";

        public class ValueHolder<T> where T : struct
        {
            public T V;
            public T? N;
            public T? Null;
            public object O;
        }

        /// <summary>
        /// Asserts the output of a value type for all three type info handlings in all relevant
        /// positions. <paramref name="memberUsesItemWriter"/> is false for the types that are
        /// written by a direct primitive member writer (numbers, bool, char), which never adds type info.
        /// </summary>
        private static void AssertValueTypeMatrix<T>(T value, string plain, bool memberUsesItemWriter, bool enumAsString = false) where T : struct
        {
            var none = Create(JsonSerializer.TypeInfoHandling.AddNoTypeInfo, enumAsString);
            var dev = Create(JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo, enumAsString);
            var all = Create(JsonSerializer.TypeInfoHandling.AddAllTypeInfo, enumAsString);

            // Root value
            Assert.Equal(plain, none.Serialize(value));
            Assert.Equal(plain, dev.Serialize(value));
            Assert.Equal(TI(typeof(T), plain), all.Serialize(value));

            // Root nullable value
            T? nullable = value;
            Assert.Equal(plain, none.Serialize(nullable));
            Assert.Equal(plain, dev.Serialize(nullable));
            Assert.Equal(TI(typeof(T?), plain), all.Serialize(nullable));
            Assert.Equal("null", all.Serialize<T?>(null));

            // Object declared element: type deviates
            var objects = new object[] { value };
            Assert.Equal($"[{plain}]", none.Serialize(objects));
            Assert.Equal($"[{TI(typeof(T), plain)}]", dev.Serialize(objects));
            Assert.Equal(TI(typeof(object[]), $"[{TI(typeof(T), plain)}]"), all.Serialize(objects));

            // Nullable elements
            var list = new List<T?> { value, null };
            Assert.Equal($"[{plain},null]", none.Serialize(list));
            Assert.Equal($"[{plain},null]", dev.Serialize(list));
            Assert.Equal(TI(typeof(List<T?>), $"[{TI(typeof(T?), plain)},null]"), all.Serialize(list));

            // Dictionary values
            var dict = new Dictionary<string, T> { ["a"] = value };
            Assert.Equal($"{{\"a\":{plain}}}", none.Serialize(dict));
            Assert.Equal($"{{\"a\":{plain}}}", dev.Serialize(dict));
            Assert.Equal($"{{\"$type\":\"{N(typeof(Dictionary<string, T>))}\",\"a\":{TI(typeof(T), plain)}}}", all.Serialize(dict));

            // Members
            var holder = new ValueHolder<T> { V = value, N = value, Null = null, O = value };
            Assert.Equal($"{{\"V\":{plain},\"N\":{plain},\"Null\":null,\"O\":{plain}}}", none.Serialize(holder));
            Assert.Equal($"{{\"V\":{plain},\"N\":{plain},\"Null\":null,\"O\":{TI(typeof(T), plain)}}}", dev.Serialize(holder));
            string allV = memberUsesItemWriter ? TI(typeof(T), plain) : plain;
            Assert.Equal($"{{\"$type\":\"{N(typeof(ValueHolder<T>))}\",\"V\":{allV},\"N\":{TI(typeof(T?), plain)},\"Null\":null,\"O\":{TI(typeof(T), plain)}}}", all.Serialize(holder));
        }

        [Fact] public void Int_Matrix() => AssertValueTypeMatrix(int.MinValue, "-2147483648", false);
        [Fact] public void UInt_Matrix() => AssertValueTypeMatrix(uint.MaxValue, "4294967295", false);
        [Fact] public void Long_Matrix() => AssertValueTypeMatrix(long.MinValue, "-9223372036854775808", false);
        [Fact] public void ULong_Matrix() => AssertValueTypeMatrix(ulong.MaxValue, "18446744073709551615", false);
        [Fact] public void Short_Matrix() => AssertValueTypeMatrix(short.MinValue, "-32768", false);
        [Fact] public void UShort_Matrix() => AssertValueTypeMatrix(ushort.MaxValue, "65535", false);
        [Fact] public void SByte_Matrix() => AssertValueTypeMatrix(sbyte.MinValue, "-128", false);
        [Fact] public void Byte_Matrix() => AssertValueTypeMatrix(byte.MaxValue, "255", false);
        [Fact] public void Double_Matrix() => AssertValueTypeMatrix(-1.25, "-1.25", false);
        [Fact] public void Float_Matrix() => AssertValueTypeMatrix(0.5f, "0.5", false);
        [Fact] public void Decimal_Matrix() => AssertValueTypeMatrix(-12.34m, "-12.34", false);
        [Fact] public void Char_Matrix() => AssertValueTypeMatrix('x', "\"x\"", false);
        [Fact] public void Bool_Matrix() => AssertValueTypeMatrix(false, "false", false);
        [Fact] public void IntPtr_Matrix() => AssertValueTypeMatrix((IntPtr)(-7), "-7", true);
        [Fact] public void UIntPtr_Matrix() => AssertValueTypeMatrix((UIntPtr)7, "7", true);
        [Fact] public void Guid_Matrix() => AssertValueTypeMatrix(new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), "\"0f8fad5b-d9cb-469f-a165-70867728950e\"", true);
        [Fact] public void DateTime_Matrix() => AssertValueTypeMatrix(new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc), "\"2021-03-04T05:06:07Z\"", true);
        [Fact] public void DateTimeOffset_Matrix() => AssertValueTypeMatrix(new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.FromHours(-2.5)), "\"2021-03-04T05:06:07-02:30\"", true);
        [Fact] public void TimeSpan_Matrix() => AssertValueTypeMatrix(new TimeSpan(-1, -2, -3, -4), "\"-1.02:03:04\"", true);
        [Fact] public void JsonFragment_Matrix() => AssertValueTypeMatrix(new JsonFragment("{\"a\":[1,2]}"), "{\"a\":[1,2]}", true);
        [Fact] public void TextSegment_Matrix() => AssertValueTypeMatrix(new TextSegment("xx\"ab\"xx", 2, 4), "\"\\\"ab\\\"\"", true);

#if NET6_0_OR_GREATER && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
        [Fact] public void DateOnly_Matrix() => AssertValueTypeMatrix(new DateOnly(2021, 3, 4), "\"2021-03-04\"", true);
        [Fact] public void TimeOnly_Matrix() => AssertValueTypeMatrix(new TimeOnly(5, 6, 7, 8), "\"05:06:07.0080000\"", true);
#endif

        public enum ByteEnum : byte { A = 1, B = 200 }
        public enum SByteEnum : sbyte { A = -1, B = 100 }
        public enum ShortEnum : short { A = -300, B = 300 }
        public enum UShortEnum : ushort { A = 1, B = 60000 }
        public enum IntEnum { A = -5, B = 5 }
        public enum UIntEnum : uint { A = 1, B = uint.MaxValue }
        public enum LongEnum : long { A = long.MinValue, B = 1 }
        public enum ULongEnum : ulong { A = 1, B = ulong.MaxValue }

        [Fact] public void ByteEnum_Matrix() => AssertValueTypeMatrix(ByteEnum.B, "200", true);
        [Fact] public void SByteEnum_Matrix() => AssertValueTypeMatrix(SByteEnum.A, "-1", true);
        [Fact] public void ShortEnum_Matrix() => AssertValueTypeMatrix(ShortEnum.A, "-300", true);
        [Fact] public void UShortEnum_Matrix() => AssertValueTypeMatrix(UShortEnum.B, "60000", true);
        [Fact] public void IntEnum_Matrix() => AssertValueTypeMatrix(IntEnum.A, "-5", true);
        [Fact] public void UIntEnum_Matrix() => AssertValueTypeMatrix(UIntEnum.B, "4294967295", true);
        [Fact] public void LongEnum_Matrix() => AssertValueTypeMatrix(LongEnum.A, "-9223372036854775808", true);
        [Fact] public void ULongEnum_Matrix() => AssertValueTypeMatrix(ULongEnum.B, "18446744073709551615", true);

        [Fact] public void IntEnum_AsString_Matrix() => AssertValueTypeMatrix(IntEnum.B, "\"B\"", true, enumAsString: true);
        [Fact] public void UIntEnum_AsString_Matrix() => AssertValueTypeMatrix(UIntEnum.B, "\"B\"", true, enumAsString: true);
        [Fact] public void LongEnum_AsString_Matrix() => AssertValueTypeMatrix(LongEnum.A, "\"A\"", true, enumAsString: true);
        [Fact] public void ULongEnum_AsString_Matrix() => AssertValueTypeMatrix(ULongEnum.B, "\"B\"", true, enumAsString: true);

        [Fact]
        public void Enum_UndefinedValue_AsString_FallsBackToNumberName()
        {
            // An undefined value has no name, so ToString() yields the number, which is still written as a string.
            var serializer = Create(JsonSerializer.TypeInfoHandling.AddNoTypeInfo, enumAsString: true);
            Assert.Equal("\"7\"", serializer.Serialize((LongEnum)7));
            Assert.Equal("[\"B\",null]", serializer.Serialize(new List<ULongEnum?> { ULongEnum.B, null }));
        }

        public class RefHolder<T> where T : class
        {
            public T V;
            public T Null;
            public object O;
        }

        private static void AssertReferenceTypeMatrix<T>(T value, string plain, bool memberUsesItemWriter) where T : class
        {
            var none = Create(JsonSerializer.TypeInfoHandling.AddNoTypeInfo);
            var dev = Create(JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo);
            var all = Create(JsonSerializer.TypeInfoHandling.AddAllTypeInfo);

            Assert.Equal(plain, none.Serialize(value));
            Assert.Equal(plain, dev.Serialize(value));
            Assert.Equal(TI(typeof(T), plain), all.Serialize(value));

            var objects = new object[] { value, null };
            Assert.Equal($"[{plain},null]", none.Serialize(objects));
            Assert.Equal($"[{TI(typeof(T), plain)},null]", dev.Serialize(objects));

            var holder = new RefHolder<T> { V = value, O = value };
            Assert.Equal($"{{\"V\":{plain},\"Null\":null,\"O\":{plain}}}", none.Serialize(holder));
            Assert.Equal($"{{\"V\":{plain},\"Null\":null,\"O\":{TI(typeof(T), plain)}}}", dev.Serialize(holder));
            string allV = memberUsesItemWriter ? TI(typeof(T), plain) : plain;
            Assert.Equal($"{{\"$type\":\"{N(typeof(RefHolder<T>))}\",\"V\":{allV},\"Null\":null,\"O\":{TI(typeof(T), plain)}}}", all.Serialize(holder));
        }

        [Fact] public void String_Matrix() => AssertReferenceTypeMatrix("a\"b", "\"a\\\"b\"", false);
        [Fact] public void Uri_Matrix() => AssertReferenceTypeMatrix(new Uri("https://example.org/path?q=1"), "\"https://example.org/path?q=1\"", true);

        [Fact]
        public void Uri_Relative_WritesOriginalString()
        {
            var serializer = Create(JsonSerializer.TypeInfoHandling.AddNoTypeInfo);
            Assert.Equal("\"../a/b.txt\"", serializer.Serialize(new Uri("../a/b.txt", UriKind.Relative)));
        }

        [Fact]
        public void TextSegment_Default_WritesNull()
        {
            var serializer = Create(JsonSerializer.TypeInfoHandling.AddNoTypeInfo);
            Assert.Equal("null", serializer.Serialize(default(TextSegment)));
            Assert.Equal("[null]", serializer.Serialize(new List<TextSegment?> { default(TextSegment) }));
        }
    }
}

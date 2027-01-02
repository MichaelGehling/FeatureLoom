using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Covers the indexed collection writers (ListHandler, WriterStrategies), the generic enumerable
    /// writer and the byte array writers. Element output is cross-checked against the root item
    /// writer, which is a separate code path, for all element types that have a dedicated writer strategy.
    /// </summary>
    public class JsonSerializerCoverageCollectionTests
    {
        public sealed class CustomList<E> : IList<E>
        {
            private readonly List<E> inner;
            public CustomList(IEnumerable<E> items) { inner = new List<E>(items); }
            public E this[int index] { get => inner[index]; set => inner[index] = value; }
            public int Count => inner.Count;
            public bool IsReadOnly => false;
            public void Add(E item) => inner.Add(item);
            public void Clear() => inner.Clear();
            public bool Contains(E item) => inner.Contains(item);
            public void CopyTo(E[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);
            public IEnumerator<E> GetEnumerator() => inner.GetEnumerator();
            public int IndexOf(E item) => inner.IndexOf(item);
            public void Insert(int index, E item) => inner.Insert(index, item);
            public bool Remove(E item) => inner.Remove(item);
            public void RemoveAt(int index) => inner.RemoveAt(index);
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public sealed class CustomReadOnlyList<E> : IReadOnlyList<E>
        {
            private readonly List<E> inner;
            public CustomReadOnlyList(IEnumerable<E> items) { inner = new List<E>(items); }
            public E this[int index] => inner[index];
            public int Count => inner.Count;
            public IEnumerator<E> GetEnumerator() => inner.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private static string N(Type type) => TypeNameHelper.Shared.GetSimplifiedTypeName(type);
        private static string TI(Type type, string value) => $"{{\"$type\":\"{N(type)}\",\"$value\":{value}}}";

        private static JsonSerializer.Settings Compact() => new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo };

        /// <summary>
        /// Writes the values as E[], List, IList-only and IReadOnlyList-only container, compact, with a
        /// tiny write buffer (forces flushes inside the batched element loop), indented, with
        /// reference checking (disables the direct strategies) and with all type info.
        /// </summary>
        private static void AssertIndexedContainers<E>(E[] values, bool includeArray = true, Action<JsonSerializer.Settings> configure = null)
        {
            JsonSerializer.Settings Configure(JsonSerializer.Settings s) { configure?.Invoke(s); return s; }

            var reference = new JsonSerializer(Configure(new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo }));
            var allTypeInfo = new JsonSerializer(Configure(new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddAllTypeInfo }));
            string[] parts = values.Select(v => reference.Serialize(v)).ToArray();
            string[] allParts = values.Select(v => v == null ? "null" : allTypeInfo.Serialize(v)).ToArray();

            string compact = "[" + string.Join(",", parts) + "]";
            string indented = parts.Length == 0 ? "[\n  \n]" : "[\n  " + string.Join(",\n  ", parts) + "\n]";
            string all = "[" + string.Join(",", allParts) + "]";

            var serializers = new (JsonSerializer serializer, string expected, bool addAll)[]
            {
                (new JsonSerializer(Configure(Compact())), compact, false),
                (new JsonSerializer(Configure(new JsonSerializer.Settings { writeBufferChunkSize = 128 })), compact, false),
                (new JsonSerializer(Configure(new JsonSerializer.Settings { formatting = JsonSerializer.JsonFormatting.Indented })), indented, false),
                (new JsonSerializer(Configure(new JsonSerializer.Settings { formatting = JsonSerializer.JsonFormatting.Indented, writeBufferChunkSize = 128 })), indented, false),
                (new JsonSerializer(Configure(new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef })), compact, false),
                (allTypeInfo, all, true),
            };

            foreach (var (serializer, expected, addAll) in serializers)
            {
                if (includeArray) Assert.Equal(addAll ? TI(typeof(E[]), expected) : expected, serializer.Serialize(values));
                Assert.Equal(addAll ? TI(typeof(List<E>), expected) : expected, serializer.Serialize(new List<E>(values)));
                Assert.Equal(addAll ? TI(typeof(CustomList<E>), expected) : expected, serializer.Serialize(new CustomList<E>(values)));
                Assert.Equal(addAll ? TI(typeof(CustomReadOnlyList<E>), expected) : expected, serializer.Serialize(new CustomReadOnlyList<E>(values)));
            }
        }

        private static E[] Repeat<E>(int count, params E[] pattern) => Enumerable.Range(0, count).Select(i => pattern[i % pattern.Length]).ToArray();

        [Fact]
        public void Int_Containers()
        {
            Assert.Equal("[-2147483648,0,2147483647]", new JsonSerializer().Serialize(new CustomReadOnlyList<int>(new[] { int.MinValue, 0, int.MaxValue })));
            AssertIndexedContainers(Repeat(150, int.MinValue, -1, 0, 7, 12345, int.MaxValue));
        }

        [Fact] public void Long_Containers() => AssertIndexedContainers(Repeat(150, long.MinValue, -1L, 0L, 99L, long.MaxValue));
        [Fact] public void UInt_Containers() => AssertIndexedContainers(Repeat(150, 0u, 9u, 10u, 123456789u, uint.MaxValue));
        [Fact] public void ULong_Containers() => AssertIndexedContainers(Repeat(150, 0ul, 10ul, 99999999999ul, ulong.MaxValue));
        [Fact] public void Short_Containers() => AssertIndexedContainers(Repeat(150, short.MinValue, (short)-1, (short)0, short.MaxValue));
        [Fact] public void UShort_Containers() => AssertIndexedContainers(Repeat(150, (ushort)0, (ushort)100, ushort.MaxValue));
        [Fact] public void SByte_Containers() => AssertIndexedContainers(Repeat(150, sbyte.MinValue, (sbyte)-1, (sbyte)0, sbyte.MaxValue));
        [Fact] public void Byte_Containers_WithoutArray() => AssertIndexedContainers(Repeat(150, (byte)0, (byte)9, (byte)10, (byte)255), includeArray: false);
        [Fact] public void Bool_Containers() => AssertIndexedContainers(Repeat(150, true, false, false));
        [Fact] public void Double_Containers() => AssertIndexedContainers(Repeat(60, 0.0, -1.5, 1e300, double.NaN, double.NegativeInfinity, 0.1, 123456789.125));
        [Fact] public void Float_Containers() => AssertIndexedContainers(Repeat(60, 0f, -1.5f, 3.25f, float.PositiveInfinity, float.NaN, 1024f));
        [Fact] public void Decimal_Containers() => AssertIndexedContainers(Repeat(60, 0m, -1.5m, decimal.MaxValue, decimal.MinValue, 0.0001m));
        [Fact] public void Char_Containers() => AssertIndexedContainers(Repeat(60, 'a', '"', '\\', '\n', '\u0001', 'ä', '\u20AC'));
        [Fact] public void Guid_Containers() => AssertIndexedContainers(Repeat(60, Guid.Empty, new Guid("0f8fad5b-d9cb-469f-a165-70867728950e")));
        [Fact] public void DateTime_Containers() => AssertIndexedContainers(Repeat(40, default(DateTime), new DateTime(2020, 2, 29, 23, 59, 58, DateTimeKind.Utc), new DateTime(637000000001234567, DateTimeKind.Unspecified)));
        [Fact] public void TimeSpan_Containers() => AssertIndexedContainers(Repeat(40, TimeSpan.Zero, TimeSpan.FromTicks(1), TimeSpan.FromDays(-12345.5), TimeSpan.MaxValue, TimeSpan.MinValue));

        // Regression C65: TimeSpan.MinValue overflowed on negation and was written as garbage.
        [Fact]
        public void TimeSpan_MinAndMaxValue_RoundTrip()
        {
            var serializer = new JsonSerializer();
            Assert.Equal("\"-10675199.02:48:05.4775808\"", serializer.Serialize(TimeSpan.MinValue));
            Assert.Equal("\"10675199.02:48:05.4775807\"", serializer.Serialize(TimeSpan.MaxValue));
            var deserializer = new JsonDeserializer();
            Assert.True(deserializer.TryDeserialize(serializer.Serialize(TimeSpan.MinValue), out TimeSpan min));
            Assert.Equal(TimeSpan.MinValue, min);
            Assert.True(deserializer.TryDeserialize(serializer.Serialize(TimeSpan.MaxValue), out TimeSpan max));
            Assert.Equal(TimeSpan.MaxValue, max);
        }
        [Fact] public void String_Containers() => AssertIndexedContainers(Repeat(40, "plain", null, "", "esc\"\\\n\t\u0001", "unicode äöü \u20AC \U0001F600", new string('x', 300)));

#if NET6_0_OR_GREATER && !CORE_NETSTANDARD2_0 && !CORE_NETSTANDARD2_1
        [Fact] public void DateOnly_Containers() => AssertIndexedContainers(Repeat(40, DateOnly.MinValue, new DateOnly(2024, 2, 29), DateOnly.MaxValue));
        [Fact] public void TimeOnly_Containers() => AssertIndexedContainers(Repeat(40, TimeOnly.MinValue, new TimeOnly(12, 34, 56, 789), TimeOnly.MaxValue));
#endif

        [Fact]
        public void ByteArray_Containers_Base64AndNumbers()
        {
            var values = Repeat(20, new byte[] { 1, 2, 3 }, null, new byte[0], Enumerable.Range(0, 200).Select(i => (byte)i).ToArray());
            AssertIndexedContainers(values, configure: s => s.writeByteArrayAsBase64String = true);
            AssertIndexedContainers(values, configure: s => s.writeByteArrayAsBase64String = false);

            Assert.Equal("[\"AQID\",null,\"\"]", new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = true }).Serialize(new List<byte[]> { new byte[] { 1, 2, 3 }, null, new byte[0] }));
            Assert.Equal("[[1,2,3],null,[]]", new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = false }).Serialize(new List<byte[]> { new byte[] { 1, 2, 3 }, null, new byte[0] }));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ByteArray_TypeInfoVariants(bool base64)
        {
            var bytes = new byte[] { 0, 127, 255 };
            string plain = base64 ? "\"AH//\"" : "[0,127,255]";
            var none = new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = base64, typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo });
            var dev = new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = base64, typeInfoHandling = JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo });
            var all = new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = base64, typeInfoHandling = JsonSerializer.TypeInfoHandling.AddAllTypeInfo });

            Assert.Equal(plain, none.Serialize(bytes));
            Assert.Equal(plain, dev.Serialize(bytes));
            Assert.Equal(TI(typeof(byte[]), plain), all.Serialize(bytes));
            Assert.Equal($"[{plain}]", none.Serialize(new object[] { bytes }));
            Assert.Equal($"[{TI(typeof(byte[]), plain)}]", dev.Serialize(new object[] { bytes }));
            Assert.Equal(TI(typeof(object[]), $"[{TI(typeof(byte[]), plain)}]"), all.Serialize(new object[] { bytes }));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ByteArray_Large_SmallBuffer_RoundTrips(bool base64)
        {
            var bytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
            var serializer = new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = base64, writeBufferChunkSize = 128 });
            string json = serializer.Serialize(bytes);
            string expected = base64 ? "\"" + Convert.ToBase64String(bytes) + "\"" : "[" + string.Join(",", bytes) + "]";
            Assert.Equal(expected, json);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(47)]
        [InlineData(48)]
        [InlineData(49)]
        [InlineData(100)]
        public void ByteArray_Base64_AllLengths(int length)
        {
            var bytes = Enumerable.Range(0, length).Select(i => (byte)(255 - i * 3)).ToArray();
            var serializer = new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = true });
            Assert.Equal("\"" + Convert.ToBase64String(bytes) + "\"", serializer.Serialize(bytes));
        }

        [Theory]
        [InlineData(true, JsonSerializer.TypeInfoHandling.AddNoTypeInfo)]
        [InlineData(true, JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo)]
        [InlineData(true, JsonSerializer.TypeInfoHandling.AddAllTypeInfo)]
        [InlineData(false, JsonSerializer.TypeInfoHandling.AddNoTypeInfo)]
        [InlineData(false, JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo)]
        [InlineData(false, JsonSerializer.TypeInfoHandling.AddAllTypeInfo)]
        public void ByteSegmentsAndArraySegments(bool base64, JsonSerializer.TypeInfoHandling handling)
        {
            var bytes = new byte[] { 9, 1, 2, 3, 9 };
            string plain = base64 ? "\"AQID\"" : "[1,2,3]";
            var serializer = new JsonSerializer(new JsonSerializer.Settings { writeByteArrayAsBase64String = base64, typeInfoHandling = handling });
            bool all = handling == JsonSerializer.TypeInfoHandling.AddAllTypeInfo;
            bool dev = handling == JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo;

            var byteSegment = new FeatureLoom.Collections.ByteSegment(bytes, 1, 3);
            var arraySegment = new ArraySegment<byte>(bytes, 1, 3);

            Assert.Equal(all ? TI(typeof(FeatureLoom.Collections.ByteSegment), plain) : plain, serializer.Serialize(byteSegment));
            Assert.Equal(all ? TI(typeof(ArraySegment<byte>), plain) : plain, serializer.Serialize(arraySegment));
            Assert.Equal(all ? TI(typeof(FeatureLoom.Collections.ByteSegment?), plain) : plain, serializer.Serialize<FeatureLoom.Collections.ByteSegment?>(byteSegment));
            Assert.Equal(all ? TI(typeof(ArraySegment<byte>?), plain) : plain, serializer.Serialize<ArraySegment<byte>?>(arraySegment));

            string nullableList = all
                ? TI(typeof(List<FeatureLoom.Collections.ByteSegment?>), $"[{TI(typeof(FeatureLoom.Collections.ByteSegment?), plain)},null]")
                : $"[{plain},null]";
            Assert.Equal(nullableList, serializer.Serialize(new List<FeatureLoom.Collections.ByteSegment?> { byteSegment, null }));
            string nullableArrayList = all
                ? TI(typeof(List<ArraySegment<byte>?>), $"[{TI(typeof(ArraySegment<byte>?), plain)},null]")
                : $"[{plain},null]";
            Assert.Equal(nullableArrayList, serializer.Serialize(new List<ArraySegment<byte>?> { arraySegment, null }));

            string inObject = (all || dev) ? $"[{TI(typeof(FeatureLoom.Collections.ByteSegment), plain)},{TI(typeof(ArraySegment<byte>), plain)}]" : $"[{plain},{plain}]";
            if (all) inObject = TI(typeof(object[]), inObject);
            Assert.Equal(inObject, serializer.Serialize(new object[] { byteSegment, arraySegment }));
        }

        public class Base { public int A = 1; }
        public class Derived : Base { public int B = 2; }

        private static string BaseJson => "{\"A\":1}";
        private static string DerivedJson => $"{{\"$type\":\"{N(typeof(Derived))}\",\"B\":2,\"A\":1}}";

        [Fact]
        public void PolymorphicElements_AllContainerShapes()
        {
            var serializer = new JsonSerializer(Compact());
            var items = new Base[] { new Derived(), new Base(), null, new Derived(), new Derived(), new Base() };
            string expected = $"[{DerivedJson},{BaseJson},null,{DerivedJson},{DerivedJson},{BaseJson}]";

            Assert.Equal(expected, serializer.Serialize(items));
            Assert.Equal(expected, serializer.Serialize(new List<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new CustomList<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new CustomReadOnlyList<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new LinkedList<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new Queue<Base>(items)));
            // Declared as interface, so the root itself deviates from the declared type.
            Assert.Equal(TI(typeof(CustomList<Base>), expected), serializer.Serialize<IList<Base>>(new CustomList<Base>(items)));
            Assert.Equal(TI(typeof(CustomReadOnlyList<Base>), expected), serializer.Serialize<IReadOnlyList<Base>>(new CustomReadOnlyList<Base>(items)));
        }

        [Fact]
        public void PolymorphicElements_MultiDimensionalArray()
        {
            var serializer = new JsonSerializer(Compact());
            var items = new Base[2, 2] { { new Derived(), null }, { new Base(), new Derived() } };
            Assert.Equal($"[[{DerivedJson},null],[{BaseJson},{DerivedJson}]]", serializer.Serialize(items));
        }

        [Fact]
        public void PolymorphicElements_WithReferenceCheck_UseJsonPathOfElements()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef });
            var shared = new Derived();
            var items = new Base[] { new Base(), shared, shared };
            string expected = $"[{BaseJson},{DerivedJson},{{\"$ref\":\"$[1]\"}}]";

            Assert.Equal(expected, serializer.Serialize(items));
            Assert.Equal(expected, serializer.Serialize(new List<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new CustomList<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new CustomReadOnlyList<Base>(items)));
            Assert.Equal(expected, serializer.Serialize(new LinkedList<Base>(items)));
        }

        [Fact]
        public void SealedReferenceElements_CustomLists()
        {
            var serializer = new JsonSerializer(Compact());
            var items = new[] { "a", null, "b" };
            Assert.Equal("[\"a\",null,\"b\"]", serializer.Serialize(new HashSet<string>(items)));
            Assert.Equal("[\"a\",null,\"b\"]", serializer.Serialize(new LinkedList<string>(items)));
            Assert.Equal("[1,2,3]", serializer.Serialize(new HashSet<int> { 1, 2, 3 }));
            Assert.Equal("[1,null,3]", serializer.Serialize(new LinkedList<int?>(new int?[] { 1, null, 3 })));
            Assert.Equal("[[1,2],null,[]]", serializer.Serialize(new CustomList<int[]>(new[] { new[] { 1, 2 }, null, new int[0] })));
            Assert.Equal("[[1,2],null,[]]", serializer.Serialize(new CustomReadOnlyList<List<int>>(new[] { new List<int> { 1, 2 }, null, new List<int>() })));
        }

        [Fact]
        public void ObjectElements_GenericEnumerable_MixedTypes()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo });
            var items = new Queue<object>(new object[] { 1, "x", null, 2.5, new Base(), 3 });
            Assert.Equal("[1,\"x\",null,2.5,{\"A\":1},3]", serializer.Serialize(items));
        }

        private static IEnumerable<string> YieldStrings()
        {
            yield return "a";
            yield return null;
            yield return "b";
        }

        [Fact]
        public void TreatEnumerablesAsCollections_WritesLazyEnumerable()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { treatEnumerablesAsCollections = true, typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo });
            Assert.Equal("[\"a\",null,\"b\"]", serializer.Serialize(YieldStrings()));
        }

        [Fact]
        public void EmptyContainers_Compact()
        {
            var serializer = new JsonSerializer(Compact());
            Assert.Equal("[]", serializer.Serialize(new int[0]));
            Assert.Equal("[]", serializer.Serialize(new List<string>()));
            Assert.Equal("[]", serializer.Serialize(new CustomList<Base>(new Base[0])));
            Assert.Equal("[]", serializer.Serialize(new CustomReadOnlyList<Base>(new Base[0])));
            Assert.Equal("[]", serializer.Serialize(new CustomReadOnlyList<int>(new int[0])));
        }
    }
}

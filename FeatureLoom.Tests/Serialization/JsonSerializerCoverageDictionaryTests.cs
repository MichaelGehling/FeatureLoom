using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Covers the dictionary writers (IDictionary and IReadOnlyDictionary-only shapes) and all key
    /// writers incl. the "with copy" variants that are needed when the written key becomes part of a
    /// JSONPath reference, plus the numeric enum conversion used for enum values and keys.
    /// </summary>
    public class JsonSerializerCoverageDictionaryTests
    {
        public class Holder { public int Value; }

        public sealed class ReadOnlyDict<K, V> : IReadOnlyDictionary<K, V>
        {
            private readonly List<KeyValuePair<K, V>> pairs = new List<KeyValuePair<K, V>>();
            public ReadOnlyDict(params (K key, V value)[] items) { foreach (var (k, v) in items) pairs.Add(new KeyValuePair<K, V>(k, v)); }
            public V this[K key] => pairs.First(p => Equals(p.Key, key)).Value;
            public IEnumerable<K> Keys => pairs.Select(p => p.Key);
            public IEnumerable<V> Values => pairs.Select(p => p.Value);
            public int Count => pairs.Count;
            public bool ContainsKey(K key) => pairs.Any(p => Equals(p.Key, key));
            public IEnumerator<KeyValuePair<K, V>> GetEnumerator() => pairs.GetEnumerator();
            public bool TryGetValue(K key, out V value)
            {
                foreach (var p in pairs) if (Equals(p.Key, key)) { value = p.Value; return true; }
                value = default;
                return false;
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private static JsonSerializer JsonPathRefSerializer(bool enumAsString = false) => new JsonSerializer(new JsonSerializer.Settings
        {
            referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef,
            referenceFormat = JsonSerializer.ReferenceFormat.JsonPath,
            typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo,
            enumAsString = enumAsString
        });

        private static JsonDeserializer RefDeserializer() => new JsonDeserializer(new JsonDeserializer.Settings
        {
            referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault,
            rethrowExceptions = false,
            logCatchedExceptions = false
        });

        private static JsonSerializer PlainSerializer(bool enumAsString = false) => new JsonSerializer(new JsonSerializer.Settings
        {
            typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo,
            enumAsString = enumAsString
        });

        /// <summary>
        /// The second key refers to the value of the first one, so its $ref must contain the first
        /// key exactly as written, which verifies the copied key bytes.
        /// </summary>
        private static void AssertKeys<K>(K key1, K key2, string key1Json, string key2Json, bool enumAsString = false)
        {
            var shared = new Holder { Value = 42 };
            string expectedRef = $"{{\"{key1Json}\":{{\"Value\":42}},\"{key2Json}\":{{\"$ref\":\"$.{key1Json}\"}}}}";
            string expectedPlain = $"{{\"{key1Json}\":{{\"Value\":42}},\"{key2Json}\":{{\"Value\":42}}}}";
            string expectedInts = $"{{\"{key1Json}\":1,\"{key2Json}\":2}}";

            var refSerializer = JsonPathRefSerializer(enumAsString);
            var plain = PlainSerializer(enumAsString);

            var dict = new Dictionary<K, Holder> { [key1] = shared, [key2] = shared };
            var roDict = new ReadOnlyDict<K, Holder>((key1, shared), (key2, shared));

            Assert.Equal(expectedRef, refSerializer.Serialize(dict));
            Assert.Equal(expectedRef, refSerializer.Serialize(roDict));
            Assert.Equal(expectedPlain, plain.Serialize(dict));
            Assert.Equal(expectedPlain, plain.Serialize(roDict));

            Assert.Equal(expectedInts, plain.Serialize(new Dictionary<K, int> { [key1] = 1, [key2] = 2 }));
            Assert.Equal(expectedInts, plain.Serialize(new ReadOnlyDict<K, int>((key1, 1), (key2, 2))));
            Assert.Equal(expectedInts, refSerializer.Serialize(new ReadOnlyDict<K, int>((key1, 1), (key2, 2))));
        }

        [Fact] public void StringKeys() => AssertKeys("a", "b\u00e4", "a", "b\u00e4");
        [Fact] public void BoolKeys() => AssertKeys(true, false, "true", "false");
        [Fact] public void CharKeys() => AssertKeys('a', 'z', "a", "z");
        [Fact] public void SByteKeys() => AssertKeys(sbyte.MinValue, sbyte.MaxValue, "-128", "127");
        [Fact] public void ShortKeys() => AssertKeys(short.MinValue, short.MaxValue, "-32768", "32767");
        [Fact] public void IntKeys() => AssertKeys(int.MinValue, int.MaxValue, "-2147483648", "2147483647");
        [Fact] public void LongKeys() => AssertKeys(long.MinValue, long.MaxValue, "-9223372036854775808", "9223372036854775807");
        [Fact] public void ByteKeys() => AssertKeys((byte)0, byte.MaxValue, "0", "255");
        [Fact] public void UShortKeys() => AssertKeys((ushort)0, ushort.MaxValue, "0", "65535");
        [Fact] public void UIntKeys() => AssertKeys(0u, uint.MaxValue, "0", "4294967295");
        [Fact] public void ULongKeys() => AssertKeys(0ul, ulong.MaxValue, "0", "18446744073709551615");
        [Fact] public void FloatKeys() => AssertKeys(-1.5f, 1024f, "-1.5", "1024");
        [Fact] public void DoubleKeys() => AssertKeys(-0.25, 1e300, "-0.25", "1E+300");
        [Fact] public void DecimalKeys() => AssertKeys(-0.5m, 12345678901234567890m, "-0.5", "12345678901234567890");
        [Fact] public void GuidKeys() => AssertKeys(Guid.Empty, new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), "00000000-0000-0000-0000-000000000000", "0f8fad5b-d9cb-469f-a165-70867728950e");
        [Fact] public void DateTimeKeys() => AssertKeys(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime(2021, 6, 7, 8, 9, 10, 11, DateTimeKind.Unspecified), "2020-01-02T03:04:05Z", "2021-06-07T08:09:10.0110000");
        [Fact] public void DateTimeOffsetKeys() => AssertKeys(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero), new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(5.75)), "2020-01-02T03:04:05+00:00", "2020-01-02T03:04:05+05:45");
        [Fact] public void TimeSpanKeys() => AssertKeys(TimeSpan.FromSeconds(1), TimeSpan.FromDays(-2), "00:00:01", "-2.00:00:00");

#if NET6_0_OR_GREATER && !CORE_NETSTANDARD2_0
        [Fact] public void DateOnlyKeys() => AssertKeys(new DateOnly(2020, 1, 2), new DateOnly(1999, 12, 31), "2020-01-02", "1999-12-31");
        [Fact] public void TimeOnlyKeys() => AssertKeys(new TimeOnly(1, 2, 3), new TimeOnly(23, 59, 59, 999), "01:02:03", "23:59:59.9990000");
#endif

        public enum ByteEnum : byte { A = 1, B = 200 }
        public enum SByteEnum : sbyte { A = -1, B = 100 }
        public enum ShortEnum : short { A = -300, B = 300 }
        public enum UShortEnum : ushort { A = 1, B = 60000 }
        public enum IntEnum { A = -5, B = 5 }
        public enum UIntEnum : uint { A = 1, B = uint.MaxValue }
        public enum LongEnum : long { A = long.MinValue, B = 1 }
        public enum ULongEnum : ulong { A = 1, B = ulong.MaxValue }

        [Fact] public void ByteEnumKeys() => AssertKeys(ByteEnum.A, ByteEnum.B, "1", "200");
        [Fact] public void SByteEnumKeys() => AssertKeys(SByteEnum.A, SByteEnum.B, "-1", "100");
        [Fact] public void ShortEnumKeys() => AssertKeys(ShortEnum.A, ShortEnum.B, "-300", "300");
        [Fact] public void UShortEnumKeys() => AssertKeys(UShortEnum.A, UShortEnum.B, "1", "60000");
        [Fact] public void IntEnumKeys() => AssertKeys(IntEnum.A, IntEnum.B, "-5", "5");
        [Fact] public void UIntEnumKeys() => AssertKeys(UIntEnum.A, UIntEnum.B, "1", "4294967295");
        [Fact] public void LongEnumKeys() => AssertKeys(LongEnum.A, LongEnum.B, "-9223372036854775808", "1");
        [Fact] public void ULongEnumKeys() => AssertKeys(ULongEnum.A, ULongEnum.B, "1", "18446744073709551615");
        [Fact] public void EnumKeys_AsString() => AssertKeys(ULongEnum.A, ULongEnum.B, "A", "B", enumAsString: true);

        [Fact]
        public void ReadOnlyDictionary_PolymorphicValues()
        {
            var serializer = new JsonSerializer();
            var dict = new ReadOnlyDict<string, object>(("a", 1), ("b", null), ("c", "x"), ("d", new Holder { Value = 3 }));
            string expected = $"{{\"a\":{{\"$type\":\"{TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(int))}\",\"$value\":1}},\"b\":null,\"c\":{{\"$type\":\"{TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(string))}\",\"$value\":\"x\"}},\"d\":{{\"$type\":\"{TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(Holder))}\",\"Value\":3}}}}";
            Assert.Equal(expected, serializer.Serialize(dict));

            var refSerializer = new JsonSerializer(new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef });
            Assert.Equal(expected, refSerializer.Serialize(dict));
        }

        [Fact]
        public void ReadOnlyDictionary_Empty_And_Indented()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { formatting = JsonSerializer.JsonFormatting.Indented });
            Assert.Equal("{\n  \"a\":1,\n  \"b\":2\n}", serializer.Serialize(new ReadOnlyDict<string, int>(("a", 1), ("b", 2))));
            Assert.Equal("{}", new JsonSerializer().Serialize(new ReadOnlyDict<string, Holder>()));
        }

        [Fact]
        public void ReadOnlyDictionary_ComplexKey_WritesKeyValuePairArray()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo });
            var dict = new ReadOnlyDict<Holder, int>((new Holder { Value = 1 }, 2));
            Assert.Equal("[{\"key\":{\"Value\":1},\"value\":2}]", serializer.Serialize(dict));
        }

        [Fact]
        public void Dictionary_KeyReference_RoundTrips()
        {
            var shared = new Holder { Value = 7 };
            var dict = new Dictionary<string, Holder> { ["ab"] = shared, ["c"] = shared };
            string json = JsonPathRefSerializer().Serialize(dict);
            Assert.Equal("{\"ab\":{\"Value\":7},\"c\":{\"$ref\":\"$.ab\"}}", json);

            Assert.True(RefDeserializer().TryDeserialize(json, out Dictionary<string, Holder> copy), json);
            Assert.Equal(7, copy["c"].Value);
            Assert.Same(copy["ab"], copy["c"]);
        }

        [Fact(Skip = "Open bug C54: $ref \"$.a.b\" written for key \"a.b\" cannot be resolved (TryDeserialize returns false)")]
        public void Dictionary_KeyContainingDot_ReferenceRoundTrips()
        {
            var shared = new Holder { Value = 7 };
            var dict = new Dictionary<string, Holder> { ["a.b"] = shared, ["c"] = shared };
            string json = JsonPathRefSerializer().Serialize(dict);

            Assert.True(RefDeserializer().TryDeserialize(json, out Dictionary<string, Holder> copy), json);
            Assert.Equal(7, copy["c"].Value);
            Assert.Same(copy["a.b"], copy["c"]);
        }

        [Fact(Skip = "Open bug C54: JSONPath refs do not escape dictionary keys containing '.', so different items get the same path")]
        public void Dictionary_KeyContainingDot_AmbiguousReferencePath()
        {
            // "$.a.b" is written for the value of key "a.b" and for the value of key "b" nested in "a".
            var first = new Holder { Value = 1 };
            var second = new Holder { Value = 2 };
            var root = new Dictionary<string, object>
            {
                ["a"] = new Dictionary<string, Holder> { ["b"] = first },
                ["a.b"] = second,
                ["r1"] = first,
                ["r2"] = second,
            };
            string json = JsonPathRefSerializer().Serialize(root);
            var refs = System.Text.RegularExpressions.Regex.Matches(json, "\"\\$ref\":\"([^\"]*)\"");
            Assert.Equal(2, refs.Count);
            Assert.NotEqual(refs[0].Groups[1].Value, refs[1].Groups[1].Value);
        }

        private static void AssertEnumRoundTrip<T>(T value, string expectedJson) where T : struct, Enum
        {
            string json = PlainSerializer().Serialize(value);
            Assert.Equal(expectedJson, json);
            Assert.True(new JsonDeserializer().TryDeserialize(json, out T copy), json);
            Assert.Equal(value, copy);
        }

        [Fact]
        public void Enums_UndefinedValues_RoundTripAsNumbers()
        {
            AssertEnumRoundTrip((ByteEnum)7, "7");
            AssertEnumRoundTrip((SByteEnum)(-7), "-7");
            AssertEnumRoundTrip((ShortEnum)(-7), "-7");
            AssertEnumRoundTrip((UShortEnum)7, "7");
            AssertEnumRoundTrip((IntEnum)7, "7");
            AssertEnumRoundTrip((UIntEnum)7, "7");
            AssertEnumRoundTrip((LongEnum)7, "7");
            AssertEnumRoundTrip((ULongEnum)7, "7");
            AssertEnumRoundTrip((ULongEnum)(ulong.MaxValue - 1), "18446744073709551614");
        }

        [Theory]
        [InlineData(typeof(ByteEnum), "256")]
        [InlineData(typeof(ByteEnum), "-1")]
        [InlineData(typeof(SByteEnum), "128")]
        [InlineData(typeof(ShortEnum), "40000")]
        [InlineData(typeof(UShortEnum), "-1")]
        [InlineData(typeof(UIntEnum), "-1")]
        [InlineData(typeof(UIntEnum), "4294967296")]
        public void Enums_OutOfRangeNumbers_AreRejected(Type enumType, string json)
        {
            TestHelper.PrepareTestContext();
            var deserializer = new JsonDeserializer();
            bool ok;
            if (enumType == typeof(ByteEnum)) ok = deserializer.TryDeserialize(json, out ByteEnum _);
            else if (enumType == typeof(SByteEnum)) ok = deserializer.TryDeserialize(json, out SByteEnum _);
            else if (enumType == typeof(ShortEnum)) ok = deserializer.TryDeserialize(json, out ShortEnum _);
            else if (enumType == typeof(UShortEnum)) ok = deserializer.TryDeserialize(json, out UShortEnum _);
            else ok = deserializer.TryDeserialize(json, out UIntEnum _);
            Assert.False(ok, json);
        }
    }
}

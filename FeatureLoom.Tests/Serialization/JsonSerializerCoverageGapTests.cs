using FeatureLoom.Collections;
using System;
using System.Collections;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Coverage tests for serializer paths: raw JSON with non-ASCII content, the complete custom writer
    /// APIs, dynamic field names and dictionary keys used as item names for JSONPath references.
    /// </summary>
    public class JsonSerializerCoverageGapTests
    {
        private class Marker { }

        private class Node
        {
            public int V;
        }

        private class DynamicHolder
        {
            public Node Shared;
        }

        private struct NodeBox
        {
            public Node N;
        }

        /// <summary>Minimal read-only dictionary that is no <see cref="IDictionary{TKey, TValue}"/>.</summary>
        private class ReadOnlyMap : IReadOnlyDictionary<string, NodeBox>
        {
            readonly Dictionary<string, NodeBox> inner = new Dictionary<string, NodeBox>();

            public void Add(string key, NodeBox value) => inner.Add(key, value);
            public NodeBox this[string key] => inner[key];
            public IEnumerable<string> Keys => inner.Keys;
            public IEnumerable<NodeBox> Values => inner.Values;
            public int Count => inner.Count;
            public bool ContainsKey(string key) => inner.ContainsKey(key);
            public bool TryGetValue(string key, out NodeBox value) => inner.TryGetValue(key, out value);
            public Dictionary<string, NodeBox>.Enumerator GetEnumerator() => inner.GetEnumerator();
            IEnumerator<KeyValuePair<string, NodeBox>> IEnumerable<KeyValuePair<string, NodeBox>>.GetEnumerator() => inner.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
        }

        private static JsonSerializer.Settings RefSettings() => new JsonSerializer.Settings
        {
            referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef,
            referenceFormat = JsonSerializer.ReferenceFormat.JsonPath
        };

        [Theory]
        [InlineData("\"\u00e9\"")]
        [InlineData("\"\u20ac\"")]
        [InlineData("\"\ud83d\ude00\"")]
        [InlineData("\"a\u00e9\u20ac\ud83d\ude00b\"")]
        [InlineData("\"long ascii run with \u00e9 and \u20ac and more text \ud83d\ude00 at the end\"")]
        public void RawJsonFragment_WithNonAsciiText_IsWrittenAsUtf8(string json)
        {
            var serializer = new JsonSerializer();

            Assert.Equal(json, serializer.Serialize(new JsonFragment(json)));
            using var stream = new System.IO.MemoryStream();
            serializer.Serialize(stream, new JsonFragment(json));
            Assert.Equal(json, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        }

        [Theory]
        [InlineData("\"", 0xD800, "\"")]
        [InlineData("\"", 0xDC00, "x\"")]
        [InlineData("\"x", 0xD800, "")]
        public void RawJsonFragment_WithLoneSurrogate_Throws(string prefix, int surrogate, string suffix)
        {
            // Built in code, because xUnit does not preserve lone surrogates in inline data.
            string json = prefix + (char)surrogate + suffix;
            var serializer = new JsonSerializer();

            Assert.Throws<ArgumentException>(() => serializer.Serialize(new JsonFragment(json)));
        }

        [Fact]
        public void ValueWriteApi_WritesAllValueKinds()
        {
            var guid = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
            var date = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            string[] expected =
            {
                "null", "true", "-5000000000", "18000000000000000000", "2.5", "1.5", "1.25",
                "\"0f8fad5b-d9cb-469f-a165-70867728950e\"", "\"2024-01-02T03:04:05Z\"",
                "[1]", "[2]", "3", "\"seg\""
            };

            for (int i = 0; i < expected.Length; i++)
            {
                int index = i;
                var settings = new JsonSerializer.Settings();
                settings.ConfigureType<Marker>(ts => ts.SetCustomTypeWriter(prep => prep.PrepareValueWriter<Marker>((value, item) =>
                {
                    switch (index)
                    {
                        case 0: value.WriteNull(); break;
                        case 1: value.WriteBool(true); break;
                        case 2: value.WriteLong(-5000000000L); break;
                        case 3: value.WriteUlong(18000000000000000000ul); break;
                        case 4: value.WriteDouble(2.5); break;
                        case 5: value.WriteFloat(1.5f); break;
                        case 6: value.WriteDecimal(1.25m); break;
                        case 7: value.WriteGuid(guid); break;
                        case 8: value.WriteDateTime(date); break;
                        case 9: value.WriteRawJson("[1]"); break;
                        case 10: value.WriteRawJson(new JsonFragment("[2]")); break;
                        case 11: value.WriteRawJson(new TextSegment("x3x", 1, 1)); break;
                        case 12: value.WriteString(new TextSegment("xsegx", 1, 3)); break;
                    }
                })));

                Assert.Equal(expected[i], new JsonSerializer(settings).Serialize(new Marker()));
            }
        }

#if !CORE_NETSTANDARD2_0
        [Fact]
        public void ValueWriteApi_WritesRawJsonFromSpan()
        {
            var settings = new JsonSerializer.Settings();
            settings.ConfigureType<Marker>(ts => ts.SetCustomTypeWriter(prep => prep.PrepareValueWriter<Marker>((value, item) =>
                value.WriteRawJson("x[4]x".AsSpan(1, 3)))));

            Assert.Equal("[4]", new JsonSerializer(settings).Serialize(new Marker()));
        }
#endif

        [Fact]
        public void RawWriteApi_WritesAllValueKinds()
        {
            var guid = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
            var date = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var settings = new JsonSerializer.Settings();
            settings.ConfigureType<Marker>(ts => ts.SetCustomTypeWriter(prep => prep.PrepareRawWriter<Marker>((raw, item) =>
            {
                raw.OpenObject();
                raw.WriteFieldName("a"); raw.OpenArray();
                raw.WriteNull(); raw.WriteComma();
                raw.WriteString("s"); raw.WriteComma();
                raw.WriteString(new TextSegment("xtx", 1, 1)); raw.WriteComma();
                raw.WriteBool(false); raw.WriteComma();
                raw.WriteInt(-1); raw.WriteComma();
                raw.WriteUint(4000000000u); raw.WriteComma();
                raw.WriteLong(-5000000000L); raw.WriteComma();
                raw.WriteUlong(18000000000000000000ul); raw.WriteComma();
                raw.WriteShort(-2); raw.WriteComma();
                raw.WriteUshort(60000); raw.WriteComma();
                raw.WriteByte(200); raw.WriteComma();
                raw.WriteSbyte(-3); raw.WriteComma();
                raw.WriteDouble(2.5); raw.WriteComma();
                raw.WriteFloat(1.5f); raw.WriteComma();
                raw.WriteDecimal(1.25m); raw.WriteComma();
                raw.WriteGuid(guid); raw.WriteComma();
                raw.WriteDateTime(date); raw.WriteComma();
                raw.WriteRawJson("1"); raw.WriteComma();
                raw.WriteRawJson(new JsonFragment("2"));
                raw.CloseArray(); raw.WriteComma();
                raw.WriteFieldName(new TextSegment("xbx", 1, 1)); raw.WriteInt(1); raw.WriteComma();
                raw.WriteString("c"); raw.WriteColon(); raw.WriteInt(2);
                raw.CloseObject();
            })));

            Assert.Equal(
                "{\"a\":[null,\"s\",\"t\",false,-1,4000000000,-5000000000,18000000000000000000,-2,60000,200,-3,2.5,1.5,1.25," +
                "\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"2024-01-02T03:04:05Z\",1,2],\"b\":1,\"c\":2}",
                new JsonSerializer(settings).Serialize(new Marker()));
        }

#if !CORE_NETSTANDARD2_0
        [Fact]
        public void RawWriteApi_WritesFieldNameAndStringFromSpan()
        {
            var settings = new JsonSerializer.Settings();
            settings.ConfigureType<Marker>(ts => ts.SetCustomTypeWriter(prep => prep.PrepareRawWriter<Marker>((raw, item) =>
            {
                raw.OpenObject();
                raw.WriteFieldName("xax".AsSpan(1, 1));
                raw.WriteString("xvx".AsSpan(1, 1));
                raw.CloseObject();
            })));

            Assert.Equal("{\"a\":\"v\"}", new JsonSerializer(settings).Serialize(new Marker()));
        }
#endif

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DynamicFields_WithAllNameKinds_WriteNamesAndUseThemForRefPaths(bool withRefs)
        {
            var settings = withRefs ? RefSettings() : new JsonSerializer.Settings();
            settings.ConfigureType<DynamicHolder>(ts => ts.SetCustomTypeWriter(prep => prep.PrepareObjectWriter<DynamicHolder>(obj => obj
                .AddDynamicFields((dyn, h) =>
                {
                    dyn.WriteField("a", h.Shared);
                    dyn.WriteField(new TextSegment("xbx", 1, 1), h.Shared);
#if !CORE_NETSTANDARD2_0
                    dyn.WriteField("xcx".AsSpan(1, 1), h.Shared);
#else
                    dyn.WriteField("c", h.Shared);
#endif
                }))));

            var json = new JsonSerializer(settings).Serialize(new DynamicHolder { Shared = new Node { V = 1 } });

            if (withRefs) Assert.Equal("{\"a\":{\"V\":1},\"b\":{\"$ref\":\"$.a\"},\"c\":{\"$ref\":\"$.a\"}}", json);
            else Assert.Equal("{\"a\":{\"V\":1},\"b\":{\"V\":1},\"c\":{\"V\":1}}", json);
        }

        [Fact]
        public void DictionaryKeyFormatters_UseFormattedKeysForRefPaths()
        {
            var shared = new Node { V = 1 };
            var dict = new Dictionary<int, Node> { [1] = shared, [2] = shared };

            var viaString = RefSettings();
            viaString.ConfigureType<Dictionary<int, Node>>(t => t.ConfigureKey<int>(k => "k" + k));
            Assert.Equal("{\"k1\":{\"V\":1},\"k2\":{\"$ref\":\"$.k1\"}}", new JsonSerializer(viaString).Serialize(dict));

            var viaTextSegment = RefSettings();
            viaTextSegment.ConfigureType<Dictionary<int, Node>>(t => t.ConfigureKey<int>(k => new TextSegment("t" + k)));
            Assert.Equal("{\"t1\":{\"V\":1},\"t2\":{\"$ref\":\"$.t1\"}}", new JsonSerializer(viaTextSegment).Serialize(dict));

#if !CORE_NETSTANDARD2_0
            var viaSpan = RefSettings();
            viaSpan.ConfigureType<Dictionary<int, Node>>(t => t.ConfigureKey<int>((JsonSerializer.KeyToSpan<int>)(k => ("s" + k).AsSpan())));
            Assert.Equal("{\"s1\":{\"V\":1},\"s2\":{\"$ref\":\"$.s1\"}}", new JsonSerializer(viaSpan).Serialize(dict));
#endif
        }

        [Fact]
        public void ReadOnlyDictionaryWithStructValues_UsesKeysForRefPaths()
        {
            var shared = new Node { V = 1 };
            var map = new ReadOnlyMap();
            map.Add("a", new NodeBox { N = shared });
            map.Add("b", new NodeBox { N = shared });

            Assert.Equal("{\"a\":{\"N\":{\"V\":1}},\"b\":{\"N\":{\"$ref\":\"$.a.N\"}}}", new JsonSerializer(RefSettings()).Serialize(map));
        }
    }
}

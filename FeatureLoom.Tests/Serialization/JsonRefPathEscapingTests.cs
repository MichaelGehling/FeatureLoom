using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// JSONPath reference values for names that are ambiguous in the dot notation (containing '.' or '[',
    /// or empty) are written as quoted segments ['name'] with doubled single quotes (C54), and names that
    /// need JSON escaping are written in their escaped form, so the $ref string stays valid JSON.
    /// </summary>
    public class JsonRefPathEscapingTests
    {
        public class Holder { public int Value; }

        public class Node
        {
            public Holder A;
            public Holder B;
        }

        private static JsonSerializer.Settings RefWriteSettings() => new JsonSerializer.Settings
        {
            referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef,
            referenceFormat = JsonSerializer.ReferenceFormat.JsonPath,
            typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo
        };

        private static JsonDeserializer.Settings RefReadSettings() => new JsonDeserializer.Settings
        {
            referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault,
            rethrowExceptions = false,
            logCatchedExceptions = false
        };

        private static string RefValue(string json)
        {
            var match = System.Text.RegularExpressions.Regex.Match(json, "\"\\$ref\":\"((?:[^\"\\\\]|\\\\.)*)\"");
            Assert.True(match.Success, json);
            return match.Groups[1].Value;
        }

        [Theory]
        [InlineData("a.b", "$['a.b']")]
        [InlineData("a.", "$['a.']")]
        [InlineData(".", "$['.']")]
        [InlineData("[a", "$['[a']")]
        [InlineData("[0]", "$['[0]']")]
        [InlineData("a[1]", "$['a[1]']")]
        [InlineData("", "$['']")]
        [InlineData("it's.x", "$['it''s.x']")]
        [InlineData("''.", "$['''''.']")]
        [InlineData("a]b", "$.a]b")]
        [InlineData("it's", "$.it's")]
        [InlineData("['x']", "$['[''x'']']")]
        public void DictionaryKey_RefPathIsQuotedWhenAmbiguous_AndRoundTrips(string key, string expectedRef)
        {
            var shared = new Holder { Value = 7 };
            var dict = new Dictionary<string, Holder> { [key] = shared, ["ref"] = shared };
            string json = new JsonSerializer(RefWriteSettings()).Serialize(dict);

            Assert.Equal(expectedRef, RefValue(json));
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, Holder> copy), json);
            Assert.Equal(7, copy["ref"].Value);
            Assert.Same(copy[key], copy["ref"]);
        }

        [Fact]
        public void QuotedSegment_FollowedByIndexAndField_RoundTrips()
        {
            var shared = new Holder { Value = 3 };
            var root = new Dictionary<string, object>
            {
                ["a.b"] = new List<Node> { new Node(), new Node { A = shared } },
                ["ref"] = shared
            };
            string json = new JsonSerializer(RefWriteSettings()).Serialize(root);

            Assert.Equal("$['a.b'][1].A", RefValue(json));
            // An unresolvable $ref makes the read fail, so success proves the path was resolved.
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, object> _), json);
        }

        [Fact]
        public void QuotedSegmentAndDotNotation_ResolveToDifferentItems()
        {
            // "$['a.b']" is the value of key "a.b", "$.a.b" is the value of key "b" nested in "a".
            string json = "{\"a.b\":{\"Value\":1},\"a\":{\"b\":{\"Value\":2}}," +
                          "\"r1\":{\"$ref\":\"$['a.b']\"},\"r2\":{\"$ref\":\"$.a.b\"}}";

            var deserializer = new JsonDeserializer(RefReadSettings());
            Assert.True(deserializer.TryDeserialize(json, out Dictionary<string, object> copy), json);
            var r1 = (Dictionary<string, object>)copy["r1"];
            var r2 = (Dictionary<string, object>)copy["r2"];
            Assert.Same(copy["a.b"], r1);
            Assert.Same(((Dictionary<string, object>)copy["a"])["b"], r2);
        }

        [Fact]
        public void IndexNotation_IsNotQuoted()
        {
            var shared = new Holder { Value = 1 };
            string json = new JsonSerializer(RefWriteSettings()).Serialize(new List<Holder> { shared, shared });

            Assert.Equal("$[0]", RefValue(json));
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out List<Holder> copy), json);
            Assert.Same(copy[0], copy[1]);
        }

        [Theory]
        [InlineData("$['a")]
        [InlineData("$['a'")]
        [InlineData("$['a'x]")]
        [InlineData("$['a']x")]
        [InlineData("$['a'].")]
        public void MalformedQuotedSegment_FailsToResolve(string refValue)
        {
            string json = "{\"a\":{\"Value\":1},\"r\":{\"$ref\":\"" + refValue + "\"}}";
            Assert.False(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, Holder> _), json);
        }

        [Theory]
        [InlineData("x.y", "$['x.y']")]
        [InlineData("[z", "$['[z']")]
        [InlineData("q\"x", "$.q\\\"x")]
        [InlineData("back\\slash.dot", "$['back\\\\slash.dot']")]
        public void OverriddenMemberName_RefPathIsEscapedAndQuoted_AndRoundTrips(string name, string expectedRef)
        {
            var writeSettings = RefWriteSettings();
            writeSettings.ConfigureType<Node>(t => t.ConfigureMember<Holder>(nameof(Node.A), m => m.OverrideName(name)));
            var readSettings = RefReadSettings();
            readSettings.ConfigureType<Node>(t => t.ConfigureMember<Holder>(nameof(Node.A), m => m.OverrideName(name)));

            var shared = new Holder { Value = 5 };
            string json = new JsonSerializer(writeSettings).Serialize(new Node { A = shared, B = shared });

            Assert.Equal(expectedRef, RefValue(json));
            Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out Node copy), json);
            Assert.Equal(5, copy.A.Value);
            Assert.Same(copy.A, copy.B);
        }

        public class Bag
        {
            public Dictionary<string, Holder> Extras = new Dictionary<string, Holder>();
        }

        [Theory]
        [InlineData("plain", "$.plain")]
        [InlineData("a.b", "$['a.b']")]
        [InlineData("q\"x", "$.q\\\"x")]
        public void CustomWriterDynamicField_RefPathUsesEscapedName_AndRoundTrips(string name, string expectedRef)
        {
            var writeSettings = RefWriteSettings();
            writeSettings.ConfigureType<Bag>(t => t.SetCustomTypeWriter(prep =>
                prep.PrepareObjectWriter<Bag>(o => o
                    .AddDynamicFields((dyn, b) => { foreach (var kv in b.Extras) dyn.WriteField(kv.Key, kv.Value); }))));

            var shared = new Holder { Value = 9 };
            var bag = new Bag();
            bag.Extras[name] = shared;
            bag.Extras["ref"] = shared;
            string json = new JsonSerializer(writeSettings).Serialize(bag);

            Assert.Equal(expectedRef, RefValue(json));
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, Holder> copy), json);
            Assert.Same(copy[name], copy["ref"]);
        }

        [Fact]
        public void CustomWriterDynamicField_WithoutReferences_WritesSameJson()
        {
            var settings = new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo };
            settings.ConfigureType<Bag>(t => t.SetCustomTypeWriter(prep =>
                prep.PrepareObjectWriter<Bag>(o => o
                    .AddDynamicFields((dyn, b) => { foreach (var kv in b.Extras) dyn.WriteField(kv.Key, kv.Value); }))));

            var bag = new Bag();
            bag.Extras["q\"x"] = new Holder { Value = 1 };
            Assert.Equal("{\"q\\\"x\":{\"Value\":1}}", new JsonSerializer(settings).Serialize(bag));
        }

        [Fact]
        public void RawWriterFieldName_IsEscaped()
        {
            var settings = new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo };
            settings.ConfigureType<Holder>(t => t.SetCustomTypeWriter(prep =>
                prep.PrepareRawWriter<Holder>((raw, h) =>
                {
                    raw.OpenObject();
                    raw.WriteFieldName("a\"b\\c\n");
                    raw.WriteInt(h.Value);
                    raw.WriteComma();
                    raw.WriteFieldName(new FeatureLoom.Collections.TextSegment("xq\"y", 1, 2));
                    raw.WriteInt(h.Value);
                    raw.CloseObject();
                })));

            string json = new JsonSerializer(settings).Serialize(new Holder { Value = 4 });
            Assert.Equal("{\"a\\\"b\\\\c\\n\":4,\"q\\\"\":4}", json);
            Assert.True(new JsonDeserializer().TryDeserialize(json, out Dictionary<string, int> copy), json);
            Assert.Equal(4, copy["a\"b\\c\n"]);
            Assert.Equal(4, copy["q\""]);
        }

        public class Pair
        {
            public Holder X;
            public Holder Y;
        }

        public class PairWrapper
        {
            public Pair P;
        }

        public static IEnumerable<object[]> CustomPairWriters()
        {
            yield return new object[] { "AddField", "$.P.A" };
            yield return new object[] { "AddObject", "$.P.N.A" };
            yield return new object[] { "AddDynamicObject", "$.P.D.A" };
            yield return new object[] { "AddArray", "$.P.L[1]" };
            yield return new object[] { "AddArrayOfObjects", "$.P.L[1].A" };
            yield return new object[] { "PrepareArrayWriter", "$.P[0]" };
            yield return new object[] { "PrepareArrayWriterOfObjects", "$.P[0].A" };
        }

        private static void ConfigurePairWriter(JsonSerializer.Settings settings, string variant)
        {
            settings.ConfigureType<Pair>(t => t.SetCustomTypeWriter(prep => variant switch
            {
                "AddField" => prep.PrepareObjectWriter<Pair>(o => o.AddField("A", p => p.X).AddField("B", p => p.Y)),
                "AddObject" => prep.PrepareObjectWriter<Pair>(o => o.AddObject("N", p => p, n => n.AddField("A", p => p.X)).AddField("B", p => p.Y)),
                "AddDynamicObject" => prep.PrepareObjectWriter<Pair>(o => o.AddDynamicObject("D", p => p, (dyn, p) => dyn.WriteField("A", p.X)).AddField("B", p => p.Y)),
                "AddArray" => prep.PrepareObjectWriter<Pair>(o => o.AddArray("L", p => new[] { new Holder(), p.X }).AddField("B", p => p.Y)),
                "AddArrayOfObjects" => prep.PrepareObjectWriter<Pair>(o => o.AddArray("L", p => new[] { new Pair(), p }, n => n.AddField("A", p => p.X)).AddField("B", p => p.Y)),
                "PrepareArrayWriter" => prep.PrepareArrayWriter<Pair, Holder>(p => new[] { p.X, p.Y }),
                "PrepareArrayWriterOfObjects" => prep.PrepareArrayWriter<Pair, Pair>(p => new[] { p, p }, n => n.AddField("A", p => p.X)),
                _ => throw new System.ArgumentException(variant)
            }));
        }

        [Theory]
        [MemberData(nameof(CustomPairWriters))]
        public void CustomWriterBuilders_ProvideRefPathNames_AndRoundTrip(string variant, string expectedRef)
        {
            var settings = RefWriteSettings();
            ConfigurePairWriter(settings, variant);

            var shared = new Holder { Value = 6 };
            string json = new JsonSerializer(settings).Serialize(new PairWrapper { P = new Pair { X = shared, Y = shared } });

            Assert.Equal(expectedRef, RefValue(json));
            // An unresolvable $ref makes the read fail, so success proves the path was resolved.
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, object> _), json);
        }

        [Theory]
        [MemberData(nameof(CustomPairWriters))]
        public void CustomWriterBuilders_WithoutReferences_WriteSameJson(string variant, string _)
        {
            var refSettings = RefWriteSettings();
            refSettings.referenceCheck = JsonSerializer.ReferenceCheck.OnLoopReplaceByRef;
            ConfigurePairWriter(refSettings, variant);
            var plainSettings = new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo };
            ConfigurePairWriter(plainSettings, variant);

            // Distinct instances, so no ref is written and the tracked path segments must not change the output.
            var value = new PairWrapper { P = new Pair { X = new Holder { Value = 1 }, Y = new Holder { Value = 2 } } };
            Assert.Equal(new JsonSerializer(plainSettings).Serialize(value), new JsonSerializer(refSettings).Serialize(value));
        }

        [Fact]
        public void CustomWriterWithoutItemNames_JsonPathRef_ThrowsClearly()
        {
            var settings = RefWriteSettings();
            settings.ConfigureType<Pair>(t => t.SetCustomTypeWriter(prep =>
            {
                var writeHolder = prep.PrepareTypeWriter<Holder>();
                return prep.PrepareRawWriter<Pair>((raw, p) =>
                {
                    raw.OpenObject();
                    raw.WriteFieldName("A");
                    writeHolder(p.X);
                    raw.WriteComma();
                    raw.WriteFieldName("B");
                    writeHolder(p.Y);
                    raw.CloseObject();
                });
            }));

            var shared = new Holder { Value = 6 };
            var serializer = new JsonSerializer(settings);
            var ex = Assert.ThrowsAny<System.Exception>(() => serializer.Serialize(new PairWrapper { P = new Pair { X = shared, Y = shared } }));
            Assert.Contains("item name", (ex.InnerException ?? ex).Message);

            // The serializer stays usable afterwards, also for refs (the item info chain of the failed run must not leak).
            Assert.Equal("{\"P\":null}", serializer.Serialize(new PairWrapper()));
            string json = serializer.Serialize(new Node { A = shared, B = shared });
            Assert.Equal("$.A", RefValue(json));
        }

        public struct HolderStruct
        {
            public Holder H;
        }

        public class StructMembers
        {
            public HolderStruct S;
            public KeyValuePair<string, Holder> P;
            public Holder Last;
        }

        [Fact]
        public void StructMember_RefPathContainsMemberName_AndRoundTrips()
        {
            var shared = new Holder { Value = 2 };
            var serializer = new JsonSerializer(RefWriteSettings());
            var deserializer = new JsonDeserializer(RefReadSettings());

            string json = serializer.Serialize(new StructMembers { S = new HolderStruct { H = shared }, Last = shared });
            Assert.Equal("$.S.H", RefValue(json));
            Assert.True(deserializer.TryDeserialize(json, out StructMembers copy), json);
            Assert.Same(copy.S.H, copy.Last);

            json = serializer.Serialize(new StructMembers { P = new KeyValuePair<string, Holder>("k", shared), Last = shared });
            Assert.Contains("\"$ref\":\"$.P.", json);
            Assert.True(deserializer.TryDeserialize(json, out copy), json);
            Assert.Same(copy.P.Value, copy.Last);
        }

        public class ClassKey
        {
            public int Id;
        }

        [Fact]
        public void ClassKeyDictionaryOfStructs_RefPathResolves()
        {
            var shared = new Holder { Value = 2 };
            var root = new Dictionary<string, object>
            {
                ["D"] = new Dictionary<ClassKey, HolderStruct> { [new ClassKey { Id = 1 }] = new HolderStruct { H = shared } },
                ["Last"] = shared
            };
            string json = new JsonSerializer(RefWriteSettings()).Serialize(root);

            Assert.StartsWith("$.D[0].", RefValue(json));
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, object> _), json);
        }

        [Fact]
        public void DictionaryOfStructs_RefPathContainsKey_AndRoundTrips()
        {
            var shared = new Holder { Value = 8 };
            var dict = new Dictionary<string, HolderStruct>
            {
                ["k.1"] = new HolderStruct { H = shared },
                ["k2"] = new HolderStruct { H = shared }
            };
            string json = new JsonSerializer(RefWriteSettings()).Serialize(dict);

            Assert.Equal("$['k.1'].H", RefValue(json));
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out Dictionary<string, HolderStruct> copy), json);
            Assert.Same(copy["k.1"].H, copy["k2"].H);
        }

        [Fact]
        public void ListOfStructs_RefPathContainsIndex_AndRoundTrips()
        {
            var shared = new Holder { Value = 8 };
            var list = new List<HolderStruct> { new HolderStruct { H = shared }, new HolderStruct { H = shared } };
            string json = new JsonSerializer(RefWriteSettings()).Serialize(list);

            Assert.Equal("$[0].H", RefValue(json));
            Assert.True(new JsonDeserializer(RefReadSettings()).TryDeserialize(json, out List<HolderStruct> copy), json);
            Assert.Same(copy[0].H, copy[1].H);
        }

        [Fact]
        public void OtherStructCollections_RefPathContainsIndex_AndResolve()
        {
            var shared = new Holder { Value = 8 };
            var a = new HolderStruct { H = shared };
            var serializer = new JsonSerializer(RefWriteSettings());
            var deserializer = new JsonDeserializer(RefReadSettings());

            string json = serializer.Serialize(new[] { a, a });
            Assert.Equal("$[0].H", RefValue(json));
            Assert.True(deserializer.TryDeserialize(json, out HolderStruct[] arrayCopy), json);
            Assert.Same(arrayCopy[0].H, arrayCopy[1].H);

            json = serializer.Serialize(new Queue<HolderStruct>(new[] { a, a }));
            Assert.Equal("$[0].H", RefValue(json));
            Assert.True(deserializer.TryDeserialize(json, out List<HolderStruct> queueCopy), json);
            Assert.Same(queueCopy[0].H, queueCopy[1].H);

            json = serializer.Serialize(new HolderStruct[,] { { a, a } });
            Assert.Equal("$[0][0].H", RefValue(json));
            Assert.True(deserializer.TryDeserialize(json, out HolderStruct[][] multiCopy), json);
            Assert.Same(multiCopy[0][0].H, multiCopy[0][1].H);
        }

        [Fact]
        public void MultiDimArray_RefPathHasOneIndexPerDimension_AndResolves()
        {
            var shared = new Holder { Value = 4 };
            var array = new Holder[2, 2, 2];
            array[0, 1, 1] = shared;
            array[1, 0, 1] = new Holder { Value = 5 };
            array[1, 1, 0] = shared;
            string json = new JsonSerializer(RefWriteSettings()).Serialize(array);

            Assert.Equal("$[0][1][1]", RefValue(json));
            var deserializer = new JsonDeserializer(RefReadSettings());
            Assert.True(deserializer.TryDeserialize(json, out Holder[,,] copy), json);
            Assert.Equal(4, copy[0, 1, 1].Value);
            Assert.Same(copy[0, 1, 1], copy[1, 1, 0]);
            Assert.True(deserializer.TryDeserialize(json, out Holder[][][] jaggedCopy), json);
            Assert.Same(jaggedCopy[0][1][1], jaggedCopy[1][1][0]);
        }
    }
}

using FeatureLoom.Collections;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using static FeatureLoom.Serialization.JsonDeserializerCoverageHelpers;

#pragma warning disable CS0649 // Fields are only assigned by the deserializer.

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Coverage tests for reader paths that are only taken for specific member kinds (readonly fields,
    /// struct members, properties), nullable segment types, enum and dictionary error paths and
    /// multi-option type mappings.
    /// </summary>
    public class JsonDeserializerCoverageGapTests
    {
        public class ReadonlyFieldsClass
        {
            public readonly uint U;
            public readonly long L;
            public readonly ulong UL;
            public readonly float F;
            public readonly double D;
            public readonly bool B;
            public readonly Guid G;
            public readonly object O;
            public readonly string S;
        }

        public struct ReadonlyFieldsStruct
        {
            public readonly object O;
            public readonly string S;
            public readonly int I;
        }

        public struct MutableStruct
        {
            public object O;
            public int I;
        }

        public struct PropertyStruct
        {
            public Holder Inner { get; set; }
            public List<int> List { get; set; }
            public uint U { get; set; }
            public long L { get; set; }
            public ulong UL { get; set; }
            public float F { get; set; }
            public double D { get; set; }
            public bool B { get; set; }
            public Guid G { get; set; }
            public object O { get; set; }
            public string S { get; set; }
        }

        public class PropertyClass
        {
            public Holder Inner { get; set; } = new Holder { A = 99 };
            public List<int> List { get; set; } = new List<int> { 99 };
            public uint U { get; set; }
            public long L { get; set; }
            public ulong UL { get; set; }
            public float F { get; set; }
            public double D { get; set; }
            public bool B { get; set; }
            public Guid G { get; set; }
            public object O { get; set; }
            public string S { get; set; }
        }

        public class Holder
        {
            public int A;
        }

        public enum ByteEnum : byte { A = 1, B = 2 }

        public class OptionWithPropsA
        {
            public int PropA { get; set; }
        }

        public class OptionWithPropsB
        {
            public string PropB { get; set; }
        }

        public class OptionWithFieldC
        {
            public int FieldC;
        }

        static readonly Guid TestGuid = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");

        const string AllMembersJson =
            "{\"U\":4000000000,\"L\":-5000000000,\"UL\":18000000000000000000,\"F\":1.5,\"D\":2.25,\"B\":true," +
            "\"G\":\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"O\":\"obj\",\"S\":\"str\"}";

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ReadonlyFieldsOfClass_AreSetForAllTypes(bool useStringCache)
        {
            var deserializer = Create(configure: s => s.useStringCache = useStringCache);

            Assert.True(deserializer.TryDeserialize(AllMembersJson, out ReadonlyFieldsClass value));

            Assert.Equal(4000000000u, value.U);
            Assert.Equal(-5000000000L, value.L);
            Assert.Equal(18000000000000000000ul, value.UL);
            Assert.Equal(1.5f, value.F);
            Assert.Equal(2.25, value.D);
            Assert.True(value.B);
            Assert.Equal(TestGuid, value.G);
            Assert.Equal("obj", value.O);
            Assert.Equal("str", value.S);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ReadonlyFieldsOfStruct_AreSet(bool useStringCache)
        {
            var deserializer = Create(configure: s => s.useStringCache = useStringCache);

            Assert.True(deserializer.TryDeserialize("{\"O\":{\"x\":1},\"S\":\"str\",\"I\":7}", out ReadonlyFieldsStruct value));

            var dict = Assert.IsType<Dictionary<string, object>>(value.O);
            Assert.Equal(1, dict["x"]);
            Assert.Equal("str", value.S);
            Assert.Equal(7, value.I);
        }

        [Fact]
        public void ObjectFieldOfStruct_IsSet()
        {
            var deserializer = Create();

            Assert.True(deserializer.TryDeserialize("{\"O\":[1,2],\"I\":3}", out MutableStruct value));

            Assert.Equal(new[] { 1, 2 }, Assert.IsType<int[]>(value.O));
            Assert.Equal(3, value.I);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PropertiesOfStruct_AreSetForAllTypes(bool useStringCache)
        {
            var deserializer = Create(configure: s =>
            {
                s.useStringCache = useStringCache;
                s.dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties;
            });
            string json = AllMembersJson.Insert(1, "\"Inner\":{\"A\":4},\"List\":[1,2],");

            Assert.True(deserializer.TryDeserialize(json, out PropertyStruct value));

            Assert.Equal(4, value.Inner.A);
            Assert.Equal(new[] { 1, 2 }, value.List);
            Assert.Equal(4000000000u, value.U);
            Assert.Equal(-5000000000L, value.L);
            Assert.Equal(18000000000000000000ul, value.UL);
            Assert.Equal(1.5f, value.F);
            Assert.Equal(2.25, value.D);
            Assert.True(value.B);
            Assert.Equal(TestGuid, value.G);
            Assert.Equal("obj", value.O);
            Assert.Equal("str", value.S);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PropertiesOfClass_AreSetForAllTypes_AndComplexPropertyIsPopulated(bool useStringCache)
        {
            var deserializer = Create(configure: s =>
            {
                s.useStringCache = useStringCache;
                s.dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties;
            });
            string json = AllMembersJson.Insert(1, "\"Inner\":{\"A\":4},\"List\":[1,2],");
            var target = new PropertyClass();
            var inner = target.Inner;

            Assert.True(deserializer.TryPopulate(json, target));
            var value = target;

            // The existing complex property value is populated, not replaced.
            Assert.Same(inner, value.Inner);
            Assert.Equal(4, inner.A);
            Assert.Equal(new[] { 1, 2 }, value.List);
            Assert.Equal(4000000000u, value.U);
            Assert.Equal(-5000000000L, value.L);
            Assert.Equal(18000000000000000000ul, value.UL);
            Assert.Equal(1.5f, value.F);
            Assert.Equal(2.25, value.D);
            Assert.True(value.B);
            Assert.Equal(TestGuid, value.G);
            Assert.Equal("obj", value.O);
            Assert.Equal("str", value.S);
        }

        [Fact]
        public void NullableTextSegment_ReadsStringAndNull()
        {
            var deserializer = Create();

            Assert.True(deserializer.TryDeserialize("\"abc\"", out TextSegment? value));
            Assert.Equal("abc", value.Value.ToString());

            Assert.True(deserializer.TryDeserialize("null", out TextSegment? nullValue));
            Assert.Null(nullValue);
        }

        [Fact]
        public void NullableByteSegment_ReadsArrayBase64AndNull()
        {
            var deserializer = Create();

            Assert.True(deserializer.TryDeserialize("[1,2,3]", out ByteSegment? fromArray));
            Assert.Equal(new byte[] { 1, 2, 3 }, fromArray.Value.ToArray());

            string base64 = "\"" + Convert.ToBase64String(new byte[] { 4, 5 }) + "\"";
            Assert.True(deserializer.TryDeserialize(base64, out ByteSegment? fromBase64));
            Assert.Equal(new byte[] { 4, 5 }, fromBase64.Value.ToArray());

            Assert.True(deserializer.TryDeserialize("null", out ByteSegment? nullValue));
            Assert.Null(nullValue);
        }

        [Fact]
        public void NullableByteArraySegment_ReadsArrayAndNull()
        {
            var deserializer = Create();

            Assert.True(deserializer.TryDeserialize("[1,2,3]", out ArraySegment<byte>? fromArray));
            Assert.Equal(new byte[] { 1, 2, 3 }, fromArray.Value.ToArray());

            Assert.True(deserializer.TryDeserialize("null", out ArraySegment<byte>? nullValue));
            Assert.Null(nullValue);
        }

        [Fact]
        public void NullableSegments_RoundTripSerializerOutput()
        {
            var serializer = new JsonSerializer();
            var deserializer = Create();

            ByteSegment? byteSegment = new ByteSegment(new byte[] { 7, 8, 9 });
            Assert.True(deserializer.TryDeserialize(serializer.Serialize(byteSegment), out ByteSegment? byteResult));
            Assert.Equal(new byte[] { 7, 8, 9 }, byteResult.Value.ToArray());

            ArraySegment<byte>? arraySegment = new ArraySegment<byte>(new byte[] { 0, 7, 8, 0 }, 1, 2);
            Assert.True(deserializer.TryDeserialize(serializer.Serialize(arraySegment), out ArraySegment<byte>? arrayResult));
            Assert.Equal(new byte[] { 7, 8 }, arrayResult.Value.ToArray());

            TextSegment? textSegment = new TextSegment("xxabcxx", 2, 3);
            Assert.True(deserializer.TryDeserialize(serializer.Serialize(textSegment), out TextSegment? textResult));
            Assert.Equal("abc", textResult.Value.ToString());
        }

        [Fact]
        public void Enum_NumberOutOfUnderlyingRange_Fails()
        {
            var deserializer = Create();

            Assert.False(deserializer.TryDeserialize("300", out ByteEnum _));
            Assert.False(deserializer.TryDeserialize("300", out ByteEnum? _));
            Assert.True(deserializer.TryDeserialize("2", out ByteEnum value));
            Assert.Equal(ByteEnum.B, value);
        }

        [Fact]
        public void Enum_InvalidCharacter_Fails()
        {
            var deserializer = Create();

            Assert.False(deserializer.TryDeserialize("true", out ByteEnum _));
            Assert.False(deserializer.TryDeserialize("true", out ByteEnum? _));
        }

        [Fact]
        public void Enum_AsDictionaryValueAfterWhitespace_IsRead()
        {
            // Dictionary values are read directly after the colon, so the enum readers see the whitespace.
            var deserializer = Create();

            Assert.True(deserializer.TryDeserialize("{\"a\": 1, \"b\": \"B\"}", out Dictionary<string, ByteEnum> values));
            Assert.Equal(ByteEnum.A, values["a"]);
            Assert.Equal(ByteEnum.B, values["b"]);

            Assert.True(deserializer.TryDeserialize("{\"a\": 1, \"b\": null}", out Dictionary<string, ByteEnum?> nullables));
            Assert.Equal(ByteEnum.A, nullables["a"]);
            Assert.Null(nullables["b"]);
        }

        [Fact]
        public void PairArray_TrailingCommaInPair_DependsOnStrictMode()
        {
            const string json = "[{\"Key\":1,\"Value\":\"a\",}]";

            Assert.True(Create().TryDeserialize(json, out Dictionary<int, string> value));
            Assert.Equal("a", value[1]);

            Assert.False(Create(strict: true).TryDeserialize(json, out Dictionary<int, string> _));
        }

        [Theory]
        [InlineData("[{\"Key\":1 \"Value\":\"a\"}]")]
        [InlineData("[{\"Key\":1,\"Value\":\"a\"} {\"Key\":2,\"Value\":\"b\"}]")]
        public void PairArray_MissingComma_Fails(string json)
        {
            Assert.False(Create().TryDeserialize(json, out Dictionary<int, string> _));
        }

        [Fact]
        public void PopulateDictionaryWithClassValues_TrailingComma_DependsOnStrictMode()
        {
            const string json = "{\"a\":{\"A\":1},}";

            var existing = new Holder { A = 5 };
            var dict = new Dictionary<string, Holder> { ["a"] = existing };
            Assert.True(Create().TryPopulate(json, dict));
            Assert.Same(existing, dict["a"]);
            Assert.Equal(1, existing.A);

            var strictDict = new Dictionary<string, Holder>();
            Assert.False(Create(strict: true).TryPopulate(json, strictDict));
        }

        [Theory]
        [InlineData("{\"a\":{\"A\":1} \"b\":{\"A\":2}}")]
        [InlineData("5")]
        public void PopulateDictionaryWithClassValues_InvalidInput_Fails(string json)
        {
            var dict = new Dictionary<string, Holder> { ["a"] = new Holder() };
            Assert.False(Create().TryPopulate(json, dict));
        }

        [Fact]
        public void PopulateDictionaryWithPrimitiveValues_InvalidStart_Fails()
        {
            var dict = new Dictionary<string, int> { ["a"] = 1 };
            Assert.False(Create().TryPopulate("5", dict));
        }

        [Fact]
        public void ObjectWithOnlyPrimitiveMappingOption_FallsBackToUnknownValueReader()
        {
            // A primitive option neither maps objects nor arrays, so the plain unknown-value reader is used.
            var deserializer = Create(configure: s => s.ConfigureType<object>(t => t.AddInstanceTypeMappingOption<int>()));

            Assert.True(deserializer.TryDeserialize("{\"x\":1}", out object value));
            var dict = Assert.IsType<Dictionary<string, object>>(value);
            Assert.Equal(1, dict["x"]);
        }

        [Fact]
        public void ObjectWithMappingOptions_ReadsAllValueKinds()
        {
            var deserializer = Create(configure: s => s.ConfigureType<object>(t =>
            {
                t.AddInstanceTypeMappingOption<OptionWithPropsA>();
                t.AddInstanceTypeMappingOption<OptionWithPropsB>();
            }));

            Assert.True(deserializer.TryDeserialize("true", out object boolValue));
            Assert.Equal(true, boolValue);

            Assert.True(deserializer.TryDeserialize("null", out object nullValue));
            Assert.Null(nullValue);

            // Dictionary values are read directly after the colon, so the reader has to skip the whitespace.
            Assert.True(deserializer.TryDeserialize("{\"v\": {\"PropB\":\"x\"}, \"w\": false}", out Dictionary<string, object> dict));
            Assert.Equal("x", Assert.IsType<OptionWithPropsB>(dict["v"]).PropB);
            Assert.Equal(false, dict["w"]);

            Assert.False(deserializer.TryDeserialize("{\"v\": }", out Dictionary<string, object> _));
        }

        [Fact]
        public void ObjectWithMappingOptions_SelectsOptionByAutoPropertyName()
        {
            // Auto-properties are read via their backing fields, but are matched by the property name.
            var deserializer = Create(configure: s => s.ConfigureType<object>(t =>
            {
                t.AddInstanceTypeMappingOption<OptionWithPropsA>();
                t.AddInstanceTypeMappingOption<OptionWithPropsB>();
            }));

            Assert.True(deserializer.TryDeserialize("{\"PropA\":5}", out object a));
            Assert.Equal(5, Assert.IsType<OptionWithPropsA>(a).PropA);

            Assert.True(deserializer.TryDeserialize("{\"PropB\":\"y\"}", out object b));
            Assert.Equal("y", Assert.IsType<OptionWithPropsB>(b).PropB);
        }

        [Fact]
        public void ObjectWithMappingOptions_SelectsOptionByTransformedMemberName()
        {
            var deserializer = Create(configure: s => s.ConfigureType<object>(t =>
            {
                t.AddInstanceTypeMappingOption<OptionWithFieldC>(c => c.OverrideMemberNames(name => name.ToLowerInvariant()));
                t.AddInstanceTypeMappingOption<OptionWithPropsB>();
            }));

            Assert.True(deserializer.TryDeserialize("{\"fieldc\":3}", out object value));
            Assert.Equal(3, Assert.IsType<OptionWithFieldC>(value).FieldC);
        }

        public struct PopulateStruct
        {
            public int X;
            public int Y;
        }

        public class PopulateClass
        {
            public int X;
            public int Y;
        }

        [Fact]
        public void EmptyJsonFragment_TryDeserializeAndTryPopulate_ReturnFalse()
        {
            var deserializer = Create();
            JsonFragment empty = default;

            Assert.False(deserializer.TryDeserialize(empty, out int intValue));
            Assert.Equal(0, intValue);
            Assert.False(deserializer.TryDeserialize(empty, typeof(int), out object objValue));
            Assert.Null(objValue);

            var s = new PopulateStruct { X = 1, Y = 2 };
            Assert.False(deserializer.TryPopulate(empty, ref s));
            Assert.Equal(1, s.X);
            Assert.Equal(2, s.Y);

            var c = new PopulateClass { X = 1, Y = 2 };
            Assert.False(deserializer.TryPopulate(empty, c));
            Assert.Equal(1, c.X);
            Assert.Equal(2, c.Y);
        }

        [Fact]
        public void TryPopulate_WithoutSource_ContinuesWithNextValueOfCurrentSource()
        {
            var deserializer = Create();
            Assert.True(deserializer.TryDeserialize("7 {\"X\":10} {\"Y\":20}", out int first));
            Assert.Equal(7, first);

            var s = new PopulateStruct { X = 1, Y = 2 };
            Assert.True(deserializer.TryPopulate(ref s));
            Assert.Equal(10, s.X);
            Assert.Equal(2, s.Y);

            var c = new PopulateClass { X = 1, Y = 2 };
            Assert.True(deserializer.TryPopulate(c));
            Assert.Equal(1, c.X);
            Assert.Equal(20, c.Y);

            Assert.False(deserializer.TryPopulate(ref s));
            Assert.False(deserializer.TryPopulate(c));
        }

        [Fact]
        public void TryPopulate_StructFromJsonFragmentStreamAndBytes()
        {
            var deserializer = Create();

            var s = new PopulateStruct { X = 1, Y = 2 };
            Assert.True(deserializer.TryPopulate(new JsonFragment("{\"X\":3}"), ref s));
            Assert.Equal(3, s.X);
            Assert.Equal(2, s.Y);

            Assert.True(deserializer.TryPopulate(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"Y\":4}")), ref s));
            Assert.Equal(3, s.X);
            Assert.Equal(4, s.Y);

            Assert.True(deserializer.TryPopulate(System.Text.Encoding.UTF8.GetBytes("{\"X\":5}"), ref s));
            Assert.Equal(5, s.X);
            Assert.Equal(4, s.Y);
        }

        public class PopulateBase
        {
            public int A;
        }

        public class PopulateDerived : PopulateBase
        {
            public int B;
        }

        public class PopulateParent
        {
            public PopulateBase Child;
        }

        [Fact]
        public void TryPopulate_BaseTypedMemberHoldingDerivedInstance_PopulatesExistingDerivedInstance()
        {
            var child = new PopulateDerived { A = 1, B = 2 };
            var parent = new PopulateParent { Child = child };

            Assert.True(Create().TryPopulate("{\"Child\":{\"B\":5}}", parent));

            Assert.Same(child, parent.Child);
            Assert.Equal(1, child.A);
            Assert.Equal(5, child.B);
        }

        [Fact]
        public void TryPopulate_CalledWithBaseTypeArgument_UsesRuntimeTypeReader()
        {
            PopulateBase item = new PopulateDerived { A = 1, B = 2 };

            Assert.True(Create().TryPopulate<PopulateBase>("{\"A\":3,\"B\":4}", item));

            var derived = Assert.IsType<PopulateDerived>(item);
            Assert.Equal(3, derived.A);
            Assert.Equal(4, derived.B);
        }

        public class TextSegmentHolder
        {
            public TextSegment T;
            public TextSegment? N;
        }

        // Escapes and multi-byte characters at every chunk boundary position.
        const string EscapedJsonString = "\"x\\\"y\\\\z\\u0041\u00e9\u20ac\\n\"";
        const string EscapedExpected = "x\"y\\zA\u00e9\u20ac\n";

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(64)]
        public void TextSegment_EscapedStringFromChunkedStream_IsDecoded(int chunkSize)
        {
            string json = "{\"T\":" + EscapedJsonString + ",\"N\":" + EscapedJsonString + "}";

            Assert.True(Create().TryDeserialize(new ChunkedStream(json, chunkSize), out TextSegmentHolder result));

            Assert.Equal(EscapedExpected, result.T.ToString());
            Assert.Equal(EscapedExpected, result.N.Value.ToString());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(64)]
        public void TextSegment_UnterminatedStringFromChunkedStream_Fails(int chunkSize)
        {
            Assert.False(Create().TryDeserialize(new ChunkedStream("{\"T\":\"ab\\", chunkSize), out TextSegmentHolder _));
            Assert.False(Create().TryDeserialize(new ChunkedStream("{\"T\":\"ab", chunkSize), out TextSegmentHolder _));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(64)]
        public void Dictionary_EscapedKeysWithReferenceResolution_FromChunkedStream(int chunkSize)
        {
            // With reference resolution the first field name is checked for $id/$ref/$type before it is read as key.
            var deserializer = Create(configure: s => s.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault);
            string json = "{" + EscapedJsonString + ":1,\"b\":2}";

            Assert.True(deserializer.TryDeserialize(new ChunkedStream(json, chunkSize), out Dictionary<string, int> result));

            Assert.Equal(1, result[EscapedExpected]);
            Assert.Equal(2, result["b"]);
        }

        public class LargeHolder
        {
            public List<int> Values;
            public string Name;
        }

        public struct LargeStruct
        {
            public List<int> Values;
            public string Name;
        }

        static string CreateLargeJson(int count) =>
            "{\"Values\":[" + string.Join(",", Enumerable.Range(0, count)) + "],\"Name\":\"n\"}";

        static JsonDeserializer CreateSmallBuffer() => Create(configure: s => s.initialBufferSize = 64);

        [Fact]
        public void StreamValueLargerThanBuffer_TypeAndPopulateOverloads_RetryAfterGrowingBuffer()
        {
            string json = CreateLargeJson(2000);

            Assert.True(CreateSmallBuffer().TryDeserialize(new ChunkedStream(json, 7), typeof(LargeHolder), out object obj));
            var holder = Assert.IsType<LargeHolder>(obj);
            Assert.Equal(2000, holder.Values.Count);
            Assert.Equal("n", holder.Name);

            var populated = new LargeHolder { Name = "old" };
            Assert.True(CreateSmallBuffer().TryPopulate(new ChunkedStream(json, 7), populated));
            Assert.Equal(2000, populated.Values.Count);
            Assert.Equal("n", populated.Name);

            var s = new LargeStruct { Name = "old" };
            Assert.True(CreateSmallBuffer().TryPopulate(new ChunkedStream(json, 7), ref s));
            Assert.Equal(2000, s.Values.Count);
            Assert.Equal("n", s.Name);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(100000)]
        public void TruncatedStreamValue_AllOverloads_ReturnFalseWithoutHanging(int chunkSize)
        {
            string json = CreateLargeJson(500);
            json = json.Substring(0, json.Length - 20);

            var task = System.Threading.Tasks.Task.Run(() =>
            {
                Assert.False(CreateSmallBuffer().TryDeserialize(new ChunkedStream(json, chunkSize), out LargeHolder _));
                Assert.False(CreateSmallBuffer().TryDeserialize(new ChunkedStream(json, chunkSize), typeof(LargeHolder), out object _));
                Assert.False(CreateSmallBuffer().TryPopulate(new ChunkedStream(json, chunkSize), new LargeHolder()));
                var s = new LargeStruct();
                Assert.False(CreateSmallBuffer().TryPopulate(new ChunkedStream(json, chunkSize), ref s));
            });
            Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "Deserialization of a truncated stream did not finish.");
            task.GetAwaiter().GetResult();
        }
    }
}

using System.Collections.Generic;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Serialization;

public class JsonHelperTests
{
    public class Sample
    {
        public int Number;
        public object Payload;
    }

    [Fact]
    public void DefaultSerializer_WritesIndentedJson()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = JsonHelper.DefaultSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1 });
        Assert.Contains("\n", json);
        Assert.Equal("{\"a\":1}", json.Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace("\t", ""));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("-12.50e+3")]
    [InlineData("1E5")]
    [InlineData("1e400")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData(" null\r\n\t")]
    [InlineData("\"\"")]
    [InlineData("\"\\\"\\\\\\/\\b\\f\\n\\r\\t\\u00aF { ] , \u00e4\"")]
    [InlineData("{}")]
    [InlineData("[ ]")]
    [InlineData("{ \"a\" : 1 , \"b\":[1,{\"c\":[]},\"x\"], \"d\":{} }")]
    [InlineData("[[],[[]],{\"a\":{}}]")]
    public void IsValidJson_AcceptsOneJsonValue(string text)
    {
        Assert.True(JsonHelper.IsValidJson(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("word")]
    [InlineData("True")]
    [InlineData("tru")]
    [InlineData("truee")]
    [InlineData("007")]
    [InlineData("-")]
    [InlineData("+1")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("1.e5")]
    [InlineData("1e")]
    [InlineData("1e+")]
    [InlineData("NaN")]
    [InlineData("1 2")]
    [InlineData("1,2")]
    [InlineData("\"open")]
    [InlineData("\"open\\")]
    [InlineData("\"open\\\"")]
    [InlineData("\"\\x\"")]
    [InlineData("\"\\u12\"")]
    [InlineData("\"\\u12g4\"")]
    [InlineData("\"line\nbreak\"")]
    [InlineData("'a'")]
    [InlineData("\"a\"b")]
    [InlineData("\"a\",\"b\":1")]
    [InlineData("{")]
    [InlineData("{\"a\"")]
    [InlineData("{\"a\":")]
    [InlineData("{\"a\":}")]
    [InlineData("{\"a\":1")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{\"a\" 1}")]
    [InlineData("{a:1}")]
    [InlineData("{1:1}")]
    [InlineData("{,}")]
    [InlineData("[")]
    [InlineData("[1")]
    [InlineData("[1,]")]
    [InlineData("[,1]")]
    [InlineData("[1 2]")]
    [InlineData("[1}")]
    [InlineData("{\"a\":1]")]
    [InlineData("[]]")]
    [InlineData("]")]
    [InlineData("{} {}")]
    public void IsValidJson_RejectsEverythingElse(string text)
    {
        Assert.False(JsonHelper.IsValidJson(text));
    }

    [Fact]
    public void IsValidJson_SupportsDeepNesting()
    {
        const int depth = 200_000;
        string nested = new string('[', depth) + new string(']', depth);
        Assert.True(JsonHelper.IsValidJson(nested));
        Assert.False(JsonHelper.IsValidJson(nested + "]"));
    }

    [Fact]
    public void DefaultDeserializer_IsNotStrict()
    {
        using var testContext = TestHelper.PrepareTestContext();
        // Non-strict: an empty string is read as null for nullable values.
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize("\"\"", out int? value));
        Assert.Null(value);
        Assert.False(new JsonDeserializer(settings => settings.strict = true).TryDeserialize("\"\"", out int? _));
    }

    [Fact]
    public void DefaultDeserializer_ChecksProposedTypesWhereReasonable()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = new JsonSerializer(new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo })
            .Serialize(new Sample { Number = 1, Payload = new List<int> { 1, 2 } });
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize(json, out Sample copy), json);
        Assert.Equal(1, copy.Number);
        Assert.Equal(new List<int> { 1, 2 }, Assert.IsType<List<int>>(copy.Payload));
    }

    [Fact]
    public void Setters_ReplaceTheInstancesOfTheService()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();
        var deserializer = new JsonDeserializer();
        JsonHelper.DefaultSerializer = serializer;
        JsonHelper.DefaultDeserializer = deserializer;
        Assert.Same(serializer, JsonHelper.DefaultSerializer);
        Assert.Same(deserializer, JsonHelper.DefaultDeserializer);
        Assert.Same(serializer, Service<JsonHelperService>.Instance.DefaultSerializer);
        Assert.Same(deserializer, Service<JsonHelperService>.Instance.DefaultDeserializer);
        Assert.Equal("{\"a\":1}", JsonHelper.DefaultSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1 }));
    }

    [Fact]
    public void ServiceInstances_AreIndependent()
    {
        var first = new JsonHelperService();
        var second = new JsonHelperService();
        Assert.NotSame(first.DefaultSerializer, second.DefaultSerializer);
        Assert.NotSame(first.DefaultDeserializer, second.DefaultDeserializer);
        var replacement = new JsonSerializer();
        first.DefaultSerializer = replacement;
        Assert.Same(replacement, first.DefaultSerializer);
        Assert.NotSame(replacement, second.DefaultSerializer);
    }
}

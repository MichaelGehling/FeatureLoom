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

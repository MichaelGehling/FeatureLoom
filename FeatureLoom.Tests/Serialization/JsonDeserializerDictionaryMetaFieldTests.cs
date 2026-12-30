using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Regression tests for leading "$id"/"$type" meta fields in dictionary objects (E160, E161):
/// they must be treated as metadata instead of entries whenever the deserializer interprets them.
/// </summary>
public class JsonDeserializerDictionaryMetaFieldTests
{
    public class Holder { public object Value; }
    public class Customer { public string Name; }

    static JsonDeserializer.Settings ReadSettings(bool resolveRefs = false) => new()
    {
        rethrowExceptions = true,
        logCatchedExceptions = false,
        referenceResolutionMode = resolveRefs
            ? JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault
            : JsonDeserializer.Settings.ReferenceResolutionMode.DisabledByDefault
    };

    static JsonSerializer IdBasedWriter() => new(new JsonSerializer.Settings
    {
        referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef,
        referenceFormat = JsonSerializer.ReferenceFormat.IdBased,
        typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo
    });

    [Fact]
    public void TypeInfo_OfDictionaryInObjectMember_IsNotReadAsEntry()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = new JsonSerializer().Serialize(new Holder { Value = new Dictionary<string, string> { ["a"] = "b" } });
        Assert.Contains("\"$type\"", json);

        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize(json, out Holder copy));
        var dict = Assert.IsType<Dictionary<string, string>>(copy.Value);
        Assert.Equal(new[] { "a" }, dict.Keys);
        Assert.Equal("b", dict["a"]);
    }

    [Fact]
    public void TypeInfo_OfDictionaryWithNonStringKeys_IsNotReadAsEntry()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = new JsonSerializer().Serialize(new Holder { Value = new Dictionary<int, string> { [1] = "a" } });
        Assert.Contains("\"$type\"", json);

        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize(json, out Holder copy));
        var dict = Assert.IsType<Dictionary<int, string>>(copy.Value);
        Assert.Equal(new[] { 1 }, dict.Keys);
    }

    [Fact]
    public void TypeInfo_IsKeptAsEntry_WhenProposedTypesAreIgnored()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.proposedTypeMode = JsonDeserializer.Settings.ProposedTypeMode.Ignore;

        Assert.True(new JsonDeserializer(settings).TryDeserialize("{\"$type\":\"x\",\"a\":\"b\"}", out Dictionary<string, string> dict));
        Assert.Equal(new[] { "$type", "a" }, dict.Keys);
        Assert.Equal("x", dict["$type"]);
    }

    [Fact]
    public void MetaFields_WithNonStringValues_AreRejected()
    {
        // Documents current behavior (see C73): ref and proposed type handling reject non-string meta values
        // before the dictionary reader sees them.
        using var testContext = TestHelper.PrepareTestContext();
        Assert.ThrowsAny<Exception>(() => new JsonDeserializer(ReadSettings()).TryDeserialize("{\"$type\":5,\"a\":6}", out Dictionary<string, int> _));
        Assert.ThrowsAny<Exception>(() => new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize("{\"$id\":5,\"a\":6}", out Dictionary<string, int> _));
    }

    [Fact]
    public void IdBasedDictionary_RoundTripsWithSharedValues()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        string json = IdBasedWriter().Serialize(new Dictionary<string, Customer> { ["p"] = shared, ["q"] = shared });
        Assert.Equal("{\"$id\":\"1\",\"p\":{\"$id\":\"2\",\"Name\":\"Ann\"},\"q\":{\"$ref\":\"2\"}}", json);

        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize(json, out Dictionary<string, Customer> copy));
        Assert.Equal(new[] { "p", "q" }, copy.Keys);
        Assert.Equal("Ann", copy["p"].Name);
        Assert.Same(copy["p"], copy["q"]);
    }

    [Fact]
    public void IdBasedDictionary_RefToDictionaryItselfResolves()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize("{\"$id\":\"1\",\"self\":{\"$ref\":\"1\"}}", out Dictionary<string, object> dict));
        Assert.Equal(new[] { "self" }, dict.Keys);
        Assert.Same(dict, dict["self"]);
    }

    [Fact]
    public void IdField_OfStringDictionary_IsSkippedWhenRefsAreResolved()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize("{\"$id\":\"1\",\"p\":\"x\"}", out Dictionary<string, string> dict));
        Assert.Equal(new[] { "p" }, dict.Keys);
    }

    [Fact]
    public void IdField_IsKeptAsEntry_WhenRefsAreNotResolved()
    {
        // E.g. JSON Schema documents use "$id" as a regular member.
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize("{\"$id\":\"urn:x\",\"p\":\"x\"}", out Dictionary<string, string> dict));
        Assert.Equal(new[] { "$id", "p" }, dict.Keys);
        Assert.Equal("urn:x", dict["$id"]);
    }

    [Fact]
    public void IdAndTypeFields_AreSkippedInWriterOrder()
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "{\"Value\":{\"$id\":\"1\",\"$type\":\"System.Collections.Generic.Dictionary<System.String, System.String>\",\"a\":\"b\"}}";
        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize(json, out Holder copy));
        var dict = Assert.IsType<Dictionary<string, string>>(copy.Value);
        Assert.Equal(new[] { "a" }, dict.Keys);
    }

    [Fact]
    public void MetaFieldsOnly_ProduceEmptyDictionary()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize("{\"$id\":\"1\"}", out Dictionary<string, string> dict));
        Assert.Empty(dict);
    }

    [Fact]
    public void TrailingCommaAfterMetaField_IsRejectedInStrictMode()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var strict = ReadSettings(resolveRefs: true);
        strict.strict = true;
        Assert.ThrowsAny<Exception>(() => new JsonDeserializer(strict).TryDeserialize("{\"$id\":\"1\",}", out Dictionary<string, string> _));

        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize("{\"$id\":\"1\",}", out Dictionary<string, string> lenient));
        Assert.Empty(lenient);
    }

    [Fact]
    public void MissingCommaAfterMetaField_Throws()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.ThrowsAny<Exception>(() => new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize("{\"$id\":\"1\" \"p\":\"x\"}", out Dictionary<string, string> _));
    }

    [Fact]
    public void Populate_SkipsMetaFields_ForPopulatableAndPlainValues()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings(resolveRefs: true));

        var customers = new Dictionary<string, Customer> { ["p"] = new Customer { Name = "Old" } };
        var existing = customers["p"];
        Assert.True(deserializer.TryPopulate("{\"$id\":\"1\",\"p\":{\"$id\":\"2\",\"Name\":\"Ann\"},\"q\":{\"$ref\":\"2\"}}", customers));
        Assert.Equal(new[] { "p", "q" }, customers.Keys);
        Assert.Same(existing, customers["p"]);
        Assert.Equal("Ann", existing.Name);
        Assert.Same(customers["p"], customers["q"]);

        var strings = new Dictionary<string, string> { ["old"] = "x" };
        Assert.True(deserializer.TryPopulate("{\"$id\":\"1\",\"a\":\"b\"}", strings));
        Assert.Equal(new[] { "a" }, strings.Keys);
    }

    [Fact]
    public void MetaFields_SplitAcrossStreamChunks_AreSkipped()
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "{\"Value\":{\"$id\":\"1\",\"$type\":\"System.Collections.Generic.Dictionary<System.String, System.String>\",\"a\":\"b\",\"$c\":\"d\"}}";
        for (int chunkSize = 1; chunkSize <= 9; chunkSize++)
        {
            var settings = ReadSettings(resolveRefs: true);
            settings.initialBufferSize = 64;
            var deserializer = new JsonDeserializer(settings);
            deserializer.SetDataSource(new JsonDeserializerCoverageHelpers.ChunkedStream(json, chunkSize));
            Assert.True(deserializer.TryDeserialize(out Holder copy), $"chunk size {chunkSize}");
            var dict = Assert.IsType<Dictionary<string, string>>(copy.Value);
            Assert.Equal(new[] { "a", "$c" }, dict.Keys);
        }
    }

    [Fact]
    public void StjPreserveOutput_IsReadable()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, Customer> { ["p"] = shared, ["q"] = shared },
            new System.Text.Json.JsonSerializerOptions { IncludeFields = true, ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve });
        Assert.StartsWith("{\"$id\":\"1\",", json);

        Assert.True(new JsonDeserializer(ReadSettings(resolveRefs: true)).TryDeserialize(json, out Dictionary<string, Customer> copy));
        Assert.Equal(new[] { "p", "q" }, copy.Keys);
        Assert.Same(copy["p"], copy["q"]);
    }
}

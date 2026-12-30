using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and statements of FeatureLoom.Core/Serialization/docs/07-references.md.
/// </summary>
public class SerializationDocs07ReferencesTests : SerializationDocsTestBase
{
    static JsonDeserializer.Settings ReadSettings() => new() { rethrowExceptions = true, logCatchedExceptions = false };

    public class Node { public string Name; public Node Next; }
    public class Pair { public Customer A; public Customer B; }

    static JsonSerializer Writer(JsonSerializer.ReferenceCheck check, JsonSerializer.ReferenceFormat format = JsonSerializer.ReferenceFormat.JsonPath)
        => new(new JsonSerializer.Settings { referenceCheck = check, referenceFormat = format, typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo });

    static Node Cycle()
    {
        var node = new Node { Name = "n" };
        node.Next = node;
        return node;
    }

    [Fact]
    public void Writing_AlwaysReplaceByRef_WritesJsonPathRefs()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef };
        Assert.Equal(JsonSerializer.ReferenceFormat.JsonPath, settings.referenceFormat);
        Assert.Equal(JsonSerializer.ReferenceCheck.NoRefCheck, new JsonSerializer.Settings().referenceCheck);

        var ann = new Customer { Name = "Ann" };
        var orders = new[] { new Order { Customer = ann }, new Order { Customer = ann } };
        string json = new JsonSerializer(settings).Serialize(orders);

        Assert.Contains("\"Customer\":{\"Name\":\"Ann\"", json);
        Assert.Contains("\"Customer\":{\"$ref\":\"$[0].Customer\"}", json);
    }

    [Fact]
    public void ReferenceCheckModes_HandleDuplicatesAndCyclesAsDocumented()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        var pair = new Pair { A = shared, B = shared };
        string duplicated = "{\"A\":{\"Name\":\"Ann\",\"Email\":null},\"B\":{\"Name\":\"Ann\",\"Email\":null}}";

        // NoRefCheck: duplicates written again, cycles fail once maxDepth is exceeded.
        Assert.Equal(duplicated, Writer(JsonSerializer.ReferenceCheck.NoRefCheck).Serialize(pair));
        var depthException = Assert.ThrowsAny<Exception>(() => Writer(JsonSerializer.ReferenceCheck.NoRefCheck).Serialize(Cycle()));
        Assert.Contains("Maximum nesting depth", (depthException.InnerException ?? depthException).Message);

        // OnLoopThrowException: duplicates written again, cycles throw.
        Assert.Equal(duplicated, Writer(JsonSerializer.ReferenceCheck.OnLoopThrowException).Serialize(pair));
        Assert.ThrowsAny<Exception>(() => Writer(JsonSerializer.ReferenceCheck.OnLoopThrowException).Serialize(Cycle()));

        // OnLoopReplaceByNull: duplicates written again, cycles become null.
        Assert.Equal(duplicated, Writer(JsonSerializer.ReferenceCheck.OnLoopReplaceByNull).Serialize(pair));
        Assert.Equal("{\"Name\":\"n\",\"Next\":null}", Writer(JsonSerializer.ReferenceCheck.OnLoopReplaceByNull).Serialize(Cycle()));

        // OnLoopReplaceByRef: duplicates written again, cycles become $ref.
        Assert.Equal(duplicated, Writer(JsonSerializer.ReferenceCheck.OnLoopReplaceByRef).Serialize(pair));
        Assert.Equal("{\"Name\":\"n\",\"Next\":{\"$ref\":\"$\"}}", Writer(JsonSerializer.ReferenceCheck.OnLoopReplaceByRef).Serialize(Cycle()));

        // AlwaysReplaceByRef: both become $ref.
        Assert.Equal("{\"A\":{\"Name\":\"Ann\",\"Email\":null},\"B\":{\"$ref\":\"$.A\"}}", Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef).Serialize(pair));
        Assert.Equal("{\"Name\":\"n\",\"Next\":{\"$ref\":\"$\"}}", Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef).Serialize(Cycle()));
    }

    [Fact]
    public void ReferenceFormats_JsonPathAddsNothing_IdBasedTagsEveryTrackedObject()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        var items = new List<Customer> { shared, shared };

        Assert.Equal("[{\"Name\":\"Ann\",\"Email\":null},{\"$ref\":\"$[0]\"}]",
            Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef).Serialize(items));
        Assert.Equal("{\"$id\":\"1\",\"$values\":[{\"$id\":\"2\",\"Name\":\"Ann\",\"Email\":null},{\"$ref\":\"2\"}]}",
            Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef, JsonSerializer.ReferenceFormat.IdBased).Serialize(items));
    }

    [Fact]
    public void ReferenceFormats_IdBasedOutputIsReadByNewtonsoftAndStj()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        string json = Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef, JsonSerializer.ReferenceFormat.IdBased).Serialize(new Pair { A = shared, B = shared });

        var newtonsoft = Newtonsoft.Json.JsonConvert.DeserializeObject<Pair>(json,
            new Newtonsoft.Json.JsonSerializerSettings { PreserveReferencesHandling = Newtonsoft.Json.PreserveReferencesHandling.Objects });
        Assert.Equal("Ann", newtonsoft.A.Name);
        Assert.Same(newtonsoft.A, newtonsoft.B);

        var stj = System.Text.Json.JsonSerializer.Deserialize<Pair>(json,
            new System.Text.Json.JsonSerializerOptions { IncludeFields = true, ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve });
        Assert.Equal("Ann", stj.A.Name);
        Assert.Same(stj.A, stj.B);
    }

    [Fact]
    public void JsonPathRefs_QuoteNamesThatNeedIt()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        var serializer = Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef);

        Assert.Contains("{\"$ref\":\"$['a.b']\"}", serializer.Serialize(new Dictionary<string, Customer> { ["a.b"] = shared, ["z"] = shared }));
        Assert.Contains("{\"$ref\":\"$['it''s.x']\"}", serializer.Serialize(new Dictionary<string, Customer> { ["it's.x"] = shared, ["z"] = shared }));
        Assert.Contains("{\"$ref\":\"$['']\"}", serializer.Serialize(new Dictionary<string, Customer> { [""] = shared, ["z"] = shared }));
        Assert.Contains("{\"$ref\":\"$.plain\"}", serializer.Serialize(new Dictionary<string, Customer> { ["plain"] = shared, ["z"] = shared }));
        using (new CultureScope("de-DE"))
        {
            Assert.Contains("{\"$ref\":\"$['-1.5']\"}", serializer.Serialize(new Dictionary<double, Customer> { [-1.5] = shared, [2] = shared }));
        }
    }

    [Fact]
    public void CustomWriterWithoutItemNames_JsonPathThrows_IdBasedWorks()
    {
        using var testContext = TestHelper.PrepareTestContext();
        void Configure(JsonSerializer.Settings settings) => settings.ConfigureType<Pair>(t => t.SetCustomTypeWriter(prep =>
        {
            var writeCustomer = prep.PrepareTypeWriter<Customer>();
            return prep.PrepareRawWriter<Pair>((raw, p) =>
            {
                raw.OpenObject();
                raw.WriteFieldName("A");
                writeCustomer(p.A);
                raw.WriteComma();
                raw.WriteFieldName("B");
                writeCustomer(p.B);
                raw.CloseObject();
            });
        }));
        var shared = new Customer { Name = "Ann" };
        var value = new Dictionary<string, Pair> { ["p"] = new Pair { A = shared, B = shared } };

        var jsonPath = new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef };
        Configure(jsonPath);
        var exception = Assert.ThrowsAny<Exception>(() => new JsonSerializer(jsonPath).Serialize(value));
        Assert.IsType<InvalidOperationException>(exception.InnerException ?? exception);

        var idBased = new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef, referenceFormat = JsonSerializer.ReferenceFormat.IdBased };
        Configure(idBased);
        string json = new JsonSerializer(idBased).Serialize(value);
        var readSettings = ReadSettings();
        readSettings.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault;
        Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out Dictionary<string, Pair> copy));
        Assert.Equal("Ann", copy["p"].A.Name);
        Assert.Same(copy["p"].A, copy["p"].B);
    }

    [Fact]
    public void Reading_ResolutionModes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "{\"A\":{\"Name\":\"Ann\"},\"B\":{\"$ref\":\"$.A\"}}";
        Assert.Equal(JsonDeserializer.Settings.ReferenceResolutionMode.DisabledByDefault, new JsonDeserializer.Settings().referenceResolutionMode);

        // DisabledByDefault: resolved only where enabled.
        var perType = ReadSettings();
        perType.ConfigureType<Customer>(t => t.SetReferenceResolution(true));
        Assert.True(new JsonDeserializer(perType).TryDeserialize(json, out Pair resolved));
        Assert.Same(resolved.A, resolved.B);

        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize(json, out Pair notResolved));
        Assert.NotSame(notResolved.A, notResolved.B);

        // ForceDisabled ignores per-type settings.
        var forceDisabled = ReadSettings();
        forceDisabled.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.ForceDisabled;
        forceDisabled.ConfigureType<Customer>(t => t.SetReferenceResolution(true));
        Assert.True(new JsonDeserializer(forceDisabled).TryDeserialize(json, out Pair forced));
        Assert.NotSame(forced.A, forced.B);

        // EnabledByDefault resolves all reference types; it can be disabled per type.
        var enabled = ReadSettings();
        enabled.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault;
        Assert.True(new JsonDeserializer(enabled).TryDeserialize(json, out Pair all));
        Assert.Same(all.A, all.B);

        enabled.ConfigureType<Customer>(t => t.SetReferenceResolution(false));
        Assert.True(new JsonDeserializer(enabled).TryDeserialize(json, out Pair optedOut));
        Assert.NotSame(optedOut.A, optedOut.B);
    }

    [Fact]
    public void Reading_BothFormatsAndCompetitorOutput()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault;
        var deserializer = new JsonDeserializer(settings);

        var shared = new Customer { Name = "Ann" };
        var pair = new Pair { A = shared, B = shared };
        string[] inputs =
        {
            Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef).Serialize(pair),
            Writer(JsonSerializer.ReferenceCheck.AlwaysReplaceByRef, JsonSerializer.ReferenceFormat.IdBased).Serialize(pair),
            Newtonsoft.Json.JsonConvert.SerializeObject(pair, new Newtonsoft.Json.JsonSerializerSettings { PreserveReferencesHandling = Newtonsoft.Json.PreserveReferencesHandling.Objects }),
            System.Text.Json.JsonSerializer.Serialize(pair, new System.Text.Json.JsonSerializerOptions { IncludeFields = true, ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve })
        };

        foreach (string json in inputs)
        {
            Assert.True(deserializer.TryDeserialize(json, out Pair copy), json);
            Assert.Equal("Ann", copy.A.Name);
            Assert.Same(copy.A, copy.B);
        }
    }

    [Fact]
    public void Pitfalls_OnLoopReplaceByRefEqualsNoRefCheckOnAcyclicGraphs()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        var order = CreateOrder();
        var value = new object[] { order, new Pair { A = shared, B = shared }, order };

        Assert.Equal(Writer(JsonSerializer.ReferenceCheck.NoRefCheck).Serialize(value),
                     Writer(JsonSerializer.ReferenceCheck.OnLoopReplaceByRef).Serialize(value));
    }

    [Fact]
    public void Pitfalls_ReferencedObjectMustAppearEarlier()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.rethrowExceptions = false;
        settings.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault;
        var deserializer = new JsonDeserializer(settings);

        bool success = deserializer.TryDeserialize("{\"A\":{\"$ref\":\"$.B\"},\"B\":{\"Name\":\"Ann\"}}", out Pair forward);
        Assert.False(success && forward?.A != null && ReferenceEquals(forward.A, forward.B));
    }

    [Fact]
    public void Pitfalls_MaxDepthIsRoundedUpTo1024()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.Equal(1000, new JsonSerializer.Settings().maxDepth);
        var exception = Assert.ThrowsAny<Exception>(() => Writer(JsonSerializer.ReferenceCheck.NoRefCheck).Serialize(Cycle()));
        Assert.Contains("1024", (exception.InnerException ?? exception).Message);
    }

    sealed class CultureScope : IDisposable
    {
        readonly System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
        public CultureScope(string name) => System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(name);
        public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = previous;
    }
}

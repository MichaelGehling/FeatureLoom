using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and statements of FeatureLoom.Core/Serialization/docs/06-polymorphism.md.
/// </summary>
public class SerializationDocs06PolymorphismTests : SerializationDocsTestBase
{
    static JsonDeserializer.Settings ReadSettings() => new() { rethrowExceptions = true, logCatchedExceptions = false };

    public class Drawing { public IShape Main; public object Extra; public Circle Exact; }
    public class Holder { public object Value; }

    static string Name<T>() => TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(T));

    [Fact]
    public void WritingTypeInfo_DefaultAddsOnlyDeviatingTypeInfo()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings
        {
            typeInfoHandling = JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo   // default
        };
        Assert.Equal(new JsonSerializer.Settings().typeInfoHandling, settings.typeInfoHandling);
        var serializer = new JsonSerializer(settings);

        Assert.Equal($"{{\"Main\":{{\"$type\":\"{Name<Circle>()}\",\"Radius\":1}},\"Extra\":{{\"$type\":\"System.Int32\",\"$value\":42}},\"Exact\":{{\"Radius\":1}}}}",
            serializer.Serialize(new Drawing { Main = new Circle { Radius = 1 }, Extra = 42, Exact = new Circle { Radius = 1 } }));

        var inlineOnly = new JsonSerializer(new JsonSerializer.Settings { typeInfoFormat = JsonSerializer.TypeInfoFormat.OnlyInlineForObjects });
        Assert.Equal($"{{\"Main\":{{\"$type\":\"{Name<Circle>()}\",\"Radius\":1}},\"Extra\":42,\"Exact\":null}}",
            inlineOnly.Serialize(new Drawing { Main = new Circle { Radius = 1 }, Extra = 42 }));

        var noTypeInfo = new JsonSerializer(new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo });
        Assert.Equal("{\"Main\":{\"Radius\":1},\"Extra\":null,\"Exact\":null}", noTypeInfo.Serialize(new Drawing { Main = new Circle { Radius = 1 } }));
    }

    [Fact]
    public void ShapeOfTypeInfo_AllFormatsAreReadBack()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var circleHolder = new Holder { Value = new Circle { Radius = 1 } };
        var listHolder = new Holder { Value = new List<int> { 1, 2 } };
        string circleType = Name<Circle>();
        string listType = Name<List<int>>();

        string Write(Holder holder, JsonSerializer.TypeInfoFormat format, JsonSerializer.ValueFieldName arrayName = JsonSerializer.ValueFieldName.Value) =>
            new JsonSerializer(new JsonSerializer.Settings { typeInfoFormat = format, arrayValueFieldName = arrayName }).Serialize(holder);

        Assert.Equal($"{{\"Value\":{{\"$type\":\"{circleType}\",\"Radius\":1}}}}", Write(circleHolder, JsonSerializer.TypeInfoFormat.InlineForObjects));
        Assert.Equal($"{{\"Value\":{{\"$type\":\"{listType}\",\"$value\":[1,2]}}}}", Write(listHolder, JsonSerializer.TypeInfoFormat.InlineForObjects));
        Assert.Equal($"{{\"Value\":{{\"$type\":\"{circleType}\",\"$value\":{{\"Radius\":1}}}}}}", Write(circleHolder, JsonSerializer.TypeInfoFormat.AlwaysEnvelope));
        Assert.Equal($"{{\"Value\":{{\"$type\":\"{circleType}\",\"Radius\":1}}}}", Write(circleHolder, JsonSerializer.TypeInfoFormat.OnlyInlineForObjects));
        Assert.Equal("{\"Value\":[1,2]}", Write(listHolder, JsonSerializer.TypeInfoFormat.OnlyInlineForObjects));
        Assert.Equal($"{{\"Value\":{{\"$type\":\"{listType}\",\"$values\":[1,2]}}}}", Write(listHolder, JsonSerializer.TypeInfoFormat.InlineForObjects, JsonSerializer.ValueFieldName.Values));

        var deserializer = new JsonDeserializer(ReadSettings());
        foreach (var format in new[] { JsonSerializer.TypeInfoFormat.InlineForObjects, JsonSerializer.TypeInfoFormat.AlwaysEnvelope, JsonSerializer.TypeInfoFormat.OnlyInlineForObjects })
        {
            Assert.True(deserializer.TryDeserialize(Write(circleHolder, format), out Holder circleCopy));
            Assert.Equal(1, Assert.IsType<Circle>(circleCopy.Value).Radius);
        }
        foreach (var arrayName in new[] { JsonSerializer.ValueFieldName.Value, JsonSerializer.ValueFieldName.Values })
        {
            Assert.True(deserializer.TryDeserialize(Write(listHolder, JsonSerializer.TypeInfoFormat.AlwaysEnvelope, arrayName), out Holder listCopy));
            Assert.Equal(new List<int> { 1, 2 }, Assert.IsType<List<int>>(listCopy.Value));
        }
    }

    [Fact]
    public void TypeNames_Formats()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string Write(JsonSerializer.TypeNameFormat format) =>
            new JsonSerializer(new JsonSerializer.Settings { typeNameFormat = format }).Serialize(new Holder { Value = new List<string> { "a" } });

        Assert.Contains("\"$type\":\"System.Collections.Generic.List<System.String>\"", Write(JsonSerializer.TypeNameFormat.Simplified));
        Assert.Contains("\"$type\":\"System.Collections.Generic.List`1[[System.String", Write(JsonSerializer.TypeNameFormat.FullName));

        string assemblyQualified = new JsonSerializer(new JsonSerializer.Settings { typeNameFormat = JsonSerializer.TypeNameFormat.AssemblyQualified })
            .Serialize(new Holder { Value = new Customer() });
        Assert.Contains($"\"$type\":\"{typeof(Customer).FullName}, {typeof(Customer).Assembly.GetName().Name}\"", assemblyQualified);
        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize(assemblyQualified, out Holder copy));
        Assert.IsType<Customer>(copy.Value);
    }

    [Fact]
    public void CustomTypeNames_RoundTrip()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Circle>(t => t.SetCustomTypeName("circle"));
        var readSettings = ReadSettings();
        readSettings.AddCustomTypeName("circle", typeof(Circle));

        string json = new JsonSerializer(writeSettings).Serialize(new Holder { Value = new Circle { Radius = 2 } });
        Assert.Equal("{\"Value\":{\"$type\":\"circle\",\"Radius\":2}}", json);
        Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out Holder copy));
        Assert.Equal(2, Assert.IsType<Circle>(copy.Value).Radius);
    }

    [Fact]
    public void PredefinedAliasSets_AreActiveByDefaultAndCanBeCleared()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var guid = Guid.NewGuid();

        var deserializer = new JsonDeserializer(ReadSettings());

        Assert.True(deserializer.TryDeserialize("{\"Value\":{\"$type\":\"Int32\",\"$value\":5}}", out Holder int32));
        Assert.Equal(5, Assert.IsType<int>(int32.Value));
        Assert.True(deserializer.TryDeserialize("{\"Value\":{\"$type\":\"short\",\"$value\":5}}", out Holder keyword));
        Assert.Equal((short)5, Assert.IsType<short>(keyword.Value));
        Assert.True(deserializer.TryDeserialize($"{{\"Value\":{{\"$type\":\"uuid\",\"$value\":\"{guid}\"}}}}", out Holder uuid));
        Assert.Equal(guid, Assert.IsType<Guid>(uuid.Value));

        var cleared = ReadSettings();
        cleared.ClearCustomTypeNames();
        Assert.True(new JsonDeserializer(cleared).TryDeserialize($"{{\"Value\":{{\"$type\":\"uuid\",\"$value\":\"{guid}\"}}}}", out Holder unknownAlias));
        Assert.IsNotType<Guid>(unknownAlias.Value);

        cleared.AddCommonCrossLanguageTypeNames();
        Assert.True(new JsonDeserializer(cleared).TryDeserialize($"{{\"Value\":{{\"$type\":\"uuid\",\"$value\":\"{guid}\"}}}}", out Holder reAdded));
        Assert.IsType<Guid>(reAdded.Value);
    }

    [Fact]
    public void ReadingTypeInfo_ProposedTypeModes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "{\"Value\":{\"$type\":\"circle\",\"Radius\":2}}";
        JsonDeserializer Create(JsonDeserializer.Settings.ProposedTypeMode mode)
        {
            var settings = ReadSettings();
            settings.proposedTypeMode = mode;
            settings.AddCustomTypeName("circle", typeof(Circle));
            return new JsonDeserializer(settings);
        }
        Assert.Equal(JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable, ReadSettings().proposedTypeMode);

        Assert.True(Create(JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable).TryDeserialize(json, out Holder reasonable));
        Assert.IsType<Circle>(reasonable.Value);
        Assert.True(Create(JsonDeserializer.Settings.ProposedTypeMode.CheckAlways).TryDeserialize(json, out Holder always));
        Assert.IsType<Circle>(always.Value);
        Assert.True(Create(JsonDeserializer.Settings.ProposedTypeMode.Ignore).TryDeserialize(json, out Holder ignored));
        Assert.IsNotType<Circle>(ignored.Value);

        var perType = ReadSettings();
        perType.AddCustomTypeName("circle", typeof(Circle));
        perType.ConfigureType<object>(t => t.SetProposedTypeHandling(false));
        Assert.True(new JsonDeserializer(perType).TryDeserialize(json, out Holder perTypeIgnored));
        Assert.IsNotType<Circle>(perTypeIgnored.Value);
    }

    [Fact]
    public void TypeSafety_ForbiddenTypesAreActiveOutOfTheBox()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonDeserializer.Settings { logCatchedExceptions = false };
        string json = $"{{\"Value\":{{\"$type\":\"{typeof(System.Diagnostics.Process).AssemblyQualifiedName}\"}}}}";
        new JsonDeserializer(settings).TryDeserialize(json, out Holder holder);
        Assert.IsNotType<System.Diagnostics.Process>(holder?.Value);

        settings.AddForbiddenType(typeof(Circle));
        new JsonDeserializer(settings).TryDeserialize($"{{\"Value\":{{\"$type\":\"{Name<Circle>()}\",\"Radius\":2}}}}", out Holder forbidden);
        Assert.IsNotType<Circle>(forbidden?.Value);

        // Registering a custom type name for a forbidden type is a contradictory configuration and fails fast.
        settings.AddCustomTypeName("circle", typeof(Circle));
        var exception = Assert.ThrowsAny<Exception>(() => new JsonDeserializer(settings));
        Assert.Contains("forbidden", exception.Message);
    }

    [Fact]
    public void TypeSafety_WhitelistForProposedTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = $"{{\"Value\":{{\"$type\":\"{Name<Circle>()}\",\"Radius\":2}}}}";
        JsonDeserializer.Settings Create()
        {
            var settings = new JsonDeserializer.Settings
            {
                logCatchedExceptions = false,
                typeWhitelistMode = JsonDeserializer.Settings.TypeWhitelistMode.ForProposedTypesOnly
            };
            settings.AddAllowedNamespacePrefix("MyApp.Models");
            return settings;
        }

        new JsonDeserializer(Create()).TryDeserialize(json, out Holder rejected);
        Assert.IsNotType<Circle>(rejected?.Value);

        // Explicitly registered custom type names are trusted without the whitelist check.
        var customName = Create();
        customName.AddCustomTypeName("circle", typeof(Circle));
        Assert.True(new JsonDeserializer(customName).TryDeserialize("{\"Value\":{\"$type\":\"circle\",\"Radius\":2}}", out Holder byCustomName));
        Assert.IsType<Circle>(byCustomName.Value);

        var allowedType = Create();
        allowedType.AddAllowedType<Circle>();
        Assert.True(new JsonDeserializer(allowedType).TryDeserialize(json, out Holder allowed));
        Assert.IsType<Circle>(allowed.Value);

        var allowedPrefix = Create();
        allowedPrefix.AddAllowedNamespacePrefix("FeatureLoom.Serialization");
        Assert.True(new JsonDeserializer(allowedPrefix).TryDeserialize(json, out Holder allowedByPrefix));
        Assert.IsType<Circle>(allowedByPrefix.Value);
    }
}

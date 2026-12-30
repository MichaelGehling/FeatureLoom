using FeatureLoom.Helpers;
using System;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and statements of FeatureLoom.Core/Serialization/docs/05-type-mappings.md.
/// </summary>
public class SerializationDocs05TypeMappingsTests : SerializationDocsTestBase
{
    static JsonDeserializer.Settings ReadSettings() => new() { rethrowExceptions = true, logCatchedExceptions = false };

    public class LegacyShape : IShape { public int Sides; }

    public readonly struct ItemId
    {
        public readonly int Number;
        public ItemId(int number) => Number = number;

        public static bool TryParse(string s, out ItemId id)
        {
            id = default;
            if (s == null || !s.StartsWith("item-") || !int.TryParse(s.Substring(5), out int number)) return false;
            id = new ItemId(number);
            return true;
        }
    }

    [Fact]
    public void SingleMapping_ReadsEveryInterfaceValueAsMappedType_WithLocalSettings()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.ConfigureType<IShape>(t => t.SetInstanceTypeMapping<Circle>());
        Assert.True(new JsonDeserializer(settings).TryDeserialize("{\"Radius\":2}", out IShape shape));
        Assert.Equal(2, Assert.IsType<Circle>(shape).Radius);

        var localSettings = ReadSettings();
        localSettings.ConfigureType<IShape>(t => t.SetInstanceTypeMapping<Circle>(c => c.ConfigureMember<double>(nameof(Circle.Radius), m => m.OverrideName("r"))));
        Assert.True(new JsonDeserializer(localSettings).TryDeserialize("[{\"r\":3}]", out IShape[] shapes));
        Assert.Equal(3, Assert.IsType<Circle>(shapes[0]).Radius);
        // The local settings apply only through the mapping, not to Circle itself.
        Assert.True(new JsonDeserializer(localSettings).TryDeserialize("{\"Radius\":4,\"r\":5}", out Circle circle));
        Assert.Equal(4, circle.Radius);
    }

    [Fact]
    public void InferenceFromFieldNames_SelectsTheFittingOption()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.ConfigureType<IShape>(t =>
        {
            t.AddInstanceTypeMappingOption<Circle>();
            t.AddInstanceTypeMappingOption<Rectangle>();
        });
        var deserializer = new JsonDeserializer(settings);

        Assert.True(deserializer.TryDeserialize("{\"Radius\": 2}", out IShape circle));
        Assert.Equal(2, Assert.IsType<Circle>(circle).Radius);
        Assert.True(deserializer.TryDeserialize("{\"Width\": 3, \"Height\": 4}", out IShape rectangle));
        var r = Assert.IsType<Rectangle>(rectangle);
        Assert.Equal(3, r.Width);
        Assert.Equal(4, r.Height);
    }

    static JsonDeserializer CreateDiscriminatorDeserializer()
    {
        var settings = ReadSettings();
        settings.ConfigureType<IShape>(t =>
        {
            t.AddInstanceTypeMappingOption<Circle, string>("kind", v => v == "circle");
            t.AddInstanceTypeMappingOption<Rectangle, string>("kind", v => v == "rectangle", r =>
                r.ConfigureMember<double>(nameof(Rectangle.Width), m => m.OverrideName("w")));
            t.AddInstanceTypeMappingOption<LegacyShape>();   // fallback via field-name inference
        });
        return new JsonDeserializer(settings);
    }

    [Fact]
    public void DiscriminatorFields_AtAnyPosition_WithLocalSettingsAndFallback()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = CreateDiscriminatorDeserializer();

        Assert.True(deserializer.TryDeserialize("{\"kind\":\"circle\",\"Radius\":2}", out IShape circle));
        Assert.Equal(2, Assert.IsType<Circle>(circle).Radius);

        // Discriminator not first, local member name applied.
        Assert.True(deserializer.TryDeserialize("{\"w\":3,\"Height\":4,\"kind\":\"rectangle\"}", out IShape rectangle));
        var r = Assert.IsType<Rectangle>(rectangle);
        Assert.Equal(3, r.Width);
        Assert.Equal(4, r.Height);

        // Absent discriminator: field-name inference.
        Assert.True(deserializer.TryDeserialize("{\"Sides\":5}", out IShape legacy));
        Assert.Equal(5, Assert.IsType<LegacyShape>(legacy).Sides);
    }

    [Fact]
    public void DiscriminatorFields_NotReadableValue_ExcludesOnlyThatOption()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.ConfigureType<IShape>(t =>
        {
            t.AddInstanceTypeMappingOption<Rectangle, int>("version", v => v >= 2);
            t.AddInstanceTypeMappingOption<Circle, string>("version", v => v == "old");
        });
        var deserializer = new JsonDeserializer(settings);

        Assert.True(deserializer.TryDeserialize("{\"version\":3}", out IShape v3));
        Assert.IsType<Rectangle>(v3);
        Assert.True(deserializer.TryDeserialize("{\"version\":\"old\"}", out IShape old));
        Assert.IsType<Circle>(old);
    }

    [Fact]
    public void DiscriminatorFields_SameField_FirstTrueInRegistrationOrderWins()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.ConfigureType<IShape>(t =>
        {
            t.AddInstanceTypeMappingOption<Rectangle, int>("v", v => v >= 1);
            t.AddInstanceTypeMappingOption<Circle, int>("v", v => v >= 2);
        });
        Assert.True(new JsonDeserializer(settings).TryDeserialize("{\"v\":5}", out IShape shape));
        Assert.IsType<Rectangle>(shape);
    }

    static JsonDeserializer CreateValueMappingDeserializer()
    {
        var settings = ReadSettings();
        settings.ConfigureType<object>(t =>
        {
            // predicate: inspect as long, then read with the normal int reader
            t.AddInstanceTypeMappingValueOption<long, int>(v => v >= int.MinValue && v <= int.MaxValue);

            // converter: produce the result directly
            t.AddInstanceTypeMappingValueOption<string, ItemId>(
                (string s, out ItemId id) => ItemId.TryParse(s, out id));
        });
        return new JsonDeserializer(settings);
    }

    [Fact]
    public void WholeValueMappings_PredicateAndConverter_FallThroughOnFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = CreateValueMappingDeserializer();

        Assert.True(deserializer.TryDeserialize("5", out object small));
        Assert.Equal(5, Assert.IsType<int>(small));
        Assert.True(deserializer.TryDeserialize("\"item-3\"", out object item));
        Assert.Equal(3, Assert.IsType<ItemId>(item).Number);

        // Failed or unreadable options fall through: the default object reader decides.
        Assert.True(deserializer.TryDeserialize("\"other\"", out object other));
        Assert.Equal("other", other);
        Assert.True(deserializer.TryDeserialize("5000000000", out object big));
        Assert.IsNotType<int>(big);
        Assert.Equal(5000000000L, Convert.ToInt64(big));
    }

    [Fact]
    public void StringValueMappings_AreOptInAndStrict()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var guid = Guid.NewGuid();
        string guidJson = $"\"{guid}\"";
        const string offsetJson = "\"2024-05-06T07:08:09+02:00\"";

        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize(guidJson, out object off));
        Assert.IsType<string>(off);

        var settings = ReadSettings();
        settings.ConfigureType<object>(t => t.AddDefaultStringValueMappings(
            JsonDeserializer.StringValueMappings.Guid |
            JsonDeserializer.StringValueMappings.DateTimeOffset));
        var deserializer = new JsonDeserializer(settings);

        Assert.True(deserializer.TryDeserialize(guidJson, out object g));
        Assert.Equal(guid, Assert.IsType<Guid>(g));
        Assert.True(deserializer.TryDeserialize(offsetJson, out object d));
        Assert.Equal(new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(2)), Assert.IsType<DateTimeOffset>(d));
        // Not enabled / not strict: stay strings.
        Assert.True(deserializer.TryDeserialize("\"00:00:05\"", out object timeSpan));
        Assert.IsType<string>(timeSpan);
        Assert.True(deserializer.TryDeserialize($"\"{guid} \"", out object almostGuid));
        Assert.IsType<string>(almostGuid);
    }

    [Fact]
    public void StringValueMappings_ExplicitValueMappingsRunFirst()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.ConfigureType<object>(t =>
        {
            t.AddDefaultStringValueMappings(JsonDeserializer.StringValueMappings.All);
            t.AddInstanceTypeMappingValueOption<string, ItemId>((string s, out ItemId id) => { id = new ItemId(1); return s.Length == 36; });
        });
        Assert.True(new JsonDeserializer(settings).TryDeserialize($"\"{Guid.NewGuid()}\"", out object value));
        Assert.IsType<ItemId>(value);
    }

    [Fact]
    public void Precedence_ValidTypeInfoWinsUnlessProposedTypesAreDeactivated()
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "{\"$type\":\"rect\",\"Width\":1,\"Radius\":2}";

        var settings = ReadSettings();
        settings.AddCustomTypeName("rect", typeof(Rectangle));
        settings.ConfigureType<IShape>(t => t.SetInstanceTypeMapping<Circle>());
        Assert.True(new JsonDeserializer(settings).TryDeserialize(json, out IShape proposed));
        Assert.Equal(1, Assert.IsType<Rectangle>(proposed).Width);

        settings.ConfigureType<IShape>(t => t.SetProposedTypeHandling(false));
        Assert.True(new JsonDeserializer(settings).TryDeserialize(json, out IShape mapped));
        Assert.Equal(2, Assert.IsType<Circle>(mapped).Radius);
    }

    [Fact]
    public void Precedence_ExceptionsInPredicatesFollowTheExceptionPolicy()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = ReadSettings();
        settings.ConfigureType<IShape>(t => t.AddInstanceTypeMappingOption<Circle, string>("kind", v => throw new InvalidOperationException("checker")));
        Assert.Throws<InvalidOperationException>(() => new JsonDeserializer(settings).TryDeserialize("{\"kind\":\"x\"}", out IShape _));

        settings.rethrowExceptions = false;
        Assert.False(new JsonDeserializer(settings).TryDeserialize("{\"kind\":\"x\"}", out IShape _));
    }
}

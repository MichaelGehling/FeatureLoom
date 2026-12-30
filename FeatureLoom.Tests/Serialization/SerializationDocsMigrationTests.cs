using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the checkable statements of FeatureLoom.Core/Serialization/docs/migration-from-stj.md,
/// migration-from-newtonsoft.md and feature-matrix.md.
/// </summary>
public class SerializationDocsMigrationTests : SerializationDocsTestBase
{
    public class State
    {
        private int secret;
        public string Name { get; set; }
        public State() { }
        public State(int secret) => this.secret = secret;
        public int GetSecret() => secret;
    }

    [Flags] public enum Access { None = 0, Read = 1, Write = 2 }
    public class WithEnum { public Access Access; }

    public class WithAttributes
    {
        [System.Text.Json.Serialization.JsonIgnore] public int StjIgnored = 1;
        [Newtonsoft.Json.JsonIgnore] public int NewtonsoftIgnored = 2;
        [JsonIgnore] public int FeatureLoomIgnored = 3;
    }

    public class Pair { public Customer A; public Customer B; }
    public class Node { public string Name; public Node Next; }
    public class Drawing { public List<IShape> Shapes = new(); public Dictionary<string, Customer> ByName = new(); }

    static JsonDeserializer.Settings ReadSettings() => new() { logCatchedExceptions = false };

    [Fact]
    public void Defaults_FullStateByDefault_PublicOnlyOnRequest()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.Equal(JsonSerializer.DataSelection.PublicAndPrivateFields_CleanBackingFields, new JsonSerializer.Settings().dataSelection);
        Assert.Equal(JsonDeserializer.DataAccess.PublicAndPrivateFields, new JsonDeserializer.Settings().dataAccess);

        var state = new State(42) { Name = "n" };
        string full = new JsonSerializer().Serialize(state);
        Assert.Equal("{\"secret\":42,\"Name\":\"n\"}", full);
        Assert.True(new JsonDeserializer().TryDeserialize(full, out State copy));
        Assert.Equal(42, copy.GetSecret());

        string publicOnly = new JsonSerializer(s => s.dataSelection = JsonSerializer.DataSelection.PublicFieldsAndProperties).Serialize(state);
        Assert.Equal("{\"Name\":\"n\"}", publicOnly);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(state), publicOnly);
        Assert.True(new JsonDeserializer(s => s.dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties).TryDeserialize(full, out State publicCopy));
        Assert.Equal(0, publicCopy.GetSecret());
        Assert.Equal("n", publicCopy.Name);
    }

    [Fact]
    public void Defaults_LenientReading_StrictRejects()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var lenient = new JsonDeserializer(ReadSettings());
        var strict = new JsonDeserializer(new JsonDeserializer.Settings { strict = true, logCatchedExceptions = false });

        Assert.True(lenient.TryDeserialize("\"42\"", out int number));
        Assert.Equal(42, number);
        Assert.False(strict.TryDeserialize("\"42\"", out int _));

        Assert.True(lenient.TryDeserialize("[1,2,]", out int[] items));
        Assert.Equal(new[] { 1, 2 }, items);
        Assert.False(strict.TryDeserialize("[1,2,]", out int[] _));

        Assert.True(lenient.TryDeserialize("\"a\tb\"", out string control));
        Assert.Equal("a\tb", control);
        Assert.False(strict.TryDeserialize("\"a\tb\"", out string _));
        Assert.True(lenient.TryDeserialize("\"a\\qb\"", out string _));
        Assert.False(strict.TryDeserialize("\"a\\qb\"", out string _));
    }

    [Fact]
    public void Defaults_ErrorsReturnFalse_RethrowOnRequest()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.False(new JsonDeserializer(ReadSettings()).TryDeserialize("{\"Sku\":", out OrderItem _));
        Assert.ThrowsAny<Exception>(() => new JsonDeserializer(new JsonDeserializer.Settings { rethrowExceptions = true, logCatchedExceptions = false })
            .TryDeserialize("{\"Sku\":", out OrderItem _));
    }

    [Fact]
    public void Enums_NumbersByDefault_ReaderAcceptsNamesNumbersAndFlags()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var value = new WithEnum { Access = Access.Read | Access.Write };
        Assert.Equal("{\"Access\":3}", new JsonSerializer().Serialize(value));
        Assert.Equal("{\"Access\":\"Read, Write\"}", new JsonSerializer(new JsonSerializer.Settings { enumAsString = true }).Serialize(value));

        var deserializer = new JsonDeserializer(ReadSettings());
        Assert.True(deserializer.TryDeserialize("{\"Access\":\"Write\"}", out WithEnum byName));
        Assert.Equal(Access.Write, byName.Access);
        Assert.True(deserializer.TryDeserialize("{\"Access\":\"Read, Write\"}", out WithEnum byFlags));
        Assert.Equal(Access.Read | Access.Write, byFlags.Access);
        Assert.True(deserializer.TryDeserialize("{\"Access\":3}", out WithEnum byNumber));
        Assert.Equal(Access.Read | Access.Write, byNumber.Access);
        Assert.True(deserializer.TryDeserialize("{\"Access\":64}", out WithEnum undefined));
        Assert.Equal((Access)64, undefined.Access);
    }

    [Fact]
    public void Attributes_OnlyFeatureLoomAttributesAreEvaluated()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.Equal("{\"StjIgnored\":1,\"NewtonsoftIgnored\":2}", new JsonSerializer().Serialize(new WithAttributes()));
    }

    [Fact]
    public void Rename_SharedByBothSides()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializerSettings = new JsonSerializer.Settings();
        var deserializerSettings = new JsonDeserializer.Settings();
        serializerSettings.ConfigureType<Customer>(t => t.ConfigureMember<string>("Email", m => m.OverrideName("mail")));
        deserializerSettings.ConfigureType<Customer>(t => t.ConfigureMember<string>("Email", m => m.OverrideName("mail")));

        string json = new JsonSerializer(serializerSettings).Serialize(new Customer { Name = "Ann", Email = "a@x" });
        Assert.Equal("{\"Name\":\"Ann\",\"mail\":\"a@x\"}", json);
        Assert.True(new JsonDeserializer(deserializerSettings).TryDeserialize(json, out Customer copy));
        Assert.Equal("a@x", copy.Email);
    }

    [Fact]
    public void Polymorphism_TypeInfoMustComeFirstByDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        string typeFirst = new JsonSerializer().Serialize<IShape>(new Circle { Radius = 1 });
        Assert.StartsWith("{\"$type\":", typeFirst);
        Assert.True(deserializer.TryDeserialize(typeFirst, out IShape first));
        Assert.Equal(1, Assert.IsType<Circle>(first).Radius);

        int typeEnd = typeFirst.IndexOf(",\"Radius\"");
        string typeLast = "{\"Radius\":1," + typeFirst.Substring(1, typeEnd - 1) + "}";
        Assert.False(deserializer.TryDeserialize(typeLast, out IShape _));
    }

    [Fact]
    public void NewtonsoftDefaults_TypeNameFormatAndArrayValueFieldName()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings
        {
            typeInfoHandling = JsonSerializer.TypeInfoHandling.AddAllTypeInfo,
            typeNameFormat = JsonSerializer.TypeNameFormat.AssemblyQualified,
            arrayValueFieldName = JsonSerializer.ValueFieldName.Values
        };
        string json = new JsonSerializer(settings).Serialize(new List<int> { 1 });
        Assert.Contains("\"$values\":[", json);
        Assert.Contains(", ", json);
        Assert.Contains("\"$value\":[", new JsonSerializer(s => s.typeInfoHandling = JsonSerializer.TypeInfoHandling.AddAllTypeInfo).Serialize(new List<int> { 1 }));
    }

    [Fact]
    public void NewtonsoftPayloadWithTypesAndReferences_IsReadUnchanged()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var ann = new Customer { Name = "Ann" };
        var drawing = new Drawing { Shapes = { new Circle { Radius = 1 }, new Rectangle { Width = 2, Height = 3 } }, ByName = { ["ann"] = ann, ["again"] = ann } };
        string json = Newtonsoft.Json.JsonConvert.SerializeObject(drawing, new Newtonsoft.Json.JsonSerializerSettings
        {
            TypeNameHandling = Newtonsoft.Json.TypeNameHandling.All,
            PreserveReferencesHandling = Newtonsoft.Json.PreserveReferencesHandling.All
        });
        Assert.Contains("\"$values\"", json);
        Assert.Contains("\"$id\"", json);
        Assert.Contains(typeof(Circle).Assembly.GetName().Name, json);

        var settings = ReadSettings();
        settings.rethrowExceptions = true;
        settings.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault;
        Assert.True(new JsonDeserializer(settings).TryDeserialize(json, out Drawing copy));
        Assert.Equal(1, Assert.IsType<Circle>(copy.Shapes[0]).Radius);
        Assert.Equal(3, Assert.IsType<Rectangle>(copy.Shapes[1]).Height);
        Assert.Equal(new[] { "ann", "again" }, copy.ByName.Keys);
        Assert.Same(copy.ByName["ann"], copy.ByName["again"]);
    }

    [Fact]
    public void References_IdBasedIsTheStjAndNewtonsoftWireFormat()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var ann = new Customer { Name = "Ann" };
        var pair = new Pair { A = ann, B = ann };
        string featureLoom = new JsonSerializer(s =>
        {
            s.referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef;
            s.referenceFormat = JsonSerializer.ReferenceFormat.IdBased;
        }).Serialize(pair);

        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(pair, new System.Text.Json.JsonSerializerOptions
        {
            IncludeFields = true,
            ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve
        }), featureLoom);
        Assert.Equal(Newtonsoft.Json.JsonConvert.SerializeObject(pair, new Newtonsoft.Json.JsonSerializerSettings
        {
            PreserveReferencesHandling = Newtonsoft.Json.PreserveReferencesHandling.Objects
        }), featureLoom);
    }

    [Fact]
    public void References_LoopHandlingCounterparts()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var node = new Node { Name = "n" };
        node.Next = node;

        string replacedByNull = new JsonSerializer(s => s.referenceCheck = JsonSerializer.ReferenceCheck.OnLoopReplaceByNull).Serialize(node);
        Assert.Equal("{\"Name\":\"n\",\"Next\":null}", replacedByNull);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(node, new System.Text.Json.JsonSerializerOptions
        {
            IncludeFields = true,
            ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
        }), replacedByNull);
        // Newtonsoft's ReferenceLoopHandling.Ignore drops the member instead.
        Assert.Equal("{\"Name\":\"n\"}", Newtonsoft.Json.JsonConvert.SerializeObject(node, new Newtonsoft.Json.JsonSerializerSettings
        {
            ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore
        }));

        Assert.ThrowsAny<Exception>(() => new JsonSerializer(s => s.referenceCheck = JsonSerializer.ReferenceCheck.OnLoopThrowException).Serialize(node));
        // NoRefCheck ends with an exception at maxDepth instead of a stack overflow.
        Assert.ThrowsAny<Exception>(() => new JsonSerializer().Serialize(node));
    }

    [Fact]
    public void NamingPolicy_ByRuleForWholeSubtreeOfRootType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        static string Camel(string name) => char.ToLowerInvariant(name[0]) + name.Substring(1);
        var serializerSettings = new JsonSerializer.Settings();
        var deserializerSettings = new JsonDeserializer.Settings();
        serializerSettings.ConfigureType<Order>(t => t.ConfigureRecursively(r => r.OverrideMemberNames(Camel)));
        deserializerSettings.ConfigureType<Order>(t => t.ConfigureRecursively(r => r.OverrideMemberNames(Camel)));

        var order = CreateOrder();
        string json = new JsonSerializer(serializerSettings).Serialize(order);
        Assert.StartsWith("{\"id\":7,\"customer\":{\"name\":\"Ann\",\"email\":", json);
        Assert.Contains("\"items\":[{\"sku\":\"X\",\"quantity\":2}]", json);
        Assert.True(new JsonDeserializer(deserializerSettings).TryDeserialize(json, out Order copy));
        Assert.Equal("Ann", copy.Customer.Name);
        Assert.Equal(2, copy.Items[0].Quantity);
    }

    [Fact]
    public void NotAvailable_CaseInsensitiveMatchingAndNullSkipping()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize("{\"name\":\"Ann\",\"Email\":\"a@x\"}", out Customer customer));
        Assert.Null(customer.Name);
        Assert.Equal("a@x", customer.Email);

        Assert.Equal("{\"Name\":\"Ann\",\"Email\":null}", new JsonSerializer().Serialize(new Customer { Name = "Ann" }));
    }

    [Fact]
    public void UntypedJson_ReadsIntoPlainObjects_AndFragments()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(ReadSettings());
        Assert.True(deserializer.TryDeserialize("{\"a\":{\"b\":[1,2]},\"raw\":{\"x\":1}}", out Dictionary<string, JsonFragment> fragments));
        Assert.Equal("{\"x\":1}", fragments["raw"].JsonString);

        Assert.True(deserializer.TryDeserialize("{\"a\":{\"b\":[1,2]}}", out object tree));
        var inner = Assert.IsType<Dictionary<string, object>>(Assert.IsType<Dictionary<string, object>>(tree)["a"]);
        Assert.IsType<int[]>(inner["b"]);
    }
}

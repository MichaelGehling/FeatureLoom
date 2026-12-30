using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Globalization;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and statements of FeatureLoom.Core/Serialization/docs/04-custom-writers-readers.md.
/// </summary>
public class SerializationDocs04CustomWritersReadersTests : SerializationDocsTestBase
{
    static JsonDeserializer.Settings ReadSettings() => new() { rethrowExceptions = true, logCatchedExceptions = false };

    static void ConfigureMoneyWriter(JsonSerializer.Settings writeSettings) =>
        writeSettings.ConfigureType<Money>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareValueWriter<Money>((w, m) => w.WriteString($"{m.Amount.ToString(CultureInfo.InvariantCulture)} {m.Currency}"))));

    static void ConfigureCustomerWriter(JsonSerializer.Settings writeSettings) =>
        writeSettings.ConfigureType<Customer>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<Customer>(o => o
                .AddField("name", c => c.Name)
                .AddField("mail", c => c.Email))));

    [Fact]
    public void SideBySide_ValueTypeAsString_RoundTrips()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        ConfigureMoneyWriter(writeSettings);

        var readSettings = ReadSettings();
        readSettings.ConfigureType<Money>(t => t.SetCustomTypeReader(prep =>
            prep.PrepareValueReader(api =>
            {
                if (!api.TryReadStringValueOrNull(out string s)) throw new FormatException("Expected string");
                if (s == null) return default;   // JSON null
                var parts = s.Split(' ');
                return new Money { Amount = decimal.Parse(parts[0], CultureInfo.InvariantCulture), Currency = parts[1] };
            })));

        string json;
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            // A comma-decimal culture proves the writer is culture-independent, like the reader.
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            json = new JsonSerializer(writeSettings).Serialize(new Money { Amount = 12.5m, Currency = "EUR" });
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
        Assert.Equal("\"12.5 EUR\"", json);

        var deserializer = new JsonDeserializer(readSettings);
        Assert.True(deserializer.TryDeserialize(json, out Money money));
        Assert.Equal(12.5m, money.Amount);
        Assert.Equal("EUR", money.Currency);

        Assert.True(deserializer.TryDeserialize("null", out Money nullMoney));
        Assert.Equal(default, nullMoney);
    }

    [Fact]
    public void SideBySide_ObjectWithSelectedFields_RoundTrips_AndDirectionsAreIndependent()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        ConfigureCustomerWriter(writeSettings);

        var readSettings = ReadSettings();
        readSettings.ConfigureType<Customer>(t => t.SetCustomTypeReader(prep =>
            prep.PrepareObjectReader<Customer>(o => o
                .AddField<string>("name", (c, v) => { c.Name = v; return c; })
                .AddField<string>("mail", (c, v) => { c.Email = v; return c; }))));

        string json = new JsonSerializer(writeSettings).Serialize(new Customer { Name = "Ann", Email = "ann@example.com" });
        Assert.Equal("{\"name\":\"Ann\",\"mail\":\"ann@example.com\"}", json);

        Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out Customer copy));
        Assert.Equal("Ann", copy.Name);
        Assert.Equal("ann@example.com", copy.Email);

        // Only the writer is configured: the default reader does not know "name"/"mail".
        Assert.True(new JsonDeserializer(ReadSettings()).TryDeserialize(json, out Customer defaultRead));
        Assert.Null(defaultRead.Name);
    }

    [Fact]
    public void ValueWriteApi_HasNoStructuralTokens()
    {
        foreach (var name in new[] { "OpenObject", "CloseObject", "OpenArray", "CloseArray", "WriteComma", "WriteColon", "WriteFieldName" })
        {
            Assert.DoesNotContain(typeof(JsonSerializer.ValueWriteApi).GetMethods(), m => m.Name == name);
            Assert.Contains(typeof(JsonSerializer.RawWriteApi).GetMethods(), m => m.Name == name);
        }
    }

    static void ConfigureNestedOrderWriter(JsonSerializer.Settings writeSettings) =>
        writeSettings.ConfigureType<Order>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<Order>(o => o
                .AddField("id", x => x.Id)
                .AddObject("total", x => x.Total, m => m
                    .AddField("amount", t => t.Amount)
                    .AddField("currency", t => t.Currency))
                .AddArray("tags", x => x.Tags)
                .AddArray("items", x => x.Items, i => i
                    .AddField("sku", it => it.Sku)
                    .AddField("qty", it => it.Quantity)))));

    [Fact]
    public void NestedObjectsAndArrays_WriteDocumentedJson_AndNullsBecomeJsonNull()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        ConfigureNestedOrderWriter(writeSettings);
        var serializer = new JsonSerializer(writeSettings);

        Assert.Equal("{\"id\":7,\"total\":{\"amount\":12,\"currency\":\"EUR\"},\"tags\":[\"a\",\"b\"],\"items\":[{\"sku\":\"X\",\"qty\":2}]}",
            serializer.Serialize(CreateOrder()));

        var order = CreateOrder();
        order.Tags = null;
        order.Items = new List<OrderItem> { null };
        Assert.Equal("{\"id\":7,\"total\":{\"amount\":12,\"currency\":\"EUR\"},\"tags\":null,\"items\":[null]}", serializer.Serialize(order));
        order.Items = null;
        Assert.Contains("\"items\":null", serializer.Serialize(order));
    }

    [Fact]
    public void FlatteningAndUnflattening_RoundTrips()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Order>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<Order>(o => o
                .AddField("id", x => x.Id)
                .AddField("customerName", x => x.Customer?.Name)
                .AddField("amount", x => x.Total.Amount)
                .AddField("currency", x => x.Total.Currency))));

        var readSettings = ReadSettings();
        readSettings.ConfigureType<Order>(t => t.SetCustomTypeReader(prep =>
            prep.PrepareObjectReader<Order>(o => o
                .AddField<int>("id", (x, v) => { x.Id = v; return x; })
                .AddField<string>("customerName", (x, v) => { (x.Customer ??= new Customer()).Name = v; return x; })
                .AddField<decimal>("amount", (x, v) => { x.Total.Amount = v; return x; })
                .AddField<string>("currency", (x, v) => { x.Total.Currency = v; return x; }))));

        string json = new JsonSerializer(writeSettings).Serialize(CreateOrder());
        Assert.Equal("{\"id\":7,\"customerName\":\"Ann\",\"amount\":12,\"currency\":\"EUR\"}", json);

        Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out Order copy));
        Assert.Equal(7, copy.Id);
        Assert.Equal("Ann", copy.Customer.Name);
        Assert.Equal(12m, copy.Total.Amount);
        Assert.Equal("EUR", copy.Total.Currency);
    }

    [Fact]
    public void AddExistingFields_Writer_AddsAroundDefaultMembers_AndMemberSettingsStillApply()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Customer>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<Customer>(o => o
                .AddField("kind", _ => "customer")
                .AddExistingFields())));
        var customer = new Customer { Name = "Ann", Email = "ann@example.com" };

        Assert.Equal("{\"kind\":\"customer\",\"Name\":\"Ann\",\"Email\":\"ann@example.com\"}", new JsonSerializer(writeSettings).Serialize(customer));

        writeSettings.ConfigureType<Customer>(t =>
        {
            t.ConfigureMember<string>(nameof(Customer.Email), m => m.OverrideName("mail"));
            t.ConfigureMember<string>(nameof(Customer.Name), m => m.SetIgnore());
        });
        Assert.Equal("{\"kind\":\"customer\",\"mail\":\"ann@example.com\"}", new JsonSerializer(writeSettings).Serialize(customer));
    }

    [Fact]
    public void AddExistingFields_Reader_WithDynamicFieldsForUnknownOnes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var unknown = new List<string>();
        var readSettings = ReadSettings();
        readSettings.ConfigureType<Customer>(t => t.SetCustomTypeReader(prep =>
        {
            var readAny = prep.PrepareTypeReader<object>();
            return prep.PrepareObjectReader<Customer>(o => o
                .AddExistingFields()
                .AddDynamicFields((name, c) => { unknown.Add($"{name.AsString()}={readAny(null)}"); return c; }));
        }));

        Assert.True(new JsonDeserializer(readSettings).TryDeserialize("{\"kind\":\"customer\",\"Name\":\"Ann\",\"x\":\"y\"}", out Customer customer));
        Assert.Equal("Ann", customer.Name);
        Assert.Equal(new[] { "kind=customer", "x=y" }, unknown);
    }

    public class Person
    {
        public string Name;
        public Dictionary<string, object> Extras = new();
    }

    static Person CreatePerson() => new() { Name = "Ann", Extras = { ["age"] = 42, ["city"] = "Berlin" } };

    [Fact]
    public void DynamicProperties_WriteRuntimeNames_FlatOrNested()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Person>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<Person>(o => o
                .AddField("name", p => p.Name)
                .AddDynamicFields((dyn, p) => { foreach (var kv in p.Extras) dyn.WriteField(kv.Key, kv.Value); }))));
        Assert.Equal("{\"name\":\"Ann\",\"age\":42,\"city\":\"Berlin\"}", new JsonSerializer(writeSettings).Serialize(CreatePerson()));

        var nestedSettings = new JsonSerializer.Settings();
        nestedSettings.ConfigureType<Person>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<Person>(o => o
                .AddField("name", p => p.Name)
                .AddDynamicObject("extras", p => p.Extras, (dyn, extras) => { foreach (var kv in extras) dyn.WriteField(kv.Key, kv.Value); }))));
        var serializer = new JsonSerializer(nestedSettings);
        Assert.Equal("{\"name\":\"Ann\",\"extras\":{\"age\":42,\"city\":\"Berlin\"}}", serializer.Serialize(CreatePerson()));
        Assert.Equal("{\"name\":\"Ann\",\"extras\":null}", serializer.Serialize(new Person { Name = "Ann", Extras = null }));
        Assert.Equal("{\"name\":\"Ann\",\"extras\":{}}", serializer.Serialize(new Person { Name = "Ann" }));
    }

    [Fact]
    public void DynamicProperties_ReaderReceivesEveryUndeclaredField()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var readSettings = ReadSettings();
        readSettings.ConfigureType<Person>(t => t.SetCustomTypeReader(prep =>
        {
            var readAny = prep.PrepareTypeReader<object>();
            return prep.PrepareObjectReader<Person>(o => o
                .AddField<string>("name", (p, v) => { p.Name = v; return p; })
                .AddDynamicFields((name, p) => { p.Extras[name.AsString()] = readAny(null); return p; }));
        }));

        Assert.True(new JsonDeserializer(readSettings).TryDeserialize("{\"age\":42,\"name\":\"Ann\",\"city\":\"Berlin\"}", out Person person));
        Assert.Equal("Ann", person.Name);
        Assert.Equal(new[] { "age", "city" }, person.Extras.Keys);
        Assert.Equal("Berlin", person.Extras["city"]);
        Assert.Equal(42, Convert.ToInt32(person.Extras["age"]));
    }

    public class Payload { public int X; }
    public class Envelope { public Payload Payload; }
    public class PayloadHolder { public Envelope Envelope; public Payload Payload; }

    [Fact]
    public void DelegatingToAnotherTypesHandler_LocalSettingsDoNotLeak()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Envelope>(t => t.SetCustomTypeWriter(prep =>
        {
            var writePayload = prep.PrepareTypeWriter<Payload>(p => p.ConfigureMember<int>(nameof(Payload.X), m => m.OverrideName("x")));
            return prep.PrepareRawWriter<Envelope>((raw, e) =>
            {
                raw.OpenObject();
                raw.WriteFieldName("payload");
                writePayload(e.Payload);
                raw.CloseObject();
            });
        }));

        var holder = new PayloadHolder { Envelope = new Envelope { Payload = new Payload { X = 1 } }, Payload = new Payload { X = 2 } };
        Assert.Equal("{\"Envelope\":{\"payload\":{\"x\":1}},\"Payload\":{\"X\":2}}", new JsonSerializer(writeSettings).Serialize(holder));
    }

    [Fact]
    public void DelegatingReader_LocalSettingsDoNotLeak()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var readSettings = ReadSettings();
        readSettings.ConfigureType<Envelope>(t => t.SetCustomTypeReader(prep =>
            prep.PrepareObjectReader<Envelope>(o => o
                .AddField<Payload>("payload", (e, v) => { e.Payload = v; return e; },
                    p => p.ConfigureMember<int>(nameof(Payload.X), m => m.OverrideName("x"))))));

        Assert.True(new JsonDeserializer(readSettings).TryDeserialize("{\"Envelope\":{\"payload\":{\"x\":1}},\"Payload\":{\"X\":2,\"x\":3}}", out PayloadHolder holder));
        Assert.Equal(1, holder.Envelope.Payload.X);
        Assert.Equal(2, holder.Payload.X);
    }

    [Fact]
    public void TypeInfo_IsWrittenForAllShapes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddAllTypeInfo };
        ConfigureMoneyWriter(writeSettings);
        ConfigureCustomerWriter(writeSettings);
        writeSettings.ConfigureType<string[]>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareArrayWriter<string[], string>(a => a)));
        var serializer = new JsonSerializer(writeSettings);

        Assert.Matches("^\\{\"\\$type\":\"[^\"]+\",\"\\$value\":\"12 EUR\"\\}$", serializer.Serialize(new Money { Amount = 12, Currency = "EUR" }));
        // AddAllTypeInfo also wraps the string field written through AddField.
        Assert.Matches("^\\{\"\\$type\":\"[^\"]+\",\"name\":\\{\"\\$type\":\"System.String\",\"\\$value\":\"Ann\"\\},\"mail\":null\\}$", serializer.Serialize(new Customer { Name = "Ann" }));
        string arrayJson = serializer.Serialize(new[] { "a", "b" });
        Assert.StartsWith("{\"$type\":\"System.String[]\",\"$value\":[", arrayJson);
        Assert.EndsWith("]}", arrayJson);
    }

    public class Holder { public object Value; public Customer Customer; }
    public class SpecialCustomer : Customer { public int Level; }

    [Fact]
    public void PolymorphicMembers_UseTheWriterOfTheRuntimeType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo };
        ConfigureCustomerWriter(writeSettings);
        var serializer = new JsonSerializer(writeSettings);

        Assert.Equal("{\"Value\":{\"name\":\"Ann\",\"mail\":null},\"Customer\":null}", serializer.Serialize(new Holder { Value = new Customer { Name = "Ann" } }));
        // Pitfalls: a custom writer is not transferred to a deviating runtime type.
        Assert.Equal("{\"Value\":null,\"Customer\":{\"Level\":1,\"Name\":\"Ann\",\"Email\":null}}",
            serializer.Serialize(new Holder { Customer = new SpecialCustomer { Name = "Ann", Level = 1 } }));
    }

    [Fact]
    public void PrepareTypeInfo_WritesForeignTypeName_WhenBuiltInEnvelopeIsSuppressed()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings { typeInfoHandling = JsonSerializer.TypeInfoHandling.AddAllTypeInfo };
        writeSettings.ConfigureType<Money>(t =>
        {
            t.SetTypeInfoHandling(JsonSerializer.TypeInfoHandling.AddNoTypeInfo);
            t.SetCustomTypeWriter(prep =>
            {
                byte[] typeInfo = prep.PrepareTypeInfo("MoneyDto");
                return prep.PrepareRawWriter<Money>((raw, m) =>
                {
                    raw.OpenObject();
                    raw.WritePrepared(typeInfo);
                    raw.WriteComma();
                    raw.WriteFieldName("amount");
                    raw.WriteDecimal(m.Amount);
                    raw.CloseObject();
                });
            });
        });

        Assert.Equal("{\"$type\":\"MoneyDto\",\"amount\":12}", new JsonSerializer(writeSettings).Serialize(new Money { Amount = 12 }));
    }

    public class OrderWithRecipient { public Customer Customer; public Customer Recipient; }

    [Fact]
    public void References_WorkThroughCustomWritersAndReaders()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef;
        writeSettings.ConfigureType<OrderWithRecipient>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareObjectWriter<OrderWithRecipient>(o => o
                .AddField("buyer", x => x.Customer)
                .AddField("recipient", x => x.Recipient))));   // same Customer instance

        var customer = new Customer { Name = "Ann", Email = "ann@example.com" };
        string json = new JsonSerializer(writeSettings).Serialize(new OrderWithRecipient { Customer = customer, Recipient = customer });
        Assert.Equal("{\"buyer\":{\"Name\":\"Ann\",\"Email\":\"ann@example.com\"},\"recipient\":{\"$ref\":\"$.buyer\"}}", json);

        var readSettings = ReadSettings();
        readSettings.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault;
        readSettings.ConfigureType<OrderWithRecipient>(t => t.SetCustomTypeReader(prep =>
            prep.PrepareObjectReader<OrderWithRecipient>(o => o
                .AddField<Customer>("buyer", (x, v) => { x.Customer = v; return x; })
                .AddField<Customer>("recipient", (x, v) => { x.Recipient = v; return x; }))));
        Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out OrderWithRecipient copy));
        Assert.Equal("Ann", copy.Customer.Name);
        Assert.Same(copy.Customer, copy.Recipient);
    }

    public class Weird { public int A; }

    [Fact]
    public void RawEscapeHatch_WritesPreparedNames()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Weird>(t => t.SetCustomTypeWriter(prep =>
        {
            byte[] aName = prep.PrepareFieldName("a");                  // encoded once
            return prep.PrepareRawWriter<Weird>((raw, w) =>
            {
                raw.OpenObject();
                raw.WritePrepared(aName);
                raw.WriteInt(w.A);
                raw.CloseObject();
            });
        }));

        Assert.Equal("{\"a\":5}", new JsonSerializer(writeSettings).Serialize(new Weird { A = 5 }));
    }

    public abstract class Animal { public string Name; }
    public class Dog : Animal { }
    [AttributeUsage(AttributeTargets.Class)] public class CompactAttribute : Attribute { }
    [Compact] public class CompactA { public int V; }
    [Compact] public class CompactB { public int V; }

    [Fact]
    public void OneHandlerForManyTypes_DerivedTypesAndPredicate()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Animal>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareValueWriter<Animal>((w, a) => w.WriteString(a.Name)), handlesDerivedTypes: true));
        writeSettings.ConfigureType<object>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareValueWriter<object>((w, o) => w.WriteString("compact")), supportsType: type => type.IsDefined(typeof(CompactAttribute), false)));
        // An exact-type registration wins over a predicate match, regardless of order.
        writeSettings.ConfigureType<CompactB>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareValueWriter<CompactB>((w, b) => w.WriteString("exact"))));
        var serializer = new JsonSerializer(writeSettings);

        Assert.Equal("\"Rex\"", serializer.Serialize(new Dog { Name = "Rex" }));
        Assert.Equal("\"compact\"", serializer.Serialize(new CompactA()));
        Assert.Equal("\"exact\"", serializer.Serialize(new CompactB()));
    }

    public class Wrapper<T> { public T Value; }

    class WrapperWriter<T> : JsonSerializer.CustomTypeWriterDefinition<Wrapper<T>>
    {
        protected override JsonSerializer.CustomWriter<Wrapper<T>> Prepare(JsonSerializer.WriterPreparationApi api) =>
            api.PrepareObjectWriter<Wrapper<T>>(o => o.AddField("v", w => w.Value));
    }

    class WrapperReader<T> : JsonDeserializer.CustomTypeReaderDefinition<Wrapper<T>>
    {
        protected override JsonDeserializer.ICustomTypeReader<Wrapper<T>> Prepare(JsonDeserializer.PreparationApi api) =>
            new JsonDeserializer.CustomTypeReader<Wrapper<T>>(api.PrepareObjectReader<Wrapper<T>>(o => o.AddField<T>("v", (w, v) => { w.Value = v; return w; })));
    }

    [Fact]
    public void OpenGenericDefinitions_ArePreparedPerConstructedType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureGenericType(typeof(Wrapper<>), t => t.SetCustomTypeWriter(typeof(WrapperWriter<>)));
        var readSettings = ReadSettings();
        readSettings.ConfigureGenericType(typeof(Wrapper<>), t => t.SetCustomTypeReader(typeof(WrapperReader<>)));
        var serializer = new JsonSerializer(writeSettings);
        var deserializer = new JsonDeserializer(readSettings);

        string intJson = serializer.Serialize(new Wrapper<int> { Value = 5 });
        Assert.Equal("{\"v\":5}", intJson);
        Assert.True(deserializer.TryDeserialize(intJson, out Wrapper<int> intCopy));
        Assert.Equal(5, intCopy.Value);

        string stringJson = serializer.Serialize(new Wrapper<string> { Value = "s" });
        Assert.Equal("{\"v\":\"s\"}", stringJson);
        Assert.True(deserializer.TryDeserialize(stringJson, out Wrapper<string> stringCopy));
        Assert.Equal("s", stringCopy.Value);
    }

    [Fact]
    public void Precedence_ConstructedGenericBeatsOpenGeneric()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Wrapper<int>>(t => t.SetCustomTypeWriter(prep =>
            prep.PrepareValueWriter<Wrapper<int>>((w, x) => w.WriteInt(x.Value))));
        writeSettings.ConfigureGenericType(typeof(Wrapper<>), t => t.SetCustomTypeWriter(typeof(WrapperWriter<>)));
        var serializer = new JsonSerializer(writeSettings);

        Assert.Equal("5", serializer.Serialize(new Wrapper<int> { Value = 5 }));
        Assert.Equal("{\"v\":\"s\"}", serializer.Serialize(new Wrapper<string> { Value = "s" }));
    }

    [Fact]
    public void OpenGenericDefinitions_InvalidArity_ErrorNamesTheTypes()
    {
        var writeSettings = new JsonSerializer.Settings();
        var exception = Record.Exception(() =>
            writeSettings.ConfigureGenericType(typeof(Dictionary<,>), t => t.SetCustomTypeWriter(typeof(WrapperWriter<>))));
        Assert.NotNull(exception);
        Assert.Contains("WrapperWriter", exception.Message);
    }
}

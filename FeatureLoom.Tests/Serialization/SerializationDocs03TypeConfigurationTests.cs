using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and statements of FeatureLoom.Core/Serialization/docs/03-type-configuration.md.
/// </summary>
public class SerializationDocs03TypeConfigurationTests : SerializationDocsTestBase
{
    [Fact]
    public void ConfiguringAType_WriteAndReadUseTheSameShape()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<Customer>(t =>
        {
            t.SetDataSelection(JsonSerializer.DataSelection.PublicFieldsAndProperties);
            t.ConfigureMember<string>(nameof(Customer.Email), m => m.OverrideName("mail"));
        });

        var readSettings = new JsonDeserializer.Settings();
        readSettings.ConfigureType<Customer>(t =>
        {
            t.ConfigureMember<string>(nameof(Customer.Email), m => m.OverrideName("mail"));
        });

        string json = new JsonSerializer(writeSettings).Serialize(new Customer { Name = "Ann", Email = "ann@example.com" });
        Assert.Equal("{\"Name\":\"Ann\",\"mail\":\"ann@example.com\"}", json);
        Assert.True(new JsonDeserializer(readSettings).TryDeserialize(json, out Customer copy));
        Assert.Equal("ann@example.com", copy.Email);
    }

    public class SnakeAddress { public string zip_code; }
    public class SnakeCustomer { public string first_name; public SnakeAddress home_address; }

    static SnakeCustomer CreateSnakeCustomer() => new() { first_name = "Ann", home_address = new SnakeAddress { zip_code = "123" } };

    [Fact]
    public void OverrideMemberNames_TypeScopeRenamesDirectMembersOnly()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var writeSettings = new JsonSerializer.Settings();
        writeSettings.ConfigureType<SnakeCustomer>(t => t.OverrideMemberNames(n => n.Replace('_', '/')));

        Assert.Equal("{\"first/name\":\"Ann\",\"home/address\":{\"zip_code\":\"123\"}}", new JsonSerializer(writeSettings).Serialize(CreateSnakeCustomer()));
    }

    [Fact]
    public void OverrideMemberNames_RecursiveScopeRenamesWholeSubtree_AndOnlyTransformedNamesMatch()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var readSettings = new JsonDeserializer.Settings();
        readSettings.ConfigureType<SnakeCustomer>(t => t.ConfigureRecursively(r => r.OverrideMemberNames(n => n.Replace('_', '/'))));
        var deserializer = new JsonDeserializer(readSettings);

        Assert.True(deserializer.TryDeserialize("{\"first/name\":\"Ann\",\"home/address\":{\"zip/code\":\"123\"}}", out SnakeCustomer value));
        Assert.Equal("Ann", value.first_name);
        Assert.Equal("123", value.home_address.zip_code);

        Assert.True(deserializer.TryDeserialize("{\"first_name\":\"Ann\"}", out SnakeCustomer original));
        Assert.Null(original.first_name);
    }

    [Fact]
    public void OverrideMemberNames_Precedence_MemberOverTypeOverRecursive()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<SnakeCustomer>(t =>
        {
            t.ConfigureRecursively(r => r.OverrideMemberNames(n => "r_" + n));
            t.OverrideMemberNames(n => "t_" + n);
            t.ConfigureMember<string>(nameof(SnakeCustomer.first_name), m => m.OverrideName("fn"));
        });

        Assert.Equal("{\"fn\":\"Ann\",\"t_home_address\":{\"r_zip_code\":\"123\"}}", new JsonSerializer(settings).Serialize(CreateSnakeCustomer()));
    }

    [Fact]
    public void Members_IgnorePrivateFieldAndRename()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Order>(t =>
        {
            t.ConfigureMember<string>("internalNote", m => m.SetIgnore());         // private field
            t.ConfigureMember<Money>(nameof(Order.Total), m => m.OverrideName("sum"));
        });

        string json = new JsonSerializer(settings).Serialize(CreateOrder());
        Assert.Equal("{\"Id\":7,\"Customer\":{\"Name\":\"Ann\",\"Email\":\"ann@example.com\"},\"sum\":{\"Amount\":12,\"Currency\":\"EUR\"},\"Items\":[{\"Sku\":\"X\",\"Quantity\":2}],\"Tags\":[\"a\",\"b\"]}", json);
    }

    [Fact(Skip = "Open bug C61: JsonDeserializer ConfigureMember looks members up with Type.GetMember(name) (public only), so private fields cannot be configured on the reading side (\"Member 'internalNote' not found\"), although the deserializer reads private fields by default and the serializer accepts them.")]
    public void Members_PrivateFieldCanBeConfiguredOnTheDeserializer()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonDeserializer.Settings();
        settings.ConfigureType<Order>(t => t.ConfigureMember<string>("internalNote", m => m.OverrideName("note")));

        Assert.True(new JsonDeserializer(settings).TryDeserialize("{\"note\":\"vip\"}", out Order order));
        Assert.Equal("vip", order.GetInternalNote());
    }

    [Fact]
    public void Members_PrivateFieldConfigurationThrowsOnTheDeserializer_CurrentBehavior()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonDeserializer.Settings();
        var ex = Assert.ThrowsAny<Exception>(() => settings.ConfigureType<Order>(t => t.ConfigureMember<string>("internalNote", m => m.SetIgnore())));
        Assert.Contains("not found", ex.Message);
    }

    public class PrivateAutoProperty
    {
        private string Secret { get; set; } = "s";
        public string Visible = "v";
    }

    [Fact]
    public void Members_AutoPropertyBackingFieldIsAddressedByCleanName()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        Assert.Equal("{\"Secret\":\"s\",\"Visible\":\"v\"}", new JsonSerializer(settings).Serialize(new PrivateAutoProperty()));

        settings.ConfigureType<PrivateAutoProperty>(t => t.ConfigureMember<string>("Secret", m => m.OverrideName("x")));
        Assert.Equal("{\"x\":\"s\",\"Visible\":\"v\"}", new JsonSerializer(settings).Serialize(new PrivateAutoProperty()));
    }

    public enum Level { Info, Warn }

    public class AuditEntry
    {
        public Level Level;
        public string Source;
        public object Payload;
    }

    public class AuditLog { public List<AuditEntry> Entries = new(); }

    [Fact]
    public void Members_MemberSettingsHoldFullTypeSettings()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<AuditEntry>(t => t.ConfigureMember<Level>(nameof(AuditEntry.Level), m => m.SetEnumAsString(true)));

        Assert.Equal("{\"Level\":\"Warn\",\"Source\":null,\"Payload\":null}", new JsonSerializer(settings).Serialize(new AuditEntry { Level = Level.Warn }));
        Assert.Equal("1", new JsonSerializer(settings).Serialize(Level.Warn));
    }

    public unsafe class Native
    {
        private void* handle;
        public int* rawPointer;

        // Option 1: wrapper member with a serializable type
        [JsonInclude]
        private long Handle
        {
            get => (long)handle;
            set => handle = (void*)value;
        }

        public long GetHandle() => (long)handle;
        public void SetHandle(long value) => handle = (void*)value;
    }

    [Fact]
    public void UnsupportedMembers_PointersAreSkipped_WrapperMemberTransportsTheValue()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var native = new Native();
        native.SetHandle(42);

        string json = new JsonSerializer().Serialize(native);
        Assert.Equal("{\"Handle\":42}", json);

        Assert.True(new JsonDeserializer().TryDeserialize(json, out Native copy));
        Assert.Equal(42, copy.GetHandle());
    }

    [Fact]
    public void UnsupportedMembers_MatchingJsonFieldIsTreatedAsUnknown()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer().TryDeserialize("{\"rawPointer\":5,\"Handle\":1}", out Native skipped));
        Assert.Equal(1, skipped.GetHandle());

        var strictUnknown = new JsonDeserializer(s => s.unknownFieldPolicy = JsonDeserializer.UnknownFieldPolicy.Throw);
        Assert.False(strictUnknown.TryDeserialize("{\"rawPointer\":5}", out Native _));
    }

    [Fact]
    public void CollectionElements_SettingsApplyOnlyInsideTheMember()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Order>(t =>
            t.ConfigureMember<List<OrderItem>>(nameof(Order.Items), m =>
                m.ConfigureElement<OrderItem>(e =>
                    e.ConfigureMember<int>(nameof(OrderItem.Quantity), q => q.OverrideName("qty")))));
        var serializer = new JsonSerializer(settings);

        Assert.Contains("\"Items\":[{\"Sku\":\"X\",\"qty\":2}]", serializer.Serialize(CreateOrder()));
        Assert.Equal("{\"Sku\":\"X\",\"Quantity\":2}", serializer.Serialize(new OrderItem { Sku = "X", Quantity = 2 }));
    }

    [Fact]
    public void DictionaryKeys_ConfigureKeyFormatsKeys()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Dictionary<Guid, Customer>>(t =>
            t.ConfigureKey<Guid>(k => k.ToString("N")));

        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        string json = new JsonSerializer(settings).Serialize(new Dictionary<Guid, Customer> { [id] = new Customer { Name = "Ann" } });
        Assert.Equal("{\"0f8fad5bd9cb469fa16570867728950e\":{\"Name\":\"Ann\",\"Email\":null}}", json);
    }

    [Fact]
    public void DictionaryKeys_SetDictionaryShapeSelectsArrayShape()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Dictionary<string, int>>(t => t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray));
        var serializer = new JsonSerializer(settings);

        Assert.Equal("{\"a\":1}", new JsonSerializer().Serialize(new Dictionary<string, int> { ["a"] = 1 }));
        Assert.Equal("[{\"key\":\"a\",\"value\":1}]", serializer.Serialize(new Dictionary<string, int> { ["a"] = 1 }));
    }

    public class Page<T>
    {
        public List<T> Items = new();
        private int version = 1;
        public int GetVersion() => version;
    }

    public class Holder { public object Content; }

    [Fact]
    public void GenericTypes_ConstructedTypeSettingsAreMergedOntoGenericDefinition()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureGenericType(typeof(Page<>), t => t.SetTypeInfoHandling(JsonSerializer.TypeInfoHandling.AddNoTypeInfo));
        settings.ConfigureType<Page<Order>>(t => t.SetDataSelection(JsonSerializer.DataSelection.PublicFieldsAndProperties));
        var serializer = new JsonSerializer(settings);

        Assert.Contains("$type", new JsonSerializer().Serialize(new Holder { Content = new Page<Order>() }));
        Assert.Equal("{\"Content\":{\"Items\":[]}}", serializer.Serialize(new Holder { Content = new Page<Order>() }));
        Assert.Equal("{\"Content\":{\"Items\":[],\"version\":1}}", serializer.Serialize(new Holder { Content = new Page<int>() }));
    }

    public class EnumHolder { public Level Level = Level.Warn; }

    [Fact]
    public void ValueShapingOptions_ApplyToValuesOfTheConfiguredTypeOnly()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var onClass = new JsonSerializer.Settings();
        onClass.ConfigureType<EnumHolder>(t => t.SetEnumAsString(true));
        Assert.Equal("{\"Level\":1}", new JsonSerializer(onClass).Serialize(new EnumHolder()));

        var onEnum = new JsonSerializer.Settings();
        onEnum.ConfigureType<Level>(t => t.SetEnumAsString(true));
        Assert.Equal("{\"Level\":\"Warn\"}", new JsonSerializer(onEnum).Serialize(new EnumHolder()));
    }

    [Fact]
    public void RecursiveSettings_ApplyToEverythingReachableFromTheType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<AuditLog>(t => t.ConfigureRecursively(r =>
        {
            r.SetTypeInfoHandling(JsonSerializer.TypeInfoHandling.AddAllTypeInfo);
            r.SetEnumAsString(true);
        }));
        var serializer = new JsonSerializer(settings);
        var entry = new AuditEntry { Level = Level.Warn, Source = "s" };

        string json = serializer.Serialize(new AuditLog { Entries = { entry } });
        Assert.Contains("\"Warn\"", json);
        Assert.Contains("$type", json);

        string outside = serializer.Serialize(entry);
        Assert.Equal("{\"Level\":1,\"Source\":\"s\",\"Payload\":null}", outside);
    }

    [Fact]
    public void StringCache_SettingsSnippet()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonDeserializer.Settings
        {
            useStringCache = true,        // default
            stringCacheBitSize = 12,      // 2^12 = 4096 entries (default), fixed memory
            stringCacheMaxLength = 128    // longer strings bypass the cache (default)
        };

        // Only cache where values actually repeat:
        settings.ConfigureType<Money>(t =>
            t.ConfigureMember<string>(nameof(Money.Currency), m => m.SetUseStringCache(true)));
        settings.ConfigureType<Customer>(t =>
            t.ConfigureMember<string>(nameof(Customer.Email), m => m.SetUseStringCache(false)));

        // Or for a whole subtree:
        settings.ConfigureType<AuditLog>(t => t.ConfigureRecursively(r => r.SetUseStringCache(false)));

        var deserializer = new JsonDeserializer(settings);
        string order = "{\"Customer\":{\"Name\":\"Ann\",\"Email\":\"a@x\"},\"Total\":{\"Amount\":1,\"Currency\":\"EUR\"}}";
        Assert.True(deserializer.TryDeserialize("[" + order + "," + order + "]", out List<Order> orders));
        Assert.Same(orders[0].Total.Currency, orders[1].Total.Currency);
        Assert.Same(orders[0].Customer.Name, orders[1].Customer.Name);
        Assert.NotSame(orders[0].Customer.Email, orders[1].Customer.Email);

        Assert.True(deserializer.TryDeserialize("{\"Entries\":[{\"Source\":\"s\"},{\"Source\":\"s\"}]}", out AuditLog log));
        Assert.NotSame(log.Entries[0].Source, log.Entries[1].Source);
    }

    [Fact]
    public void StringCache_LongerStringsBypassTheCache()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(s => s.stringCacheMaxLength = 4);

        Assert.True(deserializer.TryDeserialize("[\"abcd\",\"abcd\",\"abcde\",\"abcde\"]", out string[] values));
        Assert.Same(values[0], values[1]);
        Assert.NotSame(values[2], values[3]);
    }

    public class AttributedCustomer
    {
        public string Name { get; set; }
        [JsonIgnore] public string PasswordHash { get; set; }
        [JsonInclude] private string note;   // relevant for PublicFieldsAndProperties mode

        public void SetNote(string value) => note = value;
        public string GetNote() => note;
    }

    [Fact]
    public void Attributes_JsonIgnoreAndJsonIncludeAreRespected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var customer = new AttributedCustomer { Name = "Ann", PasswordHash = "hash" };
        customer.SetNote("n");

        Assert.Equal("{\"Name\":\"Ann\",\"note\":\"n\"}", new JsonSerializer().Serialize(customer));
        var publicOnly = new JsonSerializer(new JsonSerializer.Settings { dataSelection = JsonSerializer.DataSelection.PublicFieldsAndProperties });
        Assert.Equal("{\"Name\":\"Ann\",\"note\":\"n\"}", publicOnly.Serialize(customer));

        var readPublicOnly = new JsonDeserializer(s => s.dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties);
        Assert.True(readPublicOnly.TryDeserialize("{\"Name\":\"Ann\",\"PasswordHash\":\"hash\",\"note\":\"n\"}", out AttributedCustomer copy));
        Assert.Null(copy.PasswordHash);
        Assert.Equal("n", copy.GetNote());
    }

    public class OwnedCustomer
    {
        public string Name;
        public string Email;
        private string passwordHash;

        public void SetPasswordHash(string value) => passwordHash = value;

        [JsonTypeConfiguration]
        static void ConfigureWriting(JsonSerializer.TypeWriteSettings<OwnedCustomer> s)
            => s.ConfigureMember<string>(nameof(passwordHash), m => m.SetIgnore());

        [JsonTypeConfiguration]
        static void ConfigureReading(JsonDeserializer.TypeSettings<OwnedCustomer> s)
            => s.ConfigureMember<string>(nameof(Email), m => m.OverrideName("mail"));
    }

    static OwnedCustomer CreateOwnedCustomer()
    {
        var customer = new OwnedCustomer { Name = "Ann", Email = "a@x" };
        customer.SetPasswordHash("hash");
        return customer;
    }

    [Fact]
    public void TypeOwnedConfiguration_EnabledAppliesTheTypesMethods()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var s = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled };
        Assert.Equal("{\"Name\":\"Ann\",\"Email\":\"a@x\"}", new JsonSerializer(s).Serialize(CreateOwnedCustomer()));

        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled });
        Assert.True(deserializer.TryDeserialize("{\"mail\":\"a@x\"}", out OwnedCustomer copy));
        Assert.Equal("a@x", copy.Email);
        Assert.Empty(testContext.logWarnings);
    }

    [Fact]
    public void TypeOwnedConfiguration_IgnoreButWarnIsDefault_WarnsOncePerType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();

        Assert.Equal("{\"Name\":\"Ann\",\"Email\":\"a@x\",\"passwordHash\":\"hash\"}", serializer.Serialize(CreateOwnedCustomer()));
        serializer.Serialize(CreateOwnedCustomer());
        serializer.Serialize(new[] { CreateOwnedCustomer() });
        Assert.Single(testContext.logWarnings);
    }

    [Fact]
    public void TypeOwnedConfiguration_IgnoreDoesNotWarn()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer(new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Ignore });

        Assert.Contains("passwordHash", serializer.Serialize(CreateOwnedCustomer()));
        Assert.Empty(testContext.logWarnings);
    }

    [Fact]
    public void TypeOwnedConfiguration_ApplyTypeSelfConfigurationCopiesItUpfront()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Ignore };
        settings.ApplyTypeSelfConfiguration<OwnedCustomer>();
        Assert.Equal("{\"Name\":\"Ann\",\"Email\":\"a@x\"}", new JsonSerializer(settings).Serialize(CreateOwnedCustomer()));

        var readSettings = new JsonDeserializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Ignore };
        readSettings.ApplyTypeSelfConfiguration<OwnedCustomer>();
        Assert.True(new JsonDeserializer(readSettings).TryDeserialize("{\"mail\":\"a@x\"}", out OwnedCustomer copy));
        Assert.Equal("a@x", copy.Email);
    }

    [Fact]
    public void TypeOwnedConfiguration_SettingsWinPerOptionAndPerMember()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled };
        settings.ConfigureType<OwnedCustomer>(t =>
        {
            t.ConfigureMember<string>("passwordHash", m => m.SetIgnore(false));
            t.ConfigureMember<string>(nameof(OwnedCustomer.Name), m => m.OverrideName("n"));
        });

        Assert.Equal("{\"n\":\"Ann\",\"Email\":\"a@x\",\"passwordHash\":\"hash\"}", new JsonSerializer(settings).Serialize(CreateOwnedCustomer()));
    }

    public class DerivedOwnedCustomer : OwnedCustomer { }

    [Fact]
    public void TypeOwnedConfiguration_IsNotInherited()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer(new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled });
        var derived = new DerivedOwnedCustomer { Name = "Ann" };
        derived.SetPasswordHash("hash");

        Assert.Contains("\"passwordHash\":\"hash\"", serializer.Serialize(derived));
    }

    public class OwnedWrapper<T>
    {
        public T Value;

        [JsonTypeConfiguration]
        static void Configure(JsonSerializer.TypeWriteSettings<OwnedWrapper<T>> s)
            => s.ConfigureMember<T>(nameof(Value), m => m.OverrideName("v"));
    }

    public struct OwnedPoint
    {
        public int X;

        [JsonTypeConfiguration]
        static void Configure(JsonSerializer.TypeWriteSettings<OwnedPoint> s)
            => s.ConfigureMember<int>(nameof(X), m => m.OverrideName("x"));
    }

    public class PointHolder { public OwnedPoint? Point; }

    [Fact]
    public void TypeOwnedConfiguration_ClosedGenericsAndNullableStructs()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer(new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled });

        Assert.Equal("{\"v\":1}", serializer.Serialize(new OwnedWrapper<int> { Value = 1 }));
        Assert.Equal("{\"v\":\"a\"}", serializer.Serialize(new OwnedWrapper<string> { Value = "a" }));
        Assert.Equal("{\"Point\":{\"x\":3}}", serializer.Serialize(new PointHolder { Point = new OwnedPoint { X = 3 } }));
    }

    public class InvalidOwned
    {
        public int A;

        [JsonTypeConfiguration]
        static void Configure(JsonSerializer.TypeWriteSettings<Customer> s) { }
    }

    [Fact]
    public void TypeOwnedConfiguration_InvalidSignatureThrowsWhenHandlerIsCreated()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer(new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled });

        Assert.ThrowsAny<Exception>(() => serializer.Serialize(new InvalidOwned()));
    }

    public class RefOwned
    {
        public Customer A;
        public Customer B;

        [JsonTypeConfiguration]
        static void Configure(JsonDeserializer.TypeSettings<RefOwned> s)
            => s.ConfigureRecursively(r => r.SetReferenceResolution(true));
    }

    [Fact]
    public void TypeOwnedConfiguration_EnabledKeepRefTrackingOff_KeepsGloballyDisabledReferenceResolution()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = "{\"A\":{\"Name\":\"Ann\"},\"B\":{\"$ref\":\"$.A\"}}";

        var enabled = new JsonDeserializer(s => s.typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled);
        Assert.True(enabled.TryDeserialize(json, out RefOwned resolved));
        Assert.Same(resolved.A, resolved.B);

        var keepOff = new JsonDeserializer(s => s.typeSelfConfigurationMode = TypeSelfConfigurationMode.EnabledKeepRefTrackingOff);
        keepOff.TryDeserialize(json, out RefOwned notResolved);
        Assert.NotSame(notResolved?.A, notResolved?.B ?? new Customer());
    }

    public class BaseItem { public string Name = "n"; }
    public class DerivedItem : BaseItem { }

    [Fact]
    public void Pitfalls_BaseTypeSettingsDoNotApplyToDerivedTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<BaseItem>(t => t.ConfigureMember<string>(nameof(BaseItem.Name), m => m.OverrideName("x")));
        var serializer = new JsonSerializer(settings);

        Assert.Equal("{\"x\":\"n\"}", serializer.Serialize(new BaseItem()));
        Assert.Equal("{\"Name\":\"n\"}", serializer.Serialize(new DerivedItem()));
    }
}

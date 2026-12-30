using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the statements, layering rules and option tables of
/// FeatureLoom.Core/Serialization/docs/02-settings-model.md.
/// </summary>
public class SerializationDocs02SettingsModelTests : SerializationDocsTestBase
{
    // "hidden" is only written/read with private field access, so it shows which data selection won.
    public class Layered<T>
    {
        public T Value;
        public int Count;
        private int hidden = 1;
        public int GetHidden() => hidden;
    }

    public class SelfLayered<T>
    {
        public T Value;
        private int hidden = 1;
        public int GetHidden() => hidden;

        [JsonTypeConfiguration]
        static void ConfigureWriting(JsonSerializer.TypeWriteSettings<SelfLayered<T>> s)
            => s.SetDataSelection(JsonSerializer.DataSelection.PublicFieldsAndProperties);

        [JsonTypeConfiguration]
        static void ConfigureReading(JsonDeserializer.TypeSettings<SelfLayered<T>> s)
            => s.SetDataAccess(JsonDeserializer.DataAccess.PublicFieldsAndProperties);
    }

    public class Inner
    {
        public int A = 2;
        private int hidden = 1;
        public int GetHidden() => hidden;
    }

    public class Outer { public Inner Child = new(); }

    const JsonSerializer.DataSelection PublicOnly = JsonSerializer.DataSelection.PublicFieldsAndProperties;
    const JsonSerializer.DataSelection WithPrivate = JsonSerializer.DataSelection.PublicAndPrivateFields_CleanBackingFields;

    [Fact]
    public void Lifecycle_ChangingSettingsAfterConstructionHasNoEffect()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        var serializer = new JsonSerializer(settings);

        settings.dataSelection = PublicOnly;

        Assert.Contains("hidden", serializer.Serialize(new Inner()));
        Assert.DoesNotContain("hidden", new JsonSerializer(settings).Serialize(new Inner()));
    }

    [Fact]
    public void Lifecycle_SettingsObjectIsAReusableTemplate()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { dataSelection = PublicOnly };

        var a = new JsonSerializer(settings);
        var b = new JsonSerializer(settings);

        Assert.Equal("{\"A\":2}", a.Serialize(new Inner()));
        Assert.Equal("{\"A\":2}", b.Serialize(new Inner()));
    }

    [Fact]
    public void Layering_MemberOverridesConstructedType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Inner>(t => t.SetDataSelection(PublicOnly));
        settings.ConfigureType<Outer>(t => t.ConfigureMember<Inner>(nameof(Outer.Child), m => m.SetDataSelection(WithPrivate)));

        Assert.Equal("{\"Child\":{\"A\":2,\"hidden\":1}}", new JsonSerializer(settings).Serialize(new Outer()));
    }

    [Fact]
    public void Layering_ConstructedTypeOverridesGenericDefinition()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureGenericType(typeof(Layered<>), t => t.SetDataSelection(PublicOnly));
        settings.ConfigureType<Layered<int>>(t => t.SetDataSelection(WithPrivate));
        var serializer = new JsonSerializer(settings);

        Assert.Equal("{\"Value\":0,\"Count\":0,\"hidden\":1}", serializer.Serialize(new Layered<int>()));
        Assert.Equal("{\"Value\":null,\"Count\":0}", serializer.Serialize(new Layered<string>()));
    }

    [Fact]
    public void Layering_TypeOwnedConfigurationAppliesWhenEnabled()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled };

        Assert.Equal("{\"Value\":0}", new JsonSerializer(settings).Serialize(new SelfLayered<int>()));
    }

    [Fact]
    public void Layering_GenericDefinitionOverridesTypeOwnedConfiguration_Serializer()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled };
        settings.ConfigureGenericType(typeof(SelfLayered<>), t => t.SetDataSelection(WithPrivate));

        Assert.Equal("{\"Value\":0,\"hidden\":1}", new JsonSerializer(settings).Serialize(new SelfLayered<int>()));
    }

    [Fact]
    public void Layering_GenericDefinitionOverridesTypeOwnedConfiguration_Deserializer()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = "{\"Value\":3,\"hidden\":5}";

        var selfOnly = new JsonDeserializer(s => s.typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled);
        Assert.True(selfOnly.TryDeserialize(json, out SelfLayered<int> a));
        Assert.Equal(1, a.GetHidden());

        var withGeneric = new JsonDeserializer(s =>
        {
            s.typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled;
            s.ConfigureGenericType(typeof(SelfLayered<>), t => t.SetDataAccess(JsonDeserializer.DataAccess.PublicAndPrivateFields));
        });
        Assert.True(withGeneric.TryDeserialize(json, out SelfLayered<int> b));
        Assert.Equal(5, b.GetHidden());
    }

    public class SelfHolder { public SelfLayered<int> Child = new(); }

    [Fact]
    public void Layering_TypeOwnedConfigurationOverridesRecursiveSettings()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled, dataSelection = PublicOnly };
        settings.ConfigureType<SelfHolder>(t => t.ConfigureRecursively(r => r.SetDataSelection(WithPrivate)));

        Assert.Equal("{\"Child\":{\"Value\":0}}", new JsonSerializer(settings).Serialize(new SelfHolder()));
    }

    [Fact]
    public void Layering_ConstructedTypeOverridesTypeOwnedConfiguration()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings { typeSelfConfigurationMode = TypeSelfConfigurationMode.Enabled };
        settings.ConfigureType<SelfLayered<int>>(t => t.SetDataSelection(WithPrivate));

        Assert.Equal("{\"Value\":0,\"hidden\":1}", new JsonSerializer(settings).Serialize(new SelfLayered<int>()));
    }

    [Fact]
    public void Layering_TypeSettingsOverrideRecursiveSettingsOfEnclosingScope()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var recursiveOnly = new JsonSerializer.Settings();
        recursiveOnly.ConfigureType<Outer>(t => t.ConfigureRecursively(r => r.SetDataSelection(PublicOnly)));
        Assert.Equal("{\"Child\":{\"A\":2}}", new JsonSerializer(recursiveOnly).Serialize(new Outer()));

        var withTypeSettings = new JsonSerializer.Settings();
        withTypeSettings.ConfigureType<Outer>(t => t.ConfigureRecursively(r => r.SetDataSelection(PublicOnly)));
        withTypeSettings.ConfigureType<Inner>(t => t.SetDataSelection(WithPrivate));
        Assert.Equal("{\"Child\":{\"A\":2,\"hidden\":1}}", new JsonSerializer(withTypeSettings).Serialize(new Outer()));
    }

    [Fact]
    public void Layering_MemberOverridesRecursiveSettings()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Outer>(t =>
        {
            t.ConfigureRecursively(r => r.SetDataSelection(PublicOnly));
            t.ConfigureMember<Inner>(nameof(Outer.Child), m => m.SetDataSelection(WithPrivate));
        });

        Assert.Equal("{\"Child\":{\"A\":2,\"hidden\":1}}", new JsonSerializer(settings).Serialize(new Outer()));
    }

    [Fact]
    public void Layering_MergedPerOption_RenameKeepsOtherOptionsOfTheType()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();
        settings.ConfigureType<Inner>(t => t.SetDataSelection(PublicOnly));
        settings.ConfigureType<Outer>(t => t.ConfigureMember<Inner>(nameof(Outer.Child), m => m.OverrideName("c")));

        Assert.Equal("{\"c\":{\"A\":2}}", new JsonSerializer(settings).Serialize(new Outer()));
    }

    [Fact]
    public void ThreadSafety_SharedInstancesSerializeCallsAcrossThreads()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();
        var deserializer = new JsonDeserializer();
        string expected = serializer.Serialize(CreateOrder());

        Parallel.For(0, 200, _ =>
        {
            string json = serializer.Serialize(CreateOrder());
            Assert.Equal(expected, json);
            Assert.True(deserializer.TryDeserialize(json, out Order copy));
            Assert.Equal("vip", copy.GetInternalNote());
        });
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void GlobalOptions_SerializerDefaultsMatchTable()
    {
        var s = new JsonSerializer.Settings();
        Assert.Equal(JsonSerializer.DataSelection.PublicAndPrivateFields_CleanBackingFields, s.dataSelection);
        Assert.Equal(JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo, s.typeInfoHandling);
        Assert.Equal(JsonSerializer.TypeInfoFormat.InlineForObjects, s.typeInfoFormat);
        Assert.Equal(JsonSerializer.TypeNameFormat.Simplified, s.typeNameFormat);
        Assert.Equal(JsonSerializer.ReferenceCheck.NoRefCheck, s.referenceCheck);
        Assert.Equal(JsonSerializer.ReferenceFormat.JsonPath, s.referenceFormat);
        Assert.False(s.enumAsString);
        Assert.Equal(JsonSerializer.JsonFormatting.Compact, s.formatting);
        Assert.Equal(2, s.indentationFactor);
        Assert.Equal(50, s.maxIndentationDepth);
        Assert.True(s.writeByteArrayAsBase64String);
        Assert.True(s.treatEnumerablesAsCollections);
        Assert.Equal(64 * 1024, s.writeBufferChunkSize);
        Assert.Equal(8 * 1024, s.tempBufferSize);
        Assert.Equal(TypeSelfConfigurationMode.IgnoreButWarn, s.typeSelfConfigurationMode);
    }

    [Fact]
    public void GlobalOptions_DeserializerDefaultsMatchTable()
    {
        var s = new JsonDeserializer.Settings();
        Assert.Equal(JsonDeserializer.DataAccess.PublicAndPrivateFields, s.dataAccess);
        Assert.Equal(JsonDeserializer.Settings.BackingFieldMode.TryBothNames, s.backingFieldMode);
        Assert.Equal(JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable, s.proposedTypeMode);
        Assert.Equal(JsonDeserializer.Settings.TypeWhitelistMode.Disabled, s.typeWhitelistMode);
        Assert.Equal(JsonDeserializer.Settings.ReferenceResolutionMode.DisabledByDefault, s.referenceResolutionMode);
        Assert.Equal(JsonDeserializer.UnknownFieldPolicy.Skip, s.unknownFieldPolicy);
        Assert.False(s.strict);
        Assert.False(s.rethrowExceptions);
        Assert.True(s.logCatchedExceptions);
        Assert.Equal(JsonDeserializer.Settings.InputFormat.Json, s.inputFormat);
        Assert.True(s.populateExistingMembers);
        Assert.False(s.allowUninitializedObjectCreation);
        Assert.True(s.castObjectArrayToCommonTypeArray);
        Assert.True(s.useStringCache);
        Assert.Equal(12, s.stringCacheBitSize);
        Assert.Equal(128, s.stringCacheMaxLength);
        Assert.Equal(128 * 1024, s.initialBufferSize);
        Assert.Equal(TypeSelfConfigurationMode.IgnoreButWarn, s.typeSelfConfigurationMode);
    }

    public enum Kind { A, B }
    public class OptionsTarget
    {
        public Kind Kind;
        public byte[] Bytes;
        public List<Kind> Kinds = new();
        public Dictionary<Guid, Kind> ByKey = new();
        public OptionsTarget Nested;
    }

    [Fact]
    public void SerializerOptionsMatrix_DocumentedScopesExist()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonSerializer.Settings();

        void Common(JsonSerializer.BaseTypeWriteSettings t)
        {
            t.SetDataSelection(WithPrivate);
            t.SetTypeInfoHandling(JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo);
            t.SetTypeInfoFormat(JsonSerializer.TypeInfoFormat.InlineForObjects);
            t.SetArrayValueFieldName(JsonSerializer.ValueFieldName.Value);
            t.SetEnumAsString(true);
            t.SetWriteByteArrayAsBase64String(true);
            t.SetTreatEnumerablesAsCollections(true);
            t.SetDictionaryShape(JsonSerializer.DictionaryShape.Auto);
            t.OverrideMemberNames(n => n);
            t.ConfigureRecursively(r =>
            {
                r.SetDataSelection(WithPrivate);
                r.SetTypeInfoHandling(JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo);
                r.SetTypeInfoFormat(JsonSerializer.TypeInfoFormat.InlineForObjects);
                r.SetArrayValueFieldName(JsonSerializer.ValueFieldName.Value);
                r.SetEnumAsString(true);
                r.SetWriteByteArrayAsBase64String(true);
                r.SetTreatEnumerablesAsCollections(true);
                r.SetDictionaryShape(JsonSerializer.DictionaryShape.Auto);
                r.OverrideMemberNames(n => n);
            });
        }

        settings.ConfigureType<OptionsTarget>(t =>
        {
            Common(t);
            t.SetCustomTypeName("target");
            t.ConfigureMember<OptionsTarget>(nameof(OptionsTarget.Nested), m =>
            {
                Common(m);
                m.SetIgnore(false);
                m.OverrideName("nested");
                m.SetCustomTypeName("nestedTarget");
                m.ConfigureMember<Kind>(nameof(OptionsTarget.Kind), k => k.SetEnumAsString(false));
            });
            t.ConfigureMember<List<Kind>>(nameof(OptionsTarget.Kinds), m => m.ConfigureElement<Kind>(e => { Common(e); e.SetCustomTypeName("kind"); }));
            t.ConfigureMember<Dictionary<Guid, Kind>>(nameof(OptionsTarget.ByKey), m => m.ConfigureKey<Guid>(k => k.ToString("N")));
        });
        settings.ConfigureGenericType(typeof(Layered<>), t =>
        {
            Common(t);
            t.ConfigureMember<int>(nameof(Layered<int>.Count), m => m.OverrideName("n")); // member type must not depend on T
            t.ConfigureElement<int>(e => e.SetEnumAsString(false));
            t.ConfigureKey<Guid>(k => k.ToString("N"));
        });

        var guid = Guid.NewGuid();
        var value = new OptionsTarget { Kind = Kind.B, Nested = new OptionsTarget(), Kinds = { Kind.A }, ByKey = { [guid] = Kind.A } };
        string json = new JsonSerializer(settings).Serialize(value);

        Assert.Contains("\"Kind\":\"B\"", json);
        Assert.Contains("\"nested\":{", json);
        Assert.Contains("\"" + guid.ToString("N") + "\":\"A\"", json);
        Assert.Contains("\"n\":0", new JsonSerializer(settings).Serialize(new Layered<int>()));
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void SerializerConfigureKey_AcceptsStringTextSegmentAndSpanFormatters()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var dict = new Dictionary<int, int> { [1] = 2 };

        var viaString = new JsonSerializer.Settings();
        viaString.ConfigureType<Dictionary<int, int>>(t => t.ConfigureKey<int>(k => "k" + k));
        Assert.Equal("{\"k1\":2}", new JsonSerializer(viaString).Serialize(dict));

        var viaTextSegment = new JsonSerializer.Settings();
        viaTextSegment.ConfigureType<Dictionary<int, int>>(t => t.ConfigureKey<int>(k => new TextSegment("t" + k)));
        Assert.Equal("{\"t1\":2}", new JsonSerializer(viaTextSegment).Serialize(dict));

#if !CORE_NETSTANDARD2_0
        var viaSpan = new JsonSerializer.Settings();
        viaSpan.ConfigureType<Dictionary<int, int>>(t => t.ConfigureKey<int>((JsonSerializer.KeyToSpan<int>)(k => ("s" + k).AsSpan())));
        Assert.Equal("{\"s1\":2}", new JsonSerializer(viaSpan).Serialize(dict));
#endif
    }

    public class ReadTarget
    {
        public Kind Kind;
        public string Text;
        public List<string> Texts = new();
        public Dictionary<int, string> ByKey = new();
        public ReadTarget Nested;
    }

    [Fact]
    public void DeserializerOptionsMatrix_DocumentedScopesExist()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new JsonDeserializer.Settings();

        void Common(JsonDeserializer.BaseTypeSettings t, bool recursive = true)
        {
            t.SetDataAccess(JsonDeserializer.DataAccess.PublicAndPrivateFields);
            t.SetBackingFieldMode(JsonDeserializer.Settings.BackingFieldMode.TryBothNames);
            t.SetReferenceResolution(false);
            t.SetProposedTypeHandling(true);
            t.SetPopulateAsMember(true);
            t.SetCastObjectArrayToCommonTypeArray(true);
            t.SetUnknownFieldPolicy(JsonDeserializer.UnknownFieldPolicy.Skip);
            t.SetUseStringCache(true);
            t.SetAllowUninitializedObjectCreation(false);
            t.OverrideMemberNames(n => n);
            if (recursive) t.ConfigureRecursively(r =>
            {
                r.SetDataAccess(JsonDeserializer.DataAccess.PublicAndPrivateFields);
                r.SetBackingFieldMode(JsonDeserializer.Settings.BackingFieldMode.TryBothNames);
                r.SetReferenceResolution(false);
                r.SetProposedTypeHandling(true);
                r.SetPopulateAsMember(true);
                r.SetCastObjectArrayToCommonTypeArray(true);
                r.SetUseStringCache(true);
                r.SetUnknownFieldPolicy(JsonDeserializer.UnknownFieldPolicy.Skip);
                r.OverrideMemberNames(n => n);
            });
        }

        settings.ConfigureType<ReadTarget>(t =>
        {
            Common(t, recursive: false); // see ConfigureObjectKey_InsideRecursiveScope_IsApplied
            t.AddConstructor(() => new ReadTarget());
            t.ConfigureMember<ReadTarget>(nameof(ReadTarget.Nested), m =>
            {
                Common(m);
                m.SetIgnore(false);
                m.OverrideName("nested");
            });
            t.ConfigureMember<List<string>>(nameof(ReadTarget.Texts), m =>
            {
                m.AddCollectionConstructor<string>(items => new List<string>(items));
                m.ConfigureElement<string>(e => Common(e));
            });
            t.ConfigureMember<Dictionary<int, string>>(nameof(ReadTarget.ByKey), m => m.ConfigureObjectKey<int>(k => int.Parse(k.AsString().Substring(1))));
        });
        settings.ConfigureType<object>(t =>
        {
            t.AddInstanceTypeMappingOption<ReadTarget>();
            t.AddDefaultStringValueMappings(JsonDeserializer.StringValueMappings.Guid);
        });
        settings.ConfigureGenericType(typeof(Layered<>), t =>
        {
            Common(t);
            t.ConfigureMember<int>(nameof(Layered<int>.Count), m => m.OverrideName("n")); // member type must not depend on T
            t.ConfigureElement<int>(e => Common(e));
            t.ConfigureObjectKey<int>(k => 0);
        });
        settings.ConfigureGenericType(typeof(IReadOnlyList<>), t => t.SetInstanceTypeMapping(typeof(List<>)));

        var deserializer = new JsonDeserializer(settings);
        Assert.True(deserializer.TryDeserialize("{\"Kind\":1,\"Texts\":[\"x\"],\"ByKey\":{\"k7\":\"y\"},\"nested\":{\"Text\":\"n\"}}", out ReadTarget value));
        Assert.Equal(Kind.B, value.Kind);
        Assert.Equal("x", Assert.Single(value.Texts));
        Assert.Equal("y", value.ByKey[7]);
        Assert.Equal("n", value.Nested.Text);
        Assert.True(deserializer.TryDeserialize("{\"n\":4}", out Layered<int> layered));
        Assert.Equal(4, layered.Count);
        Assert.False(TestHelper.HasAnyLogError());
    }

    public class KeyHolder { public Dictionary<int, string> ByKey = new(); }

    static JsonDeserializer CreateKeyParsingDeserializer(bool withRecursiveScope) => new(s =>
    {
        s.ConfigureType<KeyHolder>(t =>
        {
            if (withRecursiveScope) t.ConfigureRecursively(r => r.SetUseStringCache(true));
            t.ConfigureMember<Dictionary<int, string>>(nameof(KeyHolder.ByKey), m => m.ConfigureObjectKey<int>(k => int.Parse(k.AsString().Substring(1))));
        });
    });

    [Fact]
    public void ConfigureObjectKey_OnMember_IsApplied()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateKeyParsingDeserializer(false).TryDeserialize("{\"ByKey\":{\"k7\":\"y\"}}", out KeyHolder value));
        Assert.Equal("y", value.ByKey[7]);
    }

    [Fact(Skip = "Open bug C62: JsonDeserializer RecursiveReadSettings.ApplyBelow does not copy keyParser, so ConfigureObjectKey is ignored for dictionaries below any ConfigureRecursively scope.")]
    public void ConfigureObjectKey_InsideRecursiveScope_IsApplied()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateKeyParsingDeserializer(true).TryDeserialize("{\"ByKey\":{\"k7\":\"y\"}}", out KeyHolder value));
        Assert.Equal("y", value.ByKey[7]);
    }

    public class NoDefaultCtor
    {
        public int A;
        public NoDefaultCtor(int a) { A = a; }
    }
    public class NoDefaultCtorHolder { public NoDefaultCtor Child; }

    static JsonDeserializer CreateUninitializedDeserializer(bool withRecursiveScope) => new(s =>
    {
        s.ConfigureType<NoDefaultCtorHolder>(t => { if (withRecursiveScope) t.ConfigureRecursively(r => r.SetUseStringCache(true)); });
        s.ConfigureType<NoDefaultCtor>(t => t.SetAllowUninitializedObjectCreation(true));
    });

    [Fact]
    public void AllowUninitializedObjectCreation_OnType_IsApplied()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateUninitializedDeserializer(false).TryDeserialize("{\"Child\":{\"A\":3}}", out NoDefaultCtorHolder value));
        Assert.Equal(3, value.Child.A);
    }

    [Fact(Skip = "Open bug C62: JsonDeserializer RecursiveReadSettings.ApplyBelow does not copy allowUninitializedObjectCreation, so SetAllowUninitializedObjectCreation is ignored below any ConfigureRecursively scope.")]
    public void AllowUninitializedObjectCreation_InsideRecursiveScope_IsApplied()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateUninitializedDeserializer(true).TryDeserialize("{\"Child\":{\"A\":3}}", out NoDefaultCtorHolder value));
        Assert.Equal(3, value.Child.A);
    }

    public class Mapped<T> { public T Value; }

    [Fact(Skip = "Open bug C63: mapping a generic definition onto itself (SetInstanceTypeMapping(typeof(Mapped<>)) inside ConfigureGenericType(typeof(Mapped<>))) recurses endlessly in CreateCachedTypeReader -> stack overflow (the non-generic self-mapping is guarded).")]
    public void GenericSelfMapping_DoesNotRecurseEndlessly()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(s => s.ConfigureGenericType(typeof(Mapped<>), t => t.SetInstanceTypeMapping(typeof(Mapped<>))));
        Assert.True(deserializer.TryDeserialize("{\"Value\":1}", out Mapped<int> value));
        Assert.Equal(1, value.Value);
    }

    public class CacheHolder { public string A; public string B; }
    public class CacheOuter { public CacheHolder Holder; public List<string> Texts; }

    [Fact]
    public void StringCache_TypeScopeAppliesToDirectlyReadStringsOnly()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = "{\"Holder\":{\"A\":\"EUR\",\"B\":\"EUR\"},\"Texts\":[\"USD\",\"USD\"]}";

        var typeScope = new JsonDeserializer(s =>
        {
            s.useStringCache = false;
            s.ConfigureType<CacheOuter>(t => t.SetUseStringCache(true));
        });
        Assert.True(typeScope.TryDeserialize(json, out CacheOuter a));
        Assert.NotSame(a.Holder.A, a.Holder.B);      // nested type not affected
        Assert.NotSame(a.Texts[0], a.Texts[1]);      // nested List<string> not affected

        var recursive = new JsonDeserializer(s =>
        {
            s.useStringCache = false;
            s.ConfigureType<CacheOuter>(t => t.ConfigureRecursively(r => r.SetUseStringCache(true)));
        });
        Assert.True(recursive.TryDeserialize(json, out CacheOuter b));
        Assert.Same(b.Holder.A, b.Holder.B);
        Assert.Same(b.Texts[0], b.Texts[1]);

        var memberOverRecursive = new JsonDeserializer(s =>
        {
            s.ConfigureType<CacheOuter>(t => t.ConfigureRecursively(r => r.SetUseStringCache(true)));
            s.ConfigureType<CacheHolder>(t => t.ConfigureMember<string>(nameof(CacheHolder.B), m => m.SetUseStringCache(false)));
        });
        Assert.True(memberOverRecursive.TryDeserialize(json, out CacheOuter c));
        Assert.NotSame(c.Holder.A, c.Holder.B);
    }
}

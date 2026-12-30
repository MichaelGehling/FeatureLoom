using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the checkable statements of FeatureLoom.Core/Serialization/docs/08-performance.md.
/// Benchmark numbers are not tested; the async stream writing statements are covered by
/// <see cref="JsonSerializerStreamTests"/>.
/// </summary>
public class SerializationDocs08PerformanceTests : SerializationDocsTestBase
{
    public class Inner { public int X; }
    public class WithInner
    {
        public Inner Inner;
        [JsonIgnore] public readonly Inner CreatedInner;
        public WithInner() => Inner = CreatedInner = new Inner();
    }

    [Fact]
    public void SettingsTables_MatchDefaults()
    {
        var s = new JsonSerializer.Settings();
        Assert.Equal(JsonSerializer.ReferenceCheck.NoRefCheck, s.referenceCheck);
        Assert.Equal(JsonSerializer.ReferenceFormat.JsonPath, s.referenceFormat);
        Assert.Equal(JsonSerializer.TypeInfoHandling.AddDeviatingTypeInfo, s.typeInfoHandling);
        Assert.Equal(JsonSerializer.JsonFormatting.Compact, s.formatting);
        Assert.Equal(64 * 1024, s.writeBufferChunkSize);
        Assert.Equal(8 * 1024, s.tempBufferSize);

        var d = new JsonDeserializer.Settings();
        Assert.Equal(JsonDeserializer.Settings.ReferenceResolutionMode.DisabledByDefault, d.referenceResolutionMode);
        Assert.Equal(JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable, d.proposedTypeMode);
        Assert.True(d.useStringCache);
        Assert.Equal(12, d.stringCacheBitSize);
        Assert.Equal(128, d.stringCacheMaxLength);
        Assert.Equal(128 * 1024, d.initialBufferSize);
        Assert.True(d.populateExistingMembers);
        Assert.Equal(TypeSelfConfigurationMode.IgnoreButWarn, d.typeSelfConfigurationMode);
    }

    [Fact]
    public void JsonLines_AddsOneBytePerRootValue()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var compact = new JsonSerializer();
        var jsonLines = new JsonSerializer(s => s.formatting = JsonSerializer.JsonFormatting.JsonLines);
        var order = CreateOrder();

        Assert.Equal(compact.Serialize(order) + "\n", jsonLines.Serialize(order));
        Assert.Equal(compact.Serialize("text") + "\n", jsonLines.Serialize("text"));
    }

    [Fact]
    public void IdBased_TagsEveryObject_JsonPathProducesLessOutput()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var shared = new Customer { Name = "Ann" };
        var orders = Enumerable.Range(0, 3).Select(i => new Order { Id = i, Customer = shared }).ToArray();
        string jsonPath = new JsonSerializer(s => s.referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef).Serialize(orders);
        string idBased = new JsonSerializer(s =>
        {
            s.referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef;
            s.referenceFormat = JsonSerializer.ReferenceFormat.IdBased;
        }).Serialize(orders);

        Assert.DoesNotContain("$id", jsonPath);
        Assert.Contains("$id", idBased);
        Assert.True(jsonPath.Length < idBased.Length, $"{jsonPath.Length} < {idBased.Length}");
    }

    [Fact]
    public void StringCache_SharesRecurringStrings_UpToMaxLength()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string shortValue = new('s', 128);
        string longValue = new('l', 129);
        string json = new JsonSerializer().Serialize(new[] { shortValue, shortValue, longValue, longValue });

        Assert.True(new JsonDeserializer().TryDeserialize(json, out string[] cached));
        Assert.Same(cached[0], cached[1]);
        Assert.NotSame(cached[2], cached[3]);
        Assert.Equal(longValue, cached[3]);

        Assert.True(new JsonDeserializer(new JsonDeserializer.Settings { useStringCache = false }).TryDeserialize(json, out string[] uncached));
        Assert.NotSame(uncached[0], uncached[1]);
    }

    [Fact]
    public void PopulateExistingMembers_ReusesMemberInstances()
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "{\"Inner\":{\"X\":5}}";

        Assert.True(new JsonDeserializer().TryDeserialize(json, out WithInner reused));
        Assert.Same(reused.CreatedInner, reused.Inner);
        Assert.Equal(5, reused.Inner.X);

        Assert.True(new JsonDeserializer(new JsonDeserializer.Settings { populateExistingMembers = false }).TryDeserialize(json, out WithInner replaced));
        Assert.NotSame(replaced.CreatedInner, replaced.Inner);
        Assert.Equal(5, replaced.Inner.X);

        // Explicit population always reuses existing members, independent of the setting.
        var holder = new WithInner();
        Assert.True(new JsonDeserializer(new JsonDeserializer.Settings { populateExistingMembers = false }).TryPopulate(json, holder));
        Assert.Same(holder.CreatedInner, holder.Inner);
    }

    [Fact]
    public void Instances_CanBeSharedBetweenThreads()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();
        var deserializer = new JsonDeserializer();
        string expected = serializer.Serialize(CreateOrder());

        Parallel.For(0, 200, i =>
        {
            var order = CreateOrder();
            order.Id = i;
            string json = serializer.Serialize(order);
            Assert.True(deserializer.TryDeserialize(json, out Order copy));
            Assert.Equal(i, copy.Id);
            Assert.Equal("Ann", copy.Customer.Name);
            Assert.Equal(expected.Length + (i.ToString().Length - 1), json.Length);
        });
    }

    [Fact]
    public void JsonHelper_DefaultInstances_AreShared()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.NotNull(JsonHelper.DefaultSerializer);
        Assert.Same(JsonHelper.DefaultSerializer, JsonHelper.DefaultSerializer);
        Assert.Same(JsonHelper.DefaultDeserializer, JsonHelper.DefaultDeserializer);
    }
}

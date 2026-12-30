using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Mirrors the snippets and stated defaults of FeatureLoom.Core/Serialization/docs/README.md
/// ("Five-second tour") and docs/01-quickstart.md.
/// </summary>
public class SerializationDocs01QuickstartTests : SerializationDocsTestBase
{
    [Fact]
    public void EntryPoints_RoundTripIncludingPrivateState()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var order = CreateOrder();

        var serializer = new JsonSerializer();
        var deserializer = new JsonDeserializer();

        string json = serializer.Serialize(order);
        Assert.True(deserializer.TryDeserialize(json, out Order copy));

        Assert.Equal(7, copy.Id);
        Assert.Equal("Ann", copy.Customer.Name);
        Assert.Equal("ann@example.com", copy.Customer.Email);
        Assert.Equal(12m, copy.Total.Amount);
        Assert.Equal("EUR", copy.Total.Currency);
        Assert.Equal("X", Assert.Single(copy.Items).Sku);
        Assert.Equal(new[] { "a", "b" }, copy.Tags);
        Assert.Equal("vip", copy.GetInternalNote());
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void SharedDefaultInstances_WriteIndentedAndRoundTrip()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var order = CreateOrder();

        string json = JsonHelper.DefaultSerializer.Serialize(order);          // indented output
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize(json, out Order copy));

        Assert.Contains("\n", json);
        Assert.Equal(7, copy.Id);
        Assert.Equal("vip", copy.GetInternalNote());
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public async Task SerializingTargets_StringSyncStreamAndAsyncStreamProduceSameJson()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();
        var item = CreateOrder();

        string json = serializer.Serialize(item);

        var syncStream = new MemoryStream();
        serializer.Serialize(syncStream, item);

        var asyncStream = new MemoryStream();
        await serializer.SerializeAsync(asyncStream, item);

        Assert.Equal(json, Encoding.UTF8.GetString(syncStream.ToArray()));
        Assert.Equal(json, Encoding.UTF8.GetString(asyncStream.ToArray()));
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void DeserializingSources_AllReturnTheSameValue()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer();
        string json = new JsonSerializer().Serialize(CreateOrder());
        byte[] utf8 = Encoding.UTF8.GetBytes(json);

        Assert.True(deserializer.TryDeserialize(json, out Order fromString));
        Assert.True(deserializer.TryDeserialize(utf8, out Order fromBytes));
        Assert.True(deserializer.TryDeserialize(new ByteSegment(utf8), out Order fromSegment));
        Assert.True(deserializer.TryDeserialize(new MemoryStream(utf8), out Order fromStream));
        Assert.True(deserializer.TryDeserialize(new JsonFragment(json), out Order fromFragment));
        Assert.True(deserializer.TryDeserialize(json, typeof(Order), out object fromRuntimeType));

        deserializer.SetDataSource(json);
        Assert.True(deserializer.TryDeserialize(out Order fromBoundSource));

        foreach (var order in new[] { fromString, fromBytes, fromSegment, fromStream, fromFragment, (Order)fromRuntimeType, fromBoundSource })
        {
            Assert.Equal(7, order.Id);
            Assert.Equal("vip", order.GetInternalNote());
        }
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void RuntimeTypeOverloads_ExistForAllSources()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer();
        string json = "{\"Id\":3}";
        byte[] utf8 = Encoding.UTF8.GetBytes(json);

        Assert.True(deserializer.TryDeserialize(utf8, typeof(Order), out object a));
        Assert.True(deserializer.TryDeserialize(new ByteSegment(utf8), typeof(Order), out object b));
        Assert.True(deserializer.TryDeserialize(new MemoryStream(utf8), typeof(Order), out object c));
        Assert.True(deserializer.TryDeserialize(new JsonFragment(json), typeof(Order), out object d));
        deserializer.SetDataSource(json);
        Assert.True(deserializer.TryDeserialize(typeof(Order), out object e));

        foreach (var item in new[] { a, b, c, d, e }) Assert.Equal(3, ((Order)item).Id);
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void UnknownJson_ReadsIntoObjectOrStaysRaw()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer();
        string json = "{\"a\":[1,{}],\"s\":[\"x\",\"y\"],\"b\":{\"c\":true}}";

        Assert.True(deserializer.TryDeserialize(json, out object untyped));
        var dict = Assert.IsType<Dictionary<string, object>>(untyped);
        // Arrays become object[], cast to a common element type where possible (castObjectArrayToCommonTypeArray).
        var mixed = Assert.IsType<object[]>(dict["a"]);
        Assert.IsType<Dictionary<string, object>>(mixed[1]);
        Assert.Equal(new[] { "x", "y" }, Assert.IsType<string[]>(dict["s"]));
        Assert.IsType<Dictionary<string, object>>(dict["b"]);
        Assert.True(deserializer.TryDeserialize("[1,\"a\"]", out object commonInterface));
        Assert.IsType<IComparable[]>(commonInterface);

        Assert.True(new JsonDeserializer(s => s.castObjectArrayToCommonTypeArray = false).TryDeserialize(json, out untyped));
        Assert.IsType<object[]>(((Dictionary<string, object>)untyped)["s"]);

        Assert.True(deserializer.TryDeserialize(json, out JsonFragment raw));
        Assert.Equal(json, raw.ToString());
        Assert.False(TestHelper.HasAnyLogError());
    }

    public enum Color { Red, Green }
    public class Paint { public Color Color; }

    [Fact]
    public void Configuring_ViaCallbacks()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var serializer = new JsonSerializer(s =>
        {
            s.formatting = JsonSerializer.JsonFormatting.Indented;
            s.enumAsString = true;
        });

        var deserializer = new JsonDeserializer(s =>
        {
            s.rethrowExceptions = true;
        });

        string json = serializer.Serialize(new Paint { Color = Color.Green });
        Assert.Contains("\"Green\"", json);
        Assert.Contains("\n", json);
        Assert.ThrowsAny<Exception>(() => deserializer.TryDeserialize("{\"Color\":", out Paint _));
    }

    [Fact]
    public void Default_Members_PrivateFieldsAndBackingFieldsUnderPropertyName()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var serializer = new JsonSerializer();

        Assert.Equal("{\"Name\":\"Ann\",\"Email\":null}", serializer.Serialize(new Customer { Name = "Ann" }));
        Assert.Contains("\"internalNote\":\"vip\"", serializer.Serialize(CreateOrder()));
    }

    public class ShapeHolder { public IShape Shape; public Circle Circle; }

    [Fact]
    public void Default_TypeInfoOnlyWhereRuntimeTypeDeviates()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = new JsonSerializer().Serialize(new ShapeHolder { Shape = new Circle { Radius = 1 }, Circle = new Circle { Radius = 2 } });

        Assert.Equal(1, CountOccurrences(json, "$type"));
        Assert.Contains("\"Circle\":{\"Radius\":2}", json);
    }

    [Fact]
    public void Default_ReferencesAreNotWrittenOrResolved()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var ann = new Customer { Name = "Ann" };
        string json = new JsonSerializer().Serialize(new[] { new Order { Customer = ann }, new Order { Customer = ann } });

        Assert.DoesNotContain("$ref", json);
        Assert.Equal(2, CountOccurrences(json, "\"Name\":\"Ann\""));

        Assert.True(new JsonDeserializer().TryDeserialize("[{\"Customer\":{\"Name\":\"Ann\"}},{\"Customer\":{\"$ref\":\"$[0].Customer\"}}]", out Order[] orders));
        Assert.NotSame(orders[0].Customer, orders[1].Customer);
    }

    [Flags] public enum Access { None = 0, Read = 1, Write = 2 }
    public enum Big : ulong { Max = ulong.MaxValue }
    public enum Signed : long { Min = long.MinValue }
    public class EnumHolder { public Access Access; public Color Undefined; public Big Big; public Signed Signed; }

    [Fact]
    public void Default_EnumsAsNumbersFlagsAndUndefinedValuesRoundTrip()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var value = new EnumHolder { Access = Access.Read | Access.Write, Undefined = (Color)42, Big = Big.Max, Signed = Signed.Min };

        string json = new JsonSerializer().Serialize(value);
        Assert.Equal("{\"Access\":3,\"Undefined\":42,\"Big\":18446744073709551615,\"Signed\":-9223372036854775808}", json);

        Assert.True(new JsonDeserializer().TryDeserialize(json, out EnumHolder copy));
        Assert.Equal(value.Access, copy.Access);
        Assert.Equal(value.Undefined, copy.Undefined);
        Assert.Equal(value.Big, copy.Big);
        Assert.Equal(value.Signed, copy.Signed);

        var asString = new JsonSerializer(s => s.enumAsString = true).Serialize(value);
        Assert.True(new JsonDeserializer().TryDeserialize(asString, out EnumHolder copyFromStrings));
        Assert.Equal(value.Access, copyFromStrings.Access);
        Assert.Equal(value.Undefined, copyFromStrings.Undefined);
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void Default_FormattingIsCompactAndJsonLinesAddsLineFeed()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var item = new OrderItem { Sku = "X", Quantity = 2 };

        Assert.Equal("{\"Sku\":\"X\",\"Quantity\":2}", new JsonSerializer().Serialize(item));
        Assert.Equal("{\"Sku\":\"X\",\"Quantity\":2}\n", new JsonSerializer(s => s.formatting = JsonSerializer.JsonFormatting.JsonLines).Serialize(item));
    }

    [Fact]
    public void Default_UnknownFieldsAreSkipped()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer().TryDeserialize("{\"Unknown\":{\"x\":[1,2]},\"Sku\":\"X\"}", out OrderItem item));
        Assert.Equal("X", item.Sku);
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void Default_NumbersInStringsAreAcceptedUnlessStrict()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string json = "{\"Sku\":\"X\",\"Quantity\":\"42\"}";

        Assert.True(new JsonDeserializer().TryDeserialize(json, out OrderItem lenient));
        Assert.Equal(42, lenient.Quantity);

        var strict = new JsonDeserializer(s => { s.strict = true; s.logCatchedExceptions = false; });
        Assert.False(strict.TryDeserialize(json, out OrderItem _));
    }

    [Fact]
    public void Default_ErrorsReturnFalseAndAreLogged()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.False(new JsonDeserializer().TryDeserialize("{\"Sku\":", out OrderItem _));
        Assert.True(testContext.logErrors.Count + testContext.logWarnings.Count > 0);
    }

    [Fact]
    public void Default_StringCacheSharesRecurringStrings()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer().TryDeserialize("[{\"Currency\":\"EUR\"},{\"Currency\":\"EUR\"}]", out Money[] values));
        Assert.Same(values[0].Currency, values[1].Currency);

        Assert.True(new JsonDeserializer(s => s.useStringCache = false).TryDeserialize("[{\"Currency\":\"EUR\"},{\"Currency\":\"EUR\"}]", out values));
        Assert.NotSame(values[0].Currency, values[1].Currency);
    }

    [Fact]
    public void Default_NestingDepthIs1024LevelsAndExceedingFails()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string Nested(int depth) => new string('[', depth) + "1" + new string(']', depth);
        var deserializer = new JsonDeserializer(s => s.logCatchedExceptions = false);

        // The execution stack check can trip before maxDepth on a 1 MB stack (on .NET Framework at
        // about 770 levels), so the depth limit itself is verified on a thread with a larger stack.
        bool atLimit = false, beyondLimit = true;
        RunWithStackSize(4 * 1024 * 1024, () =>
        {
            atLimit = deserializer.TryDeserialize(Nested(1024), out object _);
            beyondLimit = deserializer.TryDeserialize(Nested(1025), out object _);
        });
        Assert.True(atLimit);
        Assert.False(beyondLimit);

        // On a small stack the stack check fails the call gracefully instead of crashing the process.
        bool onSmallStack = true;
        RunWithStackSize(256 * 1024, () => onSmallStack = deserializer.TryDeserialize(Nested(1024), out object _));
        Assert.False(onSmallStack);
    }

    static void RunWithStackSize(int stackSize, Action action)
    {
        Exception error = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        }, stackSize);
        thread.Start();
        thread.Join();
        if (error != null) throw new Exception("Action failed on the dedicated thread.", error);
    }

    static int CountOccurrences(string text, string pattern)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(pattern, index, StringComparison.Ordinal)) >= 0) { count++; index += pattern.Length; }
        return count;
    }
}

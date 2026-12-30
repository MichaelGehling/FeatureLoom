using FeatureLoom.Helpers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Raw value capture (JsonFragment, ReadRawJsonValue) and number end checks must decide whether
/// the current byte belongs to the value by the EOF state, not by the position within the buffer.
/// Otherwise a single closing byte after the value (or the last byte of a stream chunk) is
/// captured, or trailing garbage after a root number is accepted (E162).
/// </summary>
public class JsonDeserializerRawValueEndTests
{
    public class FragmentHolder { public JsonFragment Raw; }
    public class RawText { public string Raw; }
    public class RawHolder { public RawText Value; }
    public class TwoRaw { public RawText A; public RawText B; }

    static JsonDeserializer.Settings Settings() => new() { logCatchedExceptions = false };

    [Theory]
    [InlineData("{\"x\":1}")]
    [InlineData("[1,2]")]
    [InlineData("\"s\"")]
    [InlineData("12")]
    [InlineData("true")]
    [InlineData("null")]
    public void JsonFragment_LastMemberOfObject_ExcludesClosingBrace(string value)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(Settings());

        Assert.True(deserializer.TryDeserialize("{\"raw\":" + value + "}", out Dictionary<string, JsonFragment> dict));
        Assert.Equal(value, dict["raw"].JsonString);

        Assert.True(deserializer.TryDeserialize("{\"Raw\":" + value + "}", out FragmentHolder holder));
        Assert.Equal(value, holder.Raw.JsonString);
    }

    [Theory]
    [InlineData("{\"x\":1}")]
    [InlineData("[1,2]")]
    [InlineData("12")]
    public void JsonFragment_LastArrayItem_ExcludesClosingBracket(string value)
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(Settings()).TryDeserialize("[" + value + "]", out JsonFragment[] items));
        Assert.Equal(value, Assert.Single(items).JsonString);
    }

    [Theory]
    [InlineData("{\"x\":1}")]
    [InlineData("[1,2]")]
    [InlineData("\"s\"")]
    [InlineData("12")]
    [InlineData("-1.5e3")]
    [InlineData("false")]
    public void JsonFragment_RootValueAtEndOfData_IsComplete(string value)
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(Settings()).TryDeserialize(value, out JsonFragment fragment));
        Assert.Equal(value, fragment.JsonString);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void JsonFragment_FromChunkedStream_ExcludesFollowingByte(int chunkSize)
    {
        using var testContext = TestHelper.PrepareTestContext();
        const string json = "[{\"x\":1},[2],3,\"s\",{\"y\":[4]}]";
        var stream = new JsonDeserializerCoverageHelpers.ChunkedStream(json, chunkSize);
        Assert.True(new JsonDeserializer(Settings()).TryDeserialize(stream, out JsonFragment[] items));
        Assert.Equal(new[] { "{\"x\":1}", "[2]", "3", "\"s\"", "{\"y\":[4]}" }, items.Select(i => i.JsonString));
    }

    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("[1,2,3]")]
    [InlineData("42")]
    public void ReadRawJsonValue_LastMember_ExcludesClosingBrace(string value)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = Settings();
        settings.ConfigureType<RawText>(t => t.SetCustomTypeReader(api =>
        {
            api.ReadRawJsonValue(out string raw);
            return new RawText { Raw = raw };
        }));
        var deserializer = new JsonDeserializer(settings);

        Assert.True(deserializer.TryDeserialize("{\"Value\":" + value + "}", out RawHolder holder));
        Assert.Equal(value, holder.Value.Raw);

        Assert.True(deserializer.TryDeserialize(value, out RawText root));
        Assert.Equal(value, root.Raw);

        var stream = new JsonDeserializerCoverageHelpers.ChunkedStream("{\"A\":" + value + ",\"B\":" + value + "}", 1);
        Assert.True(deserializer.TryDeserialize(stream, out TwoRaw two));
        Assert.Equal(value, two.A.Raw);
        Assert.Equal(value, two.B.Raw);
    }

    [Theory]
    [InlineData("12a")]
    [InlineData("1.5x")]
    [InlineData("-3_")]
    [InlineData("\"7\"x")]
    public void RootNumber_FollowedByGarbageAtEnd_IsRejected(string json)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(Settings());
        Assert.False(deserializer.TryDeserialize(json, out double _));
        Assert.False(deserializer.TryDeserialize(json, out int _));
        Assert.False(deserializer.TryDeserialize(json, out long _));
        Assert.False(deserializer.TryDeserialize(json, out decimal _));
        Assert.False(deserializer.TryDeserialize(json, out float _));
    }

    [Theory]
    [InlineData("12", 12)]
    [InlineData("12 ", 12)]
    [InlineData("-1.5", -1.5)]
    [InlineData("1e2", 100)]
    [InlineData("\"7\"", 7)]
    public void ExtensionApi_TryReadNumber_AtEndOfData_IsAccepted(string json, double expected)
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateNumberProbeDeserializer().TryDeserialize(json, out NumberProbe probe));
        Assert.True(probe.Success);
        Assert.Equal(expected, probe.Value);
    }

    [Theory]
    [InlineData("12a")]
    [InlineData("1.5x")]
    [InlineData("-3_")]
    [InlineData("\"7\"x")]
    public void ExtensionApi_TryReadNumber_FollowedByGarbageAtEnd_ReturnsFalse(string json)
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateNumberProbeDeserializer().TryDeserialize(json, out NumberProbe probe));
        Assert.False(probe.Success);
    }

    public class NumberProbe { public bool Success; public double Value; }
    public class TwoProbes { public NumberProbe A; public NumberProbe B; }

    [Theory]
    [InlineData("{\"A\":\"7\",\"B\":\"8\"}")]
    [InlineData("{\"A\":\"7\" ,\"B\":8}")]
    [InlineData("{\"A\":7,\"B\":\"8\"}")]
    public void ExtensionApi_TryReadNumber_QuotedNumber_ConsumesClosingQuote(string json)
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(CreateNumberProbeDeserializer().TryDeserialize(json, out TwoProbes probes));
        Assert.Equal(7, probes.A.Value);
        Assert.Equal(8, probes.B.Value);
        Assert.True(probes.A.Success && probes.B.Success);
    }

    static JsonDeserializer CreateNumberProbeDeserializer()
    {
        var settings = Settings();
        settings.ConfigureType<NumberProbe>(t => t.SetCustomTypeReader(api =>
        {
            var probe = new NumberProbe { Success = api.TryReadFloatingPointValue(out double value), Value = value };
            return probe;
        }));
        return new JsonDeserializer(settings);
    }

    [Theory]
    [InlineData("12", 12)]
    [InlineData("12 ", 12)]
    [InlineData("-1.5", -1.5)]
    [InlineData("1e2", 100)]
    public void RootNumber_AtEndOfData_IsAccepted(string json, double expected)
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new JsonDeserializer(Settings()).TryDeserialize(json, out double value));
        Assert.Equal(expected, value);
        Assert.True(new JsonDeserializer(Settings()).TryDeserialize(Encoding.UTF8.GetBytes(json), out double fromBytes));
        Assert.Equal(expected, fromBytes);
    }
}

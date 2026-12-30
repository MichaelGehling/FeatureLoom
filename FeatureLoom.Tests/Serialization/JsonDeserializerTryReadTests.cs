using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Regression tests for the <c>Try*</c> reading methods of the <see cref="JsonDeserializer.ExtensionApi"/>
/// and the deserializer's <c>Try*</c> entry points (overflow, position restore, buffer handling, logging).
/// </summary>
public class JsonDeserializerTryReadTests
{
    class Probe
    {
        public bool Success;
        public long Signed;
        public ulong Unsigned;
        public double Double;
        public string Raw;
    }

    static JsonDeserializer CreateProbeDeserializer(Func<JsonDeserializer.ExtensionApi, Probe> read, int initialBufferSize = 0)
    {
        var settings = new JsonDeserializer.Settings();
        if (initialBufferSize > 0) settings.initialBufferSize = initialBufferSize;
        settings.ConfigureType<Probe>(typeSettings => typeSettings.SetCustomTypeReader(api => read(api)));
        return new JsonDeserializer(settings);
    }

    static Probe ReadSignedOrRaw(JsonDeserializer.ExtensionApi api)
    {
        var probe = new Probe { Success = api.TryReadSignedIntegerValue(out long value), Signed = value };
        if (!probe.Success) api.ReadRawJsonValue(out probe.Raw);
        return probe;
    }

    static Probe ReadUnsignedOrRaw(JsonDeserializer.ExtensionApi api)
    {
        var probe = new Probe { Success = api.TryReadUnsignedIntegerValue(out ulong value), Unsigned = value };
        if (!probe.Success) api.ReadRawJsonValue(out probe.Raw);
        return probe;
    }

    [Theory]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("1e18", 1_000_000_000_000_000_000L)]
    [InlineData("-12", -12L)]
    public void TryReadSignedIntegerValue_InRange_Succeeds(string json, long expected)
    {
        var deserializer = CreateProbeDeserializer(ReadSignedOrRaw);
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(expected, probe.Signed);
    }

    [Theory]
    [InlineData("9223372036854775808")]
    [InlineData("-9223372036854775809")]
    [InlineData("18446744073709551616")]
    [InlineData("99999999999999999999999")]
    [InlineData("1e19")]
    [InlineData("1e20")]
    [InlineData("-1e20")]
    public void TryReadSignedIntegerValue_OutOfRange_ReturnsFalseAndRestoresPosition(string json)
    {
        var deserializer = CreateProbeDeserializer(ReadSignedOrRaw);
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.False(probe.Success);
        Assert.Equal(json, probe.Raw);
    }

    [Theory]
    [InlineData("18446744073709551615", ulong.MaxValue)]
    [InlineData("1e19", 10_000_000_000_000_000_000UL)]
    public void TryReadUnsignedIntegerValue_InRange_Succeeds(string json, ulong expected)
    {
        var deserializer = CreateProbeDeserializer(ReadUnsignedOrRaw);
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(expected, probe.Unsigned);
    }

    [Theory]
    [InlineData("18446744073709551616")]
    [InlineData("99999999999999999999999")]
    [InlineData("1e20")]
    [InlineData("2e19")]
    public void TryReadUnsignedIntegerValue_OutOfRange_ReturnsFalseAndRestoresPosition(string json)
    {
        var deserializer = CreateProbeDeserializer(ReadUnsignedOrRaw);
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.False(probe.Success);
        Assert.Equal(json, probe.Raw);
    }

    [Theory]
    [InlineData("1e20")]
    [InlineData("2e19")]
    [InlineData("1e40")]
    public void Deserialize_IntegerExponentOverflow_Fails(string json)
    {
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { logCatchedExceptions = false });
        Assert.False(deserializer.TryDeserialize(json, out long _));
        Assert.False(deserializer.TryDeserialize(json, out ulong _));
        Assert.False(deserializer.TryDeserialize(json, out int _));
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"1.5x\"")]
    public void TryReadFloatingPointValue_NonNumberString_ReturnsFalseAndRestoresPosition(string json)
    {
        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe { Success = api.TryReadFloatingPointValue(out double value), Double = value };
            if (!probe.Success) api.ReadRawJsonValue(out probe.Raw);
            return probe;
        });
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.False(probe.Success);
        Assert.Equal(json, probe.Raw);
    }

    [Theory]
    [InlineData("\"1.5\"", 1.5)]
    [InlineData("\"NaN\"", double.NaN)]
    [InlineData("\"-Infinity\"", double.NegativeInfinity)]
    [InlineData("-2.5e1", -25.0)]
    public void TryReadFloatingPointValue_NumberOrSpecialString_Succeeds(string json, double expected)
    {
        var deserializer = CreateProbeDeserializer(api => new Probe { Success = api.TryReadFloatingPointValue(out double value), Double = value });
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(expected, probe.Double);

        Assert.True(new JsonDeserializer().TryDeserialize(json, out double direct));
        Assert.Equal(expected, direct);
    }

    [Fact]
    public void QuotedNumber_NonStrict_IsReadAsFloatingPoint()
    {
        var deserializer = new JsonDeserializer();
        Assert.True(deserializer.TryDeserialize("\"1.5\"", out float f));
        Assert.Equal(1.5f, f);
        Assert.True(deserializer.TryDeserialize("\"1.5\"", out decimal d));
        Assert.Equal(1.5m, d);
        Assert.True(deserializer.TryDeserialize("\"-2e1\"", out double? nd));
        Assert.Equal(-20.0, nd);
        Assert.False(deserializer.TryDeserialize("\"abc\"", out double _));
    }

    class IntHolder
    {
        public int A;
    }

    [Fact]
    public void TryReadObjectValue_Failure_RestoresPosition()
    {
        const string json = "{\"A\":\"not a number\"}";
        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe { Success = api.TryReadObjectValue(out IntHolder _, default) };
            if (!probe.Success) api.ReadRawJsonValue(out probe.Raw);
            return probe;
        });
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.False(probe.Success);
        Assert.Equal(json, probe.Raw);
    }

    [Fact]
    public void TryReadArrayValue_Failure_RestoresPosition()
    {
        const string json = "[1,2,\"x\"]";
        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe { Success = api.TryReadArrayValue(out List<int> _, default) };
            if (!probe.Success) api.ReadRawJsonValue(out probe.Raw);
            return probe;
        });
        Assert.True(deserializer.TryDeserialize(json, out Probe probe));
        Assert.False(probe.Success);
        Assert.Equal(json, probe.Raw);
    }

    static string CreateLargeArrayJson(int count) => "[" + string.Join(",", Enumerable.Range(0, count)) + "]";

    [Fact]
    public void TryReadArrayValue_ValueLargerThanStreamBuffer_Succeeds()
    {
        // 16 KB is the minimal buffer size; the array is larger, so the buffer must be grown while reading.
        string json = CreateLargeArrayJson(10_000);
        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe { Success = api.TryReadArrayValue(out List<int> list, default) };
            probe.Signed = probe.Success ? list.Count : -1;
            return probe;
        }, 16 * 1024);

        deserializer.SetDataSource(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.True(deserializer.TryDeserialize(out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(10_000, probe.Signed);
    }

    [Fact]
    public void TryReadObjectValue_ValueLargerThanStreamBuffer_Succeeds()
    {
        string json = "{\"Items\":" + CreateLargeArrayJson(10_000) + "}";
        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe { Success = api.TryReadObjectValue(out ListHolder holder, default) };
            probe.Signed = probe.Success ? holder.Items.Count : -1;
            return probe;
        }, 16 * 1024);

        deserializer.SetDataSource(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.True(deserializer.TryDeserialize(out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(10_000, probe.Signed);
    }

    class ListHolder
    {
        public List<int> Items;
    }

    [Fact]
    public void TryReadRawJsonValue_ValueLargerThanStreamBuffer_Succeeds()
    {
        string json = CreateLargeArrayJson(10_000);
        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe { Success = api.TryReadRawJsonValue(out string raw) };
            probe.Raw = raw;
            return probe;
        }, 16 * 1024);

        deserializer.SetDataSource(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.True(deserializer.TryDeserialize(out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(json, probe.Raw);
    }

    public class RefLeaf { public string Name; }
    public class RefWrapper { public RefLeaf Inner; }
    public class RefRoot { public RefWrapper W; public RefLeaf Other; }

    static JsonDeserializer CreateRefWrapperDeserializer(Func<JsonDeserializer.PreparationApi, ByteSegment> prepareName)
    {
        var settings = new JsonDeserializer.Settings
        {
            referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault,
            rethrowExceptions = false,
            logCatchedExceptions = false
        };
        settings.ConfigureType<RefWrapper>(t => t.SetCustomTypeReader((JsonDeserializer.PreparationApi prep) =>
        {
            ByteSegment fieldName = prepareName(prep);
            return (JsonDeserializer.ExtensionApi api) =>
            {
                Assert.True(api.TryReadObjectValue(out RefLeaf leaf, fieldName));
                return new RefWrapper { Inner = leaf };
            };
        }));
        return new JsonDeserializer(settings);
    }

    // $ref paths are compared in their raw (escaped) JSON form: {"W":{...},"Other":{"$ref":"$.W.a\"b"}}
    const string RefJsonWithEscapedName = "{\"W\":{\"Name\":\"x\"},\"Other\":{\"$ref\":\"$.W.a\\\"b\"}}";

    [Fact]
    public void ConvertFieldNameToByteSegment_NameRequiringEscaping_ResolvesRefPath()
    {
        var deserializer = CreateRefWrapperDeserializer(prep => prep.ConvertFieldNameToByteSegment("a\"b"));
        Assert.True(deserializer.TryDeserialize(RefJsonWithEscapedName, out RefRoot root));
        Assert.Equal("x", root.W.Inner.Name);
        Assert.Same(root.W.Inner, root.Other);
    }

    [Fact]
    public void ConvertStringToByteSegment_DoesNotEscape_SoRefPathToEscapedNameIsNotResolved()
    {
        var deserializer = CreateRefWrapperDeserializer(prep => prep.ConvertStringToByteSegment("a\"b"));
        Assert.False(deserializer.TryDeserialize(RefJsonWithEscapedName, out RefRoot _));
    }

    [Fact]
    public void ConvertFieldNameToByteSegment_PlainName_IsUnchanged()
    {
        var deserializer = CreateRefWrapperDeserializer(prep =>
        {
            Assert.Equal(prep.ConvertStringToByteSegment("Name_\u00e4"), prep.ConvertFieldNameToByteSegment("Name_\u00e4"));
            return prep.ConvertFieldNameToByteSegment("plain");
        });
        Assert.True(deserializer.TryDeserialize("{\"W\":{\"Name\":\"x\"},\"Other\":{\"$ref\":\"$.W.plain\"}}", out RefRoot root));
        Assert.Same(root.W.Inner, root.Other);
    }

    [Fact]
    public void ConvertFieldNameToByteSegment_LoneSurrogate_IsEscapedAndResolvesRefPath()
    {
        var deserializer = CreateRefWrapperDeserializer(prep => prep.ConvertFieldNameToByteSegment("a\uD800"));
        Assert.True(deserializer.TryDeserialize("{\"W\":{\"Name\":\"x\"},\"Other\":{\"$ref\":\"$.W.a\\uD800\"}}", out RefRoot root));
        Assert.Same(root.W.Inner, root.Other);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Long_CrossingEndOfFullBuffer_IsReadCompletely(bool leadingItem) => AssertNumberCrossingEndOfFullBuffer("1234567890123456", 1234567890123456L, 7L, leadingItem);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ulong_CrossingEndOfFullBuffer_IsReadCompletely(bool leadingItem) => AssertNumberCrossingEndOfFullBuffer("1234567890123456", 1234567890123456UL, 7UL, leadingItem);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Int_CrossingEndOfFullBuffer_IsReadCompletely(bool leadingItem) => AssertNumberCrossingEndOfFullBuffer("1234567890", 1234567890, 7, leadingItem);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decimal_CrossingEndOfFullBuffer_IsReadCompletely(bool leadingItem) => AssertNumberCrossingEndOfFullBuffer("12345.678901", 12345.678901m, 7m, leadingItem);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Double_CrossingEndOfFullBuffer_IsReadCompletely(bool leadingItem) => AssertNumberCrossingEndOfFullBuffer("1234.5678901", 1234.5678901, 7.0, leadingItem);

    /// <summary>
    /// Places <paramref name="numberText"/> so that it is split at every possible position by the end of the
    /// completely filled stream buffer. Optionally a leading top-level item moves the array start into the
    /// middle of the buffer (so the buffer could be compacted instead of grown).
    /// </summary>
    static void AssertNumberCrossingEndOfFullBuffer<T>(string numberText, T expected, T seven, bool leadingItem)
    {
        const int bufferSize = 16 * 1024;
        string leading = leadingItem ? "\"" + new string('a', 9000) + "\" " : "";
        for (int split = 1; split < numberText.Length; split++)
        {
            int padding = bufferSize - split - leading.Length - 1;
            string json = leading + "[" + new string(' ', padding) + numberText + ",7]";
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { initialBufferSize = bufferSize });
            deserializer.SetDataSource(new MemoryStream(Encoding.UTF8.GetBytes(json)));
            if (leadingItem) Assert.True(deserializer.TryDeserialize(out string _));
            Assert.True(deserializer.TryDeserialize(out T[] values), $"split {split}");
            Assert.Equal(new[] { expected, seven }, values);
        }
    }

    [Fact]
    public void UndoReadHandle_RestoresPosition_WhenValueCrossesEndOfFullBuffer()
    {
        // The first value moves the start of the second value into the middle of the 16 KB buffer.
        // Reading the numbers of the second value reaches the end of the full buffer, which must not
        // break an undo handle created before (the buffer must not be compacted in the middle of a value).
        string first = "\"" + new string('a', 9000) + "\"";
        string second = CreateLargeArrayJson(2_000);
        Assert.True(second.Length > 16 * 1024 - first.Length);
        Assert.True(second.Length < 16 * 1024);

        var deserializer = CreateProbeDeserializer(api =>
        {
            var probe = new Probe();
            using (var undoHandle = api.CreateUndoReadHandle())
            {
                probe.Success = api.TryReadArrayValue(out List<int> list, default);
                probe.Signed = probe.Success ? list.Count : -1;
            }
            api.ReadRawJsonValue(out probe.Raw);
            return probe;
        }, 16 * 1024);

        deserializer.SetDataSource(new MemoryStream(Encoding.UTF8.GetBytes(first + " " + second)));
        Assert.True(deserializer.TryDeserialize(out string firstValue));
        Assert.Equal(9002, firstValue.Length + 2);
        Assert.True(deserializer.TryDeserialize(out Probe probe));
        Assert.True(probe.Success);
        Assert.Equal(2_000, probe.Signed);
        Assert.Equal(second, probe.Raw);
    }

    class Plain
    {
        public int A;
    }

    [Fact]
    public void TryDeserialize_TypeOverload_LogCatchedExceptionsFalse_DoesNotLog()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { logCatchedExceptions = false });

        Assert.False(deserializer.TryDeserialize("{\"A\":\"x\"}", typeof(Plain), out object _));
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void TryPopulate_LogCatchedExceptionsFalse_DoesNotLog()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { logCatchedExceptions = false });

        var item = new Plain();
        Assert.False(deserializer.TryPopulate("{\"A\":\"x\"}", item));
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void TryDeserialize_TypeOverload_LogCatchedExceptionsTrue_Logs()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { logCatchedExceptions = true });

        Assert.False(deserializer.TryDeserialize("{\"A\":\"x\"}", typeof(Plain), out object _));
        Assert.True(TestHelper.HasAnyLogError());
    }

    struct PlainStruct
    {
        public int A;
        public int B;
    }

    [Fact]
    public void TryPopulate_Struct_EmptyFragment_KeepsItem()
    {
        var deserializer = new JsonDeserializer();
        var item = new PlainStruct { A = 1, B = 2 };

        Assert.False(deserializer.TryPopulate(new JsonFragment((string)null), ref item));
        Assert.Equal(1, item.A);
        Assert.Equal(2, item.B);
    }

    [Fact]
    public void TryPopulate_Class_JsonFragment_PopulatesItem()
    {
        var deserializer = new JsonDeserializer();
        var item = new Plain { A = 1 };

        Assert.True(deserializer.TryPopulate(new JsonFragment("{\"A\":5}"), item));
        Assert.Equal(5, item.A);
        Assert.True(deserializer.TryPopulate(new JsonFragment(Encoding.UTF8.GetBytes("{\"A\":6}")), item));
        Assert.Equal(6, item.A);
        Assert.False(deserializer.TryPopulate(new JsonFragment((string)null), item));
        Assert.Equal(6, item.A);
    }

    [Fact]
    public void TryPopulate_ByteArray_PopulatesClassAndStruct()
    {
        var deserializer = new JsonDeserializer();
        var item = new Plain();
        Assert.True(deserializer.TryPopulate(Encoding.UTF8.GetBytes("{\"A\":7}"), item));
        Assert.Equal(7, item.A);

        var structItem = new PlainStruct { B = 2 };
        Assert.True(deserializer.TryPopulate(Encoding.UTF8.GetBytes("{\"A\":8}"), ref structItem));
        Assert.Equal(8, structItem.A);
        Assert.Equal(2, structItem.B);
    }

    [Fact]
    public void SetDataSource_JsonFragment_UsesWholeFragment()
    {
        var deserializer = new JsonDeserializer();
        deserializer.SetDataSource(new JsonFragment("[1,2,3]"));
        Assert.True(deserializer.TryDeserialize(out int[] values));
        Assert.Equal(new[] { 1, 2, 3 }, values);
    }

    class ComputedPropertyHolder
    {
        public int A;

        [JsonInclude]
        public int Doubled => A * 2;
    }

    [Fact]
    public void Deserialize_JsonIncludeGetOnlyProperty_PrivateFieldsMode_IsIgnoredOnRead()
    {
        var deserializer = new JsonDeserializer(new JsonDeserializer.Settings
        {
            dataAccess = JsonDeserializer.DataAccess.PublicAndPrivateFields,
            logCatchedExceptions = false
        });

        Assert.True(deserializer.TryDeserialize("{\"A\":3,\"Doubled\":6}", out ComputedPropertyHolder item));
        Assert.Equal(3, item.A);
    }
}

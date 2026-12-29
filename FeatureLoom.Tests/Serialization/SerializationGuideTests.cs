using FeatureLoom.Helpers;
using System.IO;
using System.Text;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Serialization/README.md.</summary>
public class SerializationGuideTests
{
    public class Sample
    {
        public int SensorId;
        public double Value;
        public string Comment;
    }

    [Fact]
    public void SelectiveSerializer_RoundTripsDeclaredMembersOnly()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var serializer = new SelectiveSerializer<Sample>(() => new Sample())
            .Member(1, s => s.SensorId, (s, v) => s.SensorId = v)
            .Member(2, s => s.Value, (s, v) => s.Value = v);

        byte[] data = serializer.Serialize(new Sample { SensorId = 7, Value = 1.5, Comment = "not stored" });
        Assert.True(serializer.TryDeserialize(data, out Sample copy));

        Assert.Equal(7, copy.SensorId);
        Assert.Equal(1.5, copy.Value);
        Assert.Null(copy.Comment);
        Assert.False(TestHelper.HasAnyLogError());
    }

    [Fact]
    public void Base64Streams_EncodeAndDecode()
    {
        using var testContext = TestHelper.PrepareTestContext();
        byte[] payload = Encoding.UTF8.GetBytes("Hello FeatureLoom");

        var target = new MemoryStream();
        using (var encoder = new Base64EncodingStream(target, propagateDispose: false))
        {
            encoder.Write(payload, 0, payload.Length);
            encoder.FlushFinalBlock();
        }
        string base64 = Encoding.ASCII.GetString(target.ToArray());

        using var decoder = new Base64DecodingStream(new MemoryStream(Encoding.ASCII.GetBytes(base64)));
        var decoded = new MemoryStream();
        decoder.CopyTo(decoded);

        Assert.Equal(System.Convert.ToBase64String(payload), base64);
        Assert.Equal(payload, decoded.ToArray());
        Assert.False(TestHelper.HasAnyLogError());
    }

    public class Config
    {
        public string Name;
        public int Port;
    }

    [Fact]
    public void XmlHelper_SerializesAndDeserializes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(XmlHelper.TrySerializeToXmlString(new Config { Name = "srv", Port = 8080 }, out string xml));
        Assert.True(XmlHelper.TryDeserializeXml(xml, out Config copy));
        Assert.True(XmlHelper.TryExtractXmlNode(xml, "/Config/Port", out string portNode));

        Assert.Equal("srv", copy.Name);
        Assert.Equal(8080, copy.Port);
        Assert.Contains("8080", portNode);
        Assert.False(TestHelper.HasAnyLogError());
    }
}

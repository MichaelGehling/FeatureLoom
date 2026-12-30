using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Schema;
using System.Collections.Generic;
using System.Xml.Serialization;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Serialization;

public class XmlHelperTests
{
    public class Config
    {
        public string Name;
        public int Port;
    }

    public class Wrapper
    {
        public Config Config;
    }

    public class NoDefaultConstructor
    {
        public NoDefaultConstructor(int x) => X = x;
        public int X { get; set; }
    }

    [XmlType("Reading")]
    public class Measurement
    {
        [XmlAttribute] public string Unit { get; set; }
        [XmlAttribute("q")] public int Quality;
        [XmlText] public string Value { get; set; }
    }

    public class AllAttributeTypes
    {
        [XmlAttribute] public string S;
        [XmlAttribute] public int I;
        [XmlAttribute] public bool B;
        [XmlAttribute] public decimal M;
        [XmlAttribute] public double D;
        [XmlAttribute] public float F;
        [XmlAttribute] public long L;
        [XmlAttribute] public short Sh;
        [XmlAttribute] public byte By;
        [XmlAttribute] public DateTime Dt;
        [XmlAttribute] public Guid G;
        [XmlText] public string Text;
    }

    public class Item
    {
        public string Id;
    }

    public class SpecialItem : Item
    {
        public int Level;
    }

    public class Station
    {
        public string Name { get; set; }
        [XmlArrayItem(typeof(Item)), XmlArrayItem(typeof(SpecialItem))] public List<Item> Items { get; set; }
        public Measurement[] Readings { get; set; }
        [XmlIgnore] public Config IgnoredProperty { get; set; }
        public AllAttributeTypes Details;
        [XmlArrayItem(typeof(Item)), XmlArrayItem(typeof(SpecialItem))] public Item[] MoreItems;
        public List<Measurement> History;
        [XmlIgnore] public Config IgnoredField;
    }

    public class ByteAttribute
    {
        [XmlAttribute] public byte Level;
        [XmlText] public string Text;
    }

    public class NullableMembers
    {
        public int? A { get; set; }
        public double? B { get; set; }
    }

    private const string ConfigXml = "<Config><Name>srv</Name><Port>8080</Port></Config>";

    private static Station CreateStation() => new Station
    {
        Name = "north",
        Items = new List<Item> { new Item { Id = "a" }, new SpecialItem { Id = "b", Level = 3 } },
        Readings = new[] { new Measurement { Unit = "C", Quality = 2, Value = "21.5" } },
        IgnoredProperty = new Config { Name = "ignored" },
        Details = new AllAttributeTypes
        {
            S = "s", I = -1, B = true, M = 1.5m, D = 2.5, F = 3.5f, L = long.MaxValue, Sh = short.MinValue, By = 100,
            Dt = new DateTime(2020, 1, 2, 3, 4, 5), G = new Guid("00112233-4455-6677-8899-aabbccddeeff"), Text = "details"
        },
        MoreItems = new Item[] { new SpecialItem { Id = "c", Level = 1 } },
        History = new List<Measurement> { new Measurement { Unit = "K", Value = "294.65" } },
    };

    [Fact]
    public void ToXmlElement_ReturnsTheDocumentElement()
    {
        var element = XmlHelper.ToXmlElement(ConfigXml);
        Assert.Equal("Config", element.Name);
        Assert.Equal("8080", element["Port"].InnerText);

        var document = new XmlDocument();
        element = XmlHelper.ToXmlElement("<a x=\"1\"/>", document);
        Assert.Same(document, element.OwnerDocument);
        Assert.Same(document.DocumentElement, element);

        Assert.Throws<XmlException>(() => XmlHelper.ToXmlElement("<a>"));
    }

    [Fact]
    public void TrySerializeToXmlString_WritesIndentedXml()
    {
        var config = new Config { Name = "srv", Port = 8080 };
        Assert.True(XmlHelper.TrySerializeToXmlString(config, out string xml));
        xml = xml.Replace("\r\n", "\n");
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-16\"?>\n<Config ", xml);
        Assert.EndsWith(">\n  <Name>srv</Name>\n  <Port>8080</Port>\n</Config>", xml);

        Assert.True(XmlHelper.TrySerializeToXmlString(config, out xml, omitXmlDeclaration: true));
        Assert.StartsWith("<Config ", xml);
        Assert.True(XmlHelper.TryDeserializeXml(xml, out Config copy));
        Assert.Equal("srv", copy.Name);
        Assert.Equal(8080, copy.Port);
    }

    [Fact]
    public void TrySerializeToXmlString_UnsupportedType_ReturnsFalse()
    {
        Assert.False(XmlHelper.TrySerializeToXmlString(new NoDefaultConstructor(1), out string xml));
        Assert.Null(xml);
    }

    [Fact]
    public void TryDeserializeXml_FromString()
    {
        Assert.True(XmlHelper.TryDeserializeXml(ConfigXml, out Config config));
        Assert.Equal("srv", config.Name);
        Assert.Equal(8080, config.Port);

        Assert.False(XmlHelper.TryDeserializeXml("<Config><Port>x</Port></Config>", out config));
        Assert.Null(config);
        Assert.False(XmlHelper.TryDeserializeXml("<Other/>", out config));
        Assert.False(XmlHelper.TryDeserializeXml("<Config>", out config));
        Assert.False(XmlHelper.TryDeserializeXml(ConfigXml, out NoDefaultConstructor _));
    }

    [Fact]
    public void TryDeserializeXml_FromStream_UsesTheEncodingAndLeavesTheStreamOpen()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("<Config><Name>äö</Name><Port>1</Port></Config>"));
        Assert.True(XmlHelper.TryDeserializeXml(stream, out Config config));
        Assert.Equal("äö", config.Name);
        Assert.Equal(1, config.Port);
        Assert.True(stream.CanRead);

        stream = new MemoryStream(Encoding.Unicode.GetBytes("<Config><Name>€</Name></Config>"));
        Assert.True(XmlHelper.TryDeserializeXml(stream, out config, Encoding.Unicode));
        Assert.Equal("€", config.Name);

        stream = new MemoryStream(Encoding.UTF8.GetBytes("<Config>"));
        Assert.False(XmlHelper.TryDeserializeXml(stream, out config));
        Assert.Null(config);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void TryDeserializeXml_FromStream_LeavesTheStreamOpenAlsoForUnsupportedTypes()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(ConfigXml));
        Assert.False(XmlHelper.TryDeserializeXml(stream, out NoDefaultConstructor _));
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void TryExtractXmlNode_ReturnsTheFirstMatch()
    {
        string xml = "<Root><Port>1</Port><Port>2</Port></Root>";
        Assert.True(XmlHelper.TryExtractXmlNode(xml, "/Root/Port", out string node));
        Assert.Equal("<Port>1</Port>", node);
        Assert.True(XmlHelper.TryExtractXmlNode(xml, "/Root/Port[2]", out XmlNode xmlNode));
        Assert.Equal("2", xmlNode.InnerText);

        Assert.False(XmlHelper.TryExtractXmlNode(xml, "/Root/Missing", out node));
        Assert.Null(node);
        Assert.False(XmlHelper.TryExtractXmlNode(xml, "/Root/[", out node));
        Assert.Null(node);
        Assert.False(XmlHelper.TryExtractXmlNode("<Root>", "/Root", out xmlNode));
        Assert.Null(xmlNode);
    }

    [Fact]
    public void TryGetAttribute_ConvertsTheValue()
    {
        var element = XmlHelper.ToXmlElement("<a n=\"5\" s=\"text\">content</a>");
        Assert.True(element.TryGetAttribute("n", out int number));
        Assert.Equal(5, number);
        Assert.True(element.TryGetAttribute("s", out string text));
        Assert.Equal("text", text);

        Assert.False(element.TryGetAttribute("s", out number));
        Assert.Equal(0, number);
        Assert.False(element.TryGetAttribute("missing", out text));
        Assert.Null(text);
        // A text node has no attribute collection.
        Assert.False(element.FirstChild.TryGetAttribute("n", out number));
    }

    [Fact]
    public void TryGetElementAndElements_SelectRelativeToTheNode()
    {
        var root = XmlHelper.ToXmlElement("<Root><Group><Port>1</Port><Port>2</Port></Group></Root>");
        var group = root.FirstChild;
        Assert.True(group.TryGetElements("Port", out XmlNodeList ports));
        Assert.Equal(new[] { "1", "2" }, ports.Cast<XmlNode>().Select(n => n.InnerText));
        Assert.True(group.TryGetElement("Port[2]", out XmlNode port));
        Assert.Equal("2", port.InnerText);

        Assert.False(group.TryGetElements("Missing", out ports));
        Assert.Equal(0, ports.Count);
        Assert.False(group.TryGetElement("Missing", out port));
        Assert.Null(port);

        Assert.False(group.TryGetElements("[", out ports));
        Assert.Null(ports);
        Assert.False(group.TryGetElement("[", out port));
        Assert.Null(port);
    }

    [Fact]
    public void TryDeserializeXmlElement_DeserializesTheSelectedNode()
    {
        string xml = "<Wrapper><Config><Name>inner</Name><Port>7</Port></Config></Wrapper>";
        Assert.True(XmlHelper.TryDeserializeXmlElement(xml, "/Wrapper/Config", out Config config));
        Assert.Equal("inner", config.Name);
        Assert.Equal(7, config.Port);

        Assert.False(XmlHelper.TryDeserializeXmlElement(xml, "/Wrapper/Missing", out config));
        Assert.Null(config);
        Assert.False(XmlHelper.TryDeserializeXmlElement(xml, "/Wrapper", out config));
        Assert.Null(config);
        Assert.False(XmlHelper.TryDeserializeXmlElement(xml, "/Wrapper/Config", out NoDefaultConstructor _));
    }

    [Fact]
    public void TrySerializeToXmlElement_CreatesADocument()
    {
        Assert.True(XmlHelper.TrySerializeToXmlElement(new Wrapper { Config = new Config { Name = "n", Port = 3 } }, out XmlElement element));
        Assert.Equal("Wrapper", element.Name);
        Assert.Same(element, element.OwnerDocument.DocumentElement);
        Assert.Equal("3", element.SelectSingleNode("Config/Port").InnerText);

        Assert.False(XmlHelper.TrySerializeToXmlElement(new NoDefaultConstructor(1), out element));
        Assert.Null(element);
    }

    [Fact]
    public void TryCreateXmlSchema_ValidatesSerializedObjects()
    {
        Assert.True(XmlHelper.TryCreateXmlSchema(typeof(Config), out XmlSchema schema, out string xsd));
        Assert.NotNull(schema);
        Assert.Contains("name=\"Config\"", xsd);

        Assert.True(XmlHelper.TrySerializeToXmlString(new Config { Name = "srv", Port = 1 }, out string xml));
        Assert.True(xml.ValidateXml(schema, out string[] errors));
        Assert.Empty(errors);

        Assert.False("<Config><Name>srv</Name><Port>x</Port></Config>".ValidateXml(schema, out errors));
        Assert.Single(errors);
        Assert.False("<Config><Unknown/></Config>".ValidateXml(schema, out errors));
        Assert.NotEmpty(errors);
        Assert.False("<Config>".ValidateXml(schema, out errors));
        Assert.StartsWith("XML Parsing error: ", errors.Last());
    }

    [Fact]
    public void TryCreateXmlSchema_PatchesTextTypesToSimpleContentWithAttributes()
    {
        Assert.True(XmlHelper.TryCreateXmlSchema(typeof(Station), out XmlSchema schema, out string xsd));

        var complexTypes = schema.Items.OfType<XmlSchemaComplexType>().ToDictionary(t => t.Name);
        var reading = Assert.IsType<XmlSchemaSimpleContentExtension>(Assert.IsType<XmlSchemaSimpleContent>(complexTypes["Reading"].ContentModel).Content);
        Assert.Equal(new XmlQualifiedName("string", XmlSchema.Namespace), reading.BaseTypeName);
        Assert.Null(complexTypes["Reading"].Particle);
        var readingAttributes = reading.Attributes.Cast<XmlSchemaAttribute>().ToDictionary(a => a.Name, a => a.SchemaTypeName.Name);
        Assert.Equal(new Dictionary<string, string> { ["Unit"] = "string", ["q"] = "int" }, readingAttributes);

        var details = (XmlSchemaSimpleContentExtension)((XmlSchemaSimpleContent)complexTypes["AllAttributeTypes"].ContentModel).Content;
        var detailAttributes = details.Attributes.Cast<XmlSchemaAttribute>().ToDictionary(a => a.Name, a => a.SchemaTypeName.Name);
        Assert.Equal("string", detailAttributes["S"]);
        Assert.Equal("int", detailAttributes["I"]);
        Assert.Equal("boolean", detailAttributes["B"]);
        Assert.Equal("decimal", detailAttributes["M"]);
        Assert.Equal("double", detailAttributes["D"]);
        Assert.Equal("float", detailAttributes["F"]);
        Assert.Equal("long", detailAttributes["L"]);
        Assert.Equal("short", detailAttributes["Sh"]);
        Assert.Equal("dateTime", detailAttributes["Dt"]);
        Assert.Equal("string", detailAttributes["G"]);
        Assert.Contains("simpleContent", xsd);

        // Types without text member keep their content.
        Assert.Null(complexTypes["Item"].ContentModel);

        Assert.True(XmlHelper.TrySerializeToXmlString(CreateStation(), out string xml));
        Assert.True(xml.ValidateXml(schema, out string[] errors), string.Join("\n", errors));
    }

    [Fact]
    public void TryCreateXmlSchema_UnsupportedType_ReturnsFalse()
    {
        Assert.False(XmlHelper.TryCreateXmlSchema(typeof(IDisposable), out XmlSchema schema, out string xsd));
        Assert.Null(schema);
        Assert.Null(xsd);
    }

    [Fact]
    public void TryCreateXmlSchema_ByteAttribute_AcceptsTheFullByteRange()
    {
        Assert.True(XmlHelper.TryCreateXmlSchema(typeof(ByteAttribute), out XmlSchema schema, out _));
        Assert.True(XmlHelper.TrySerializeToXmlString(new ByteAttribute { Level = 200, Text = "t" }, out string xml));
        Assert.True(xml.ValidateXml(schema, out string[] errors), string.Join("\n", errors));
    }

    [Fact]
    public void TryCreateXmlSchema_DifferentNullableMembers_Succeeds()
    {
        Assert.True(XmlHelper.TryCreateXmlSchema(typeof(NullableMembers), out XmlSchema schema, out _));
        Assert.True(XmlHelper.TrySerializeToXmlString(new NullableMembers { A = 1, B = 2.5 }, out string xml));
        Assert.True(xml.ValidateXml(schema, out string[] errors), string.Join("\n", errors));
    }
}

using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml;
using System.Xml.Schema;
using System.Xml.Serialization;

namespace FeatureLoom.Serialization;

/// <summary>
/// Helper methods for XML serialization (based on <see cref="XmlSerializer"/>), XPath extraction and schema handling.
/// </summary>
/// <remarks>
/// Thin convenience layer over the BCL XML APIs, extended on demand.
/// The <c>Try*</c> methods catch all exceptions (unless noted otherwise) and return false instead.
/// </remarks>
public static class XmlHelper
{
    /// <summary>
    /// Parses an XML string and returns its document element.
    /// </summary>
    /// <param name="xml">The XML text.</param>
    /// <param name="xmlDoc">The document to load the XML into; a new one is created if null.</param>
    /// <returns>The document element of the loaded XML.</returns>
    /// <exception cref="XmlException">The XML is invalid.</exception>
    public static XmlElement ToXmlElement(string xml, XmlDocument xmlDoc = null)
    {
        if (xmlDoc == null) xmlDoc = new XmlDocument();
        xmlDoc.LoadXml(xml);
        return xmlDoc.DocumentElement;
    }

    /// <summary>
    /// Tries to deserialize an object of type <typeparamref name="T"/> from an XML stream using <see cref="XmlSerializer"/>.
    /// </summary>
    /// <param name="stream">The stream with the XML data. It is left open; the caller keeps ownership.</param>
    /// <param name="xmlObject">The deserialized object, or default on failure.</param>
    /// <param name="encoding">The text encoding of the stream; UTF-8 if null.</param>
    /// <returns>True on success, false if any exception occurred.</returns>
    public static bool TryDeserializeXml<T>(Stream stream, out T xmlObject, Encoding encoding = null)
    {
        try
        {
            encoding ??= Encoding.UTF8;
            XmlSerializer serializer = new XmlSerializer(typeof(T));
            using (StreamReader streamReader = new StreamReader(stream, encoding, true, 1024, leaveOpen: true))
            using (XmlReader reader = XmlReader.Create(streamReader))
            {
                xmlObject = (T)serializer.Deserialize(reader);
            }

            return true;
        }
        catch
        {
            xmlObject = default;
            return false;
        }
    }

    /// <summary>
    /// Tries to deserialize an object of type <typeparamref name="T"/> from an XML string using <see cref="XmlSerializer"/>.
    /// </summary>
    /// <param name="xmlString">The XML text.</param>
    /// <param name="xmlObject">The deserialized object, or default on failure.</param>
    /// <returns>True on success, false if any exception occurred.</returns>
    public static bool TryDeserializeXml<T>(string xmlString, out T xmlObject)
    {
        try
        {
            XmlSerializer serializer = new XmlSerializer(typeof(T));
            using (StringReader stringReader = new StringReader(xmlString))
            using (XmlReader reader = XmlReader.Create(stringReader))
            {
                xmlObject = (T)serializer.Deserialize(reader);
            }

            return true;
        }
        catch
        {
            xmlObject = default;
            return false;
        }
    }

    /// <summary>
    /// Tries to select the first node matching an XPath expression in an XML string and returns its outer XML.
    /// </summary>
    /// <param name="xmlString">The XML text.</param>
    /// <param name="xPath">The XPath expression.</param>
    /// <param name="xmlNode">The outer XML of the selected node, or null on failure.</param>
    /// <returns>True if a node was found, false if none matched or any exception occurred.</returns>
    public static bool TryExtractXmlNode(string xmlString, string xPath, out string xmlNode)
    {               
        if (TryExtractXmlNode(xmlString, xPath, out XmlNode node))
        {
            xmlNode = node.OuterXml;
            return true;
        }   
        
        xmlNode = null;
        return false;
    }

    /// <summary>
    /// Tries to select the first node matching an XPath expression in an XML string.
    /// </summary>
    /// <param name="xmlString">The XML text.</param>
    /// <param name="xPath">The XPath expression.</param>
    /// <param name="xmlNode">The selected node, or null on failure.</param>
    /// <returns>True if a node was found, false if none matched or any exception occurred.</returns>
    public static bool TryExtractXmlNode(string xmlString, string xPath, out XmlNode xmlNode)
    {
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xmlString);
            xmlNode = doc.SelectSingleNode(xPath);
            return xmlNode != null;
        }
        catch
        {
            xmlNode = null;
            return false;
        }
    }

    /// <summary>
    /// Tries to read an attribute of the node and convert its value to <typeparamref name="T"/>.
    /// </summary>
    /// <param name="node">The node holding the attribute; must not be null.</param>
    /// <param name="attributeName">The name of the attribute.</param>
    /// <param name="attributeValue">The converted value, or default on failure.</param>
    /// <returns>True if the attribute exists and its value could be converted, otherwise false.</returns>
    /// <remarks>Unlike the other <c>Try*</c> methods, this one does not catch exceptions.</remarks>
    public static bool TryGetAttribute<T>(this XmlNode node, string attributeName, out T attributeValue)
    {
        if (node.Attributes != null)
        {
            var attr = node.Attributes[attributeName];
            if (attr != null && attr.Value != null)
            {
                return attr.Value.TryConvertTo(out attributeValue);
            }
        }
        attributeValue = default;
        return false;
    }

    /// <summary>
    /// Tries to select all nodes matching an XPath expression relative to the node.
    /// </summary>
    /// <param name="node">The context node.</param>
    /// <param name="xPath">The XPath expression.</param>
    /// <param name="elements">The matching nodes; null if an exception occurred.</param>
    /// <returns>True if at least one node matched, false if none matched or any exception occurred.</returns>
    public static bool TryGetElements(this XmlNode node, string xPath, out XmlNodeList elements)
    {
        try
        {
            elements = node.SelectNodes(xPath);
            return elements != null && elements.Count > 0;
        }
        catch
        {
            elements = null;
            return false;
        }
    }

    /// <summary>
    /// Tries to select the first node matching an XPath expression relative to the node.
    /// </summary>
    /// <param name="node">The context node.</param>
    /// <param name="xPath">The XPath expression.</param>
    /// <param name="element">The selected node, or null on failure.</param>
    /// <returns>True if a node was found, false if none matched or any exception occurred.</returns>
    public static bool TryGetElement(this XmlNode node, string xPath, out XmlNode element)
    {
        try
        {
            element = node.SelectSingleNode(xPath);
            return element != null;
        }
        catch
        {
            element = null;
            return false;
        }
    }

    /// <summary>
    /// Tries to select the first node matching an XPath expression in an XML string and deserialize it
    /// as <typeparamref name="T"/> using <see cref="XmlSerializer"/>.
    /// </summary>
    /// <param name="xmlString">The XML text.</param>
    /// <param name="xPath">The XPath expression selecting the node to deserialize.</param>
    /// <param name="xmlObject">The deserialized object, or default on failure.</param>
    /// <returns>True on success, false if no node matched or any exception occurred.</returns>
    public static bool TryDeserializeXmlElement<T>(string xmlString, string xPath, out T xmlObject)
    {
        try
        {
            xmlObject = default!;
            if (!TryExtractXmlNode(xmlString, xPath, out string targetXml)) return false;

            // Deserialize the target node
            XmlSerializer serializer = new XmlSerializer(typeof(T));
            using (StringReader stringReader = new StringReader(targetXml))
            using (XmlReader reader = XmlReader.Create(stringReader))
            {
                xmlObject = (T)serializer.Deserialize(reader)!;
            }

            return true;
        }
        catch
        {
            xmlObject = default!;
            return false;
        }
    }

    /// <summary>
    /// Tries to serialize an object with <see cref="XmlSerializer"/> into a new <see cref="XmlDocument"/>.
    /// </summary>
    /// <param name="obj">The object to serialize.</param>
    /// <param name="xmlElement">The document element of the created document, or null on failure.</param>
    /// <returns>True on success, false if any exception occurred.</returns>
    public static bool TrySerializeToXmlElement<T>(T obj, out XmlElement xmlElement)
    {
        try
        {
            XmlSerializer serializer = new XmlSerializer(typeof(T));
            XmlDocument doc = new XmlDocument();

            using (XmlWriter writer = doc.CreateNavigator().AppendChild())
            {
                serializer.Serialize(writer, obj);
            }

            xmlElement = doc.DocumentElement;
            return true;
        }
        catch
        {
            xmlElement = null;
            return false;
        }
    }

    /// <summary>
    /// Tries to serialize an object with <see cref="XmlSerializer"/> into an indented XML string (two spaces).
    /// </summary>
    /// <param name="obj">The object to serialize.</param>
    /// <param name="xmlString">The resulting XML, or null on failure.</param>
    /// <param name="omitXmlDeclaration">If true, the XML declaration is omitted.</param>
    /// <returns>True on success, false if any exception occurred.</returns>
    public static bool TrySerializeToXmlString<T>(T obj, out string xmlString, bool omitXmlDeclaration = false)
    {
        try
        {
            XmlSerializer serializer = new XmlSerializer(typeof(T));

            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                NewLineOnAttributes = false,
                OmitXmlDeclaration = omitXmlDeclaration
            };

            using (var stringWriter = new StringWriter())
            {
                using (var xmlWriter = XmlWriter.Create(stringWriter, settings))
                {
                    serializer.Serialize(xmlWriter, obj);
                }

                xmlString = stringWriter.ToString();
            }

            return true;
        }
        catch
        {
            xmlString = null;
            return false;
        }
    }

    /// <summary>
    /// Tries to create an XML schema for a type as <see cref="XmlSerializer"/> would serialize it.
    /// Complex types with an <see cref="XmlTextAttribute"/> member are patched to simple content
    /// including their <see cref="XmlAttributeAttribute"/> members.
    /// </summary>
    /// <param name="rootType">The root type of the schema.</param>
    /// <param name="schema">The primary exported schema, or null on failure.</param>
    /// <param name="xsd">The schema as XSD text, or null on failure.</param>
    /// <returns>True on success, false if no schema was exported or any exception occurred.</returns>
    public static bool TryCreateXmlSchema(Type rootType, out XmlSchema schema, out string xsd)
    {
        schema = null;
        xsd = null;
        try
        {
            XmlSchemas xmlSchemas = new XmlSchemas();
            XmlSchemaExporter exporter = new XmlSchemaExporter(xmlSchemas);
            XmlReflectionImporter importer = new XmlReflectionImporter();
            XmlTypeMapping mapping = importer.ImportTypeMapping(rootType);

            exporter.ExportTypeMapping(mapping);

            // Assume we want only the first (and primary) schema, which contains nested types
            schema = xmlSchemas.Count > 0 ? xmlSchemas[0] : null;
            if (schema == null) return false;

            // Collect all CLR types in object graph (props + fields)
            var allTypes = new HashSet<Type>();
            void Collect(Type t)
            {
                if (t != null) t = Nullable.GetUnderlyingType(t) ?? t;
                if (t == null || t == typeof(string) || t.IsPrimitive)
                    return;
                if (!allTypes.Add(t))
                    return;

                // PROPERTIES
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                   .Where(p => p.GetCustomAttribute<XmlIgnoreAttribute>() == null))
                {
                    var pt = p.PropertyType;

                    // Also scan XmlArrayItem attributes for concrete types
                    foreach (var arrayItem in p.GetCustomAttributes<XmlArrayItemAttribute>())
                        if (arrayItem.Type != null)
                            Collect(arrayItem.Type);

                    if (pt.IsArray) pt = pt.GetElementType();
                    else if (pt.IsGenericType &&
                             pt.GetInterfaces().Any(i =>
                                 i.IsGenericType &&
                                 i.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
                        pt = pt.GetGenericArguments()[0];

                    Collect(pt);
                }

                // FIELDS
                foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance)
                                   .Where(f => f.GetCustomAttribute<XmlIgnoreAttribute>() == null))
                {
                    var ft = f.FieldType;

                    // Also scan XmlArrayItem attributes for concrete types
                    foreach (var arrayItem in f.GetCustomAttributes<XmlArrayItemAttribute>())
                        if (arrayItem.Type != null)
                            Collect(arrayItem.Type);

                    if (ft.IsArray) ft = ft.GetElementType();
                    else if (ft.IsGenericType &&
                             ft.GetInterfaces().Any(i =>
                                 i.IsGenericType &&
                                 i.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
                        ft = ft.GetGenericArguments()[0];

                    Collect(ft);
                }
            }
            Collect(rootType);

            // map XML typeName -> CLR type; ambiguous names (e.g. equally named types of different namespaces) are not patched
            var nameMap = new Dictionary<string, Type>();
            var ambiguousNames = new HashSet<string>();
            foreach (var t in allTypes)
            {
                var xt = t.GetCustomAttribute<XmlTypeAttribute>();
                string name = !string.IsNullOrEmpty(xt?.TypeName) ? xt.TypeName : t.Name;
                if (nameMap.ContainsKey(name)) ambiguousNames.Add(name);
                else nameMap[name] = t;
            }
            foreach (var name in ambiguousNames) nameMap.Remove(name);

            // Patch each complexType for [XmlText] or [XmlAttribute] on props + fields
            foreach (XmlSchemaComplexType ct in schema.Items.OfType<XmlSchemaComplexType>())
            {
                if (string.IsNullOrEmpty(ct.Name))
                    continue;
                if (!nameMap.TryGetValue(ct.Name, out var clrType))
                    continue;

                // find XmlText on property or field
                var textMember = clrType
                  .GetMembers(BindingFlags.Public | BindingFlags.Instance)
                  .FirstOrDefault(m => m.GetCustomAttribute<XmlTextAttribute>() != null);
                if (textMember == null)
                    continue;

                // build simpleContent/extension(base=xs:string)
                var simple = new XmlSchemaSimpleContent();
                var ext = new XmlSchemaSimpleContentExtension
                {
                    BaseTypeName = new XmlQualifiedName("string", XmlSchema.Namespace)
                };

                // carry over any XmlAttribute on props or fields
                var attributeMembers = clrType
                    .GetMembers(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.GetCustomAttribute<XmlAttributeAttribute>() != null);

                foreach (var member in attributeMembers)
                {
                    var xa = member.GetCustomAttribute<XmlAttributeAttribute>();
                    Type memberType = (member is PropertyInfo pi)
                        ? pi.PropertyType
                        : ((FieldInfo)member).FieldType;

                    var schemaAttr = new XmlSchemaAttribute
                    {
                        Name = xa.AttributeName.EmptyOrNull() ? member.Name : xa.AttributeName,
                        SchemaTypeName = GetXsdTypeName(memberType)
                    };
                    ext.Attributes.Add(schemaAttr);
                }

                simple.Content = ext;
                ct.ContentModel = simple;
                ct.Particle = null;  // drop previous sequence
            }



            using (StringWriter stringWriter = new StringWriter())
            using (XmlTextWriter xmlWriter = new XmlTextWriter(stringWriter))
            {
                schema?.Write(xmlWriter);
                xsd = stringWriter.ToString();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Map CLR types to the corresponding XSD built‑in simple type QName.
    /// Extend this dictionary as you need more mappings.
    /// </summary>
    private static XmlQualifiedName GetXsdTypeName(Type clrType)
    {
        var ns = XmlSchema.Namespace;  // "http://www.w3.org/2001/XMLSchema"
        clrType = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (clrType == typeof(string)) return new XmlQualifiedName("string", ns);
        if (clrType == typeof(int)) return new XmlQualifiedName("int", ns);
        if (clrType == typeof(bool)) return new XmlQualifiedName("boolean", ns);
        if (clrType == typeof(decimal)) return new XmlQualifiedName("decimal", ns);
        if (clrType == typeof(double)) return new XmlQualifiedName("double", ns);
        if (clrType == typeof(float)) return new XmlQualifiedName("float", ns);
        if (clrType == typeof(long)) return new XmlQualifiedName("long", ns);
        if (clrType == typeof(short)) return new XmlQualifiedName("short", ns);
        if (clrType == typeof(sbyte)) return new XmlQualifiedName("byte", ns);
        if (clrType == typeof(byte)) return new XmlQualifiedName("unsignedByte", ns);
        if (clrType == typeof(ushort)) return new XmlQualifiedName("unsignedShort", ns);
        if (clrType == typeof(uint)) return new XmlQualifiedName("unsignedInt", ns);
        if (clrType == typeof(ulong)) return new XmlQualifiedName("unsignedLong", ns);
        if (clrType == typeof(DateTime)) return new XmlQualifiedName("dateTime", ns);

        // fallback
        return new XmlQualifiedName("string", ns);
    }

    /// <summary>
    /// Validates an XML string against a schema.
    /// </summary>
    /// <param name="xmlString">The XML text to validate.</param>
    /// <param name="schema">The schema to validate against.</param>
    /// <param name="errors">The validation and parsing error messages; empty if valid.</param>
    /// <returns>True if the XML is valid, otherwise false.</returns>
    /// <remarks>
    /// <see cref="XmlException"/>s while parsing are reported as errors; other exceptions (e.g. from adding the schema) are not caught.
    /// </remarks>
    public static bool ValidateXml(this string xmlString, XmlSchema schema, out string[] errors)
    {
        List<string> errorList = new List<string>();

        XmlReaderSettings settings = new XmlReaderSettings();
        settings.Schemas.Add(schema);
        settings.ValidationType = ValidationType.Schema;
        settings.ValidationEventHandler += (sender, e) =>
        {
            errorList.Add(e.Message);
        };

        using (StringReader stringReader = new StringReader(xmlString))
        using (XmlReader reader = XmlReader.Create(stringReader, settings))
        {
            try
            {
                // Read the XML document and trigger validation
                while (reader.Read()) { }
            }
            catch (XmlException ex)
            {
                errorList.Add($"XML Parsing error: {ex.Message}");
            }
        }

        if (errorList.Count > 0)
        {
            errors = errorList.ToArray();
            return false;
        }
        else
        {
            errors = Array.Empty<string>();
            return true;
        }
    }

}

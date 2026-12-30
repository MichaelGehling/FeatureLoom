# FeatureLoom.Serialization

Converts objects to and from JSON, compact binary records, Base64 streams and XML.

Status: **Stable** (JSON, Base64 streams, `XmlHelper`), **Preview** (`SelectiveSerializer`). The unfinished encoder abstraction (`IDeserializer`, `IEncoder`, `EncoderRegistry`, `EncodedMessage`) is under review and may be removed ([plan](../../plans/core-improvement/01-bugs.md), C12).

## Contents

- [Quick Start](#quick-start)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [JSON](#json)
- [SelectiveSerializer](#selectiveserializer)
- [Base64 Streams](#base64-streams)
- [XmlHelper](#xmlhelper)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Serialization/SerializationGuideTests.cs`.

## Quick Start

```csharp
var serializer = new JsonSerializer();
var deserializer = new JsonDeserializer();

string json = serializer.Serialize(order);
if (deserializer.TryDeserialize(json, out Order copy)) { /* ... */ }
```

## Benefits and Comparison

- **Part of one library**: the same serializers are used by the LogStorage codecs and `TryConvertTo`, so no second serialization library is needed.
- **JSON without annotations**: full object state (including private fields) round-trips by default, every type can be configured from outside, polymorphism works without registering subtypes.
- **Measured JSON performance**: ~1.7× faster than System.Text.Json with about half the allocations on a mixed complex object ([benchmarks](docs/08-performance.md#benchmark-results)).
- **Compact binary records** with `SelectiveSerializer<T>`: members declared in code with stable numbers, no schema files or attributes.
- **Streaming Base64** for data that should not be held in memory as one string.

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| System.Text.Json, Newtonsoft.Json | Standard JSON serializers of .NET; STJ supports source generation, trimming and Native AOT and is the ASP.NET Core default. | See the [feature matrix](docs/feature-matrix.md) and the migration guides. FeatureLoom compiles handlers at runtime and is not trimming-safe. |
| protobuf-net, MessagePack | Cross-language binary formats with schemas or attributes and versioning. | `SelectiveSerializer` is .NET-only and its format has no version, but needs no attributes or schema files. |
| `Convert.ToBase64String` / `FromBase64String` | Converting data in memory. | The Base64 streams encode and decode incrementally. |
| `XmlSerializer` | XML serialization. | `XmlHelper` builds on it and adds `Try*` methods, XPath access and XSD generation/validation. |

## Feature Catalog

| Type | Purpose | Section |
|---|---|---|
| `JsonSerializer`, `JsonDeserializer`, `JsonHelper` | Fast, configurable JSON incl. polymorphism, references, streams and JSON Lines | [JSON](#json) |
| `SelectiveSerializer<T>` | Compact binary form of explicitly declared members | [SelectiveSerializer](#selectiveserializer) |
| `Base64EncodingStream`, `Base64DecodingStream` | Streaming Base64 encoding and decoding | [Base64 Streams](#base64-streams) |
| `XmlHelper` | `Try*` wrappers around `XmlSerializer`, XPath and XML schema validation | [XmlHelper](#xmlhelper) |

## JSON

The JSON serializer has its own manual: [docs/README.md](docs/README.md). It covers settings, type configuration, custom writers and readers, polymorphism, references, performance, continuous deserialization and the migration from System.Text.Json and Newtonsoft.Json.

## SelectiveSerializer

Stores only the declared members, each with a stable number, in a compact binary form. Optimized for small output, then for speed. Used as compact payload codec by LogStorage.

```csharp
var serializer = new SelectiveSerializer<Sample>(() => new Sample())
	.Member(1, s => s.SensorId, (s, v) => s.SensorId = v)
	.Member(2, s => s.Value, (s, v) => s.Value = v);

byte[] data = serializer.Serialize(new Sample { SensorId = 7, Value = 1.5, Comment = "not stored" });
serializer.TryDeserialize(data, out Sample copy); // copy.Comment == null
```

- Lossy by design: undeclared members keep the value the factory gives them.
- Primitive, date/time, `Guid`, `string`, `byte[]` and nullable members are stored compactly; all other member types as JSON.
- Removed members must stay reserved via `Removed<V>(number)`; never reuse a number for a different meaning.
- The byte format is persisted by LogStorage and has no version: never change the type of an existing member number.

## Base64 Streams

`Base64EncodingStream` encodes everything written to it into an underlying stream; `Base64DecodingStream` decodes Base64 text read from an underlying stream.

```csharp
var target = new MemoryStream();
using (var encoder = new Base64EncodingStream(target, propagateDispose: false))
{
	encoder.Write(payload, 0, payload.Length);
	encoder.FlushFinalBlock();
}

using var decoder = new Base64DecodingStream(new MemoryStream(base64Bytes));
decoder.CopyTo(decoded);
```

- `Flush` writes only complete quartets; the final, padded quartet is written by `FlushFinalBlock` or on dispose.
- The decoder ignores whitespace and accepts unpadded input; other invalid characters throw a `FormatException`. Decoding stops after the first padded quartet.

## XmlHelper

Convenience wrappers around `XmlSerializer` and `XmlDocument` that return `false` instead of throwing. Stable and used in production; it is a thin layer over the BCL and is extended on demand (no dedicated FeatureLoom XML serializer is planned).

```csharp
XmlHelper.TrySerializeToXmlString(new Config { Name = "srv", Port = 8080 }, out string xml);
XmlHelper.TryDeserializeXml(xml, out Config copy);
XmlHelper.TryExtractXmlNode(xml, "/Config/Port", out string portNode);
```

Further members: `ToXmlElement`, `TryDeserializeXmlElement`, `TrySerializeToXmlElement`, `TryGetAttribute`, `TryGetElement(s)`, `TryCreateXmlSchema`, `ValidateXml`.

## Thread Safety and Allocations

- JSON: instances can be shared; calls on one instance are serialized by a lock. Use one instance per thread or a small pool for parallel throughput ([details](docs/08-performance.md#thread-safety)).
- `SelectiveSerializer<T>`: declare all members before the first use; afterwards the instance is thread-safe.
- Base64 streams and `XmlHelper` calls are independent per instance/call; stream instances are not thread-safe.

## Target Framework Notes

- The API is the same on all target frameworks. .NET 8+ builds use faster number and text paths internally.
- `IDeserializer` has its span overloads only on netstandard2.1 / .NET 8+.

## Pitfalls and Limits

- Base64: without `FlushFinalBlock` or dispose, the last 1–3 bytes are missing in the output.
- `XmlHelper` swallows all exceptions; a `false` result carries no error details.
- `SelectiveSerializer` supports at most 62 members (`MaxMemberCount`).

## Related Namespaces

- [LogStorage](../LogStorage/README.md): JSON and `SelectiveSerializer` are its payload codecs.
- [Helpers](../Helpers/README.md): `Utf8Converter`, `SlicedBuffer<T>` and pools used by the serializers.
- [Extensions](../Extensions/): `TryConvertTo` falls back to JSON when converting strings to complex types.

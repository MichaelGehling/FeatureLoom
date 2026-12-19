using System;
using System.IO;
using System.Threading;
using FeatureLoom.Collections;
using FeatureLoom.Serialization;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Default payload codec using FeatureLoom's <see cref="JsonSerializer"/>/<see cref="JsonDeserializer"/> (compact UTF-8 JSON).
/// Thread-safe; encode and decode use separate instances so they do not block each other.
/// </summary>
/// <remarks>
/// Serializer and deserializer are created on first use: readers never encode and writers never decode, and both hold sizeable
/// buffers. The settings are therefore compiled on first use as well and must not be modified after passing them in.
/// </remarks>
public sealed class JsonLogEntryCodec<T> : ILogEntryCodec<T>
{
    private readonly JsonSerializer.Settings serializerSettings;
    private readonly JsonDeserializer.Settings deserializerSettings;
    private JsonSerializer serializer;
    private JsonDeserializer deserializer;
    // Guards serializer creation; the serializer itself is thread-safe.
    private MicroValueLock encodeInitLock;
    // Setting the data source and deserializing must happen atomically; also guards deserializer creation.
    private MicroValueLock decodeLock;

    /// <summary>Creates a codec with optional custom settings (defaults: compact output, non-strict parsing).</summary>
    public JsonLogEntryCodec(JsonSerializer.Settings serializerSettings = null, JsonDeserializer.Settings deserializerSettings = null)
    {
        this.serializerSettings = serializerSettings;
        this.deserializerSettings = deserializerSettings;
    }

    /// <inheritdoc/>
    public void Encode(T payload, Stream target) => (Volatile.Read(ref serializer) ?? CreateSerializer()).Serialize(target, payload);

    private JsonSerializer CreateSerializer()
    {
        encodeInitLock.Enter();
        try
        {
            // Published only after construction, so lock-free readers never see a partially initialized instance.
            if (serializer == null) Volatile.Write(ref serializer, new JsonSerializer(serializerSettings));
            return serializer;
        }
        finally
        {
            encodeInitLock.Exit();
        }
    }

    /// <inheritdoc/>
    public bool TryDecode(ByteSegment data, out T payload)
    {
        decodeLock.Enter();
        try
        {
            deserializer ??= new JsonDeserializer(deserializerSettings);
            deserializer.SetDataSource(data);
            return deserializer.TryDeserialize(out payload);
        }
        finally
        {
            decodeLock.Exit();
        }
    }
}

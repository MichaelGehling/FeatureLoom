using System;
using System.IO;
using FeatureLoom.Collections;
using FeatureLoom.Serialization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Payload codec that stores only the members declared in a <see cref="SelectiveSerializer{T}"/>, in a compact binary form.
/// The payload is smaller than with <see cref="JsonLogEntryCodec{T}"/>, but isn't readable as text, and undeclared members aren't restored.
/// </summary>
/// <remarks>
/// The size advantage applies to uncompressed segments. Segment compression removes most of the redundancy of JSON itself,
/// so in compressed segments the difference is small and can even be reversed; measure with your own data if that matters.
/// See <see cref="SelectiveSerializer{T}"/> for the rules on changing the declared members of an existing log.
/// </remarks>
public sealed class SelectiveLogEntryCodec<T> : ILogEntryCodec<T>
{
    private readonly SelectiveSerializer<T> serializer;

    /// <summary>Creates a codec for the members declared in <paramref name="serializer"/>.</summary>
    public SelectiveLogEntryCodec(SelectiveSerializer<T> serializer) => this.serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));

    /// <inheritdoc/>
    public void Encode(T payload, Stream target) => serializer.Serialize(target, payload);

    /// <inheritdoc/>
    public bool TryDecode(ByteSegment data, out T payload) => serializer.TryDeserialize(data, out payload);
}

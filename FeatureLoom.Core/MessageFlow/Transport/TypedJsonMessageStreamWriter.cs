using FeatureLoom.Extensions;
using FeatureLoom.Serialization;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Writes messages of any type as JSON with type information, so <see cref="TypedJsonMessageStreamReader"/> can restore them.
/// </summary>
public sealed class TypedJsonMessageStreamWriter : ISpecificMessageStreamWriter
{
    internal static readonly byte[] typeInfo = "TypedJSON".ToByteArray();

    private readonly JsonSerializer serializer;

    /// <summary>
    /// Creates a writer with the settings of <see cref="CreateDefaultSettings"/>.
    /// </summary>
    public TypedJsonMessageStreamWriter() : this(new JsonSerializer(CreateDefaultSettings()))
    {
    }

    /// <summary>
    /// Creates a writer with an own serializer.
    /// </summary>
    /// <param name="serializer">The serializer. It must write type information for values whose type deviates from the declared one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="serializer"/> is null.</exception>
    public TypedJsonMessageStreamWriter(JsonSerializer serializer)
    {
        this.serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
    }

    /// <summary>
    /// Creates the settings that are used by default: compact JSON, enums as text.
    /// </summary>
    /// <returns>New settings that can be modified.</returns>
    public static JsonSerializer.Settings CreateDefaultSettings() => new JsonSerializer.Settings() { enumAsString = true };

    /// <inheritdoc/>
    public bool CanWrite<T>(T message, out byte[] typeInfo)
    {
        typeInfo = TypedJsonMessageStreamWriter.typeInfo;
        return true;
    }

    /// <inheritdoc/>
    public Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken)
    {
        // The cast forces the serializer to add the type information.
        serializer.Serialize(stream, (object)message);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Does nothing, because no resources are held.
    /// </summary>
    public void Dispose()
    {
    }
}

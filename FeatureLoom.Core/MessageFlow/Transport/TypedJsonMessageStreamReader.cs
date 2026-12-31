using FeatureLoom.Extensions;
using FeatureLoom.Serialization;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Reads messages that <see cref="TypedJsonMessageStreamWriter"/> has written as JSON with type information.
/// </summary>
/// <remarks>
/// The remote side names the type of the message, so the types must be restricted: By default, only basic types, common collections and
/// the message types of FeatureLoom can be created (see <see cref="CreateDefaultSettings"/>).
/// </remarks>
public sealed class TypedJsonMessageStreamReader : ISpecificMessageStreamReader
{
    private readonly JsonDeserializer deserializer;

    /// <summary>
    /// Creates a reader that only accepts the types of <see cref="CreateDefaultSettings"/>.
    /// </summary>
    public TypedJsonMessageStreamReader() : this(new JsonDeserializer(CreateDefaultSettings()))
    {
    }

    /// <summary>
    /// Creates a reader with an own deserializer.
    /// </summary>
    /// <param name="deserializer">
    /// The deserializer. It must consider proposed types and should restrict them. Start with <see cref="CreateDefaultSettings"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="deserializer"/> is null.</exception>
    public TypedJsonMessageStreamReader(JsonDeserializer deserializer)
    {
        this.deserializer = deserializer ?? throw new ArgumentNullException(nameof(deserializer));
    }

    /// <summary>
    /// Creates settings that reject every message with a type that isn't explicitly allowed.
    /// </summary>
    /// <remarks>
    /// Allowed are primitive types, enums, strings, common value types such as <see cref="DateTime"/> and <see cref="Guid"/>,
    /// lists, sets, dictionaries, arrays and value tuples of allowed types, and the request, response, RPC and
    /// <see cref="DistributedDataUpdate"/> messages of FeatureLoom.
    /// Further types are added with <see cref="JsonDeserializer.Settings.AddAllowedType{T}"/> or
    /// <see cref="JsonDeserializer.Settings.AddAllowedNamespacePrefix"/>.
    /// </remarks>
    /// <returns>New settings that can be modified.</returns>
    public static JsonDeserializer.Settings CreateDefaultSettings()
    {
        var settings = new JsonDeserializer.Settings()
        {
            proposedTypeMode = JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable,
            referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault,
            typeWhitelistMode = JsonDeserializer.Settings.TypeWhitelistMode.ForProposedTypesOnly,
            rejectDisallowedProposedTypes = true,
            // The connection logs the failure together with the information that the message is skipped.
            rethrowExceptions = true,
            logCatchedExceptions = false,
        };

        foreach (var type in new[]
        {
            typeof(object),
            typeof(List<>), typeof(HashSet<>), typeof(Dictionary<,>), typeof(KeyValuePair<,>),
            typeof(ValueTuple), typeof(ValueTuple<>), typeof(ValueTuple<,>), typeof(ValueTuple<,,>), typeof(ValueTuple<,,,>),
            typeof(ValueTuple<,,,,>), typeof(ValueTuple<,,,,,>), typeof(ValueTuple<,,,,,,>), typeof(ValueTuple<,,,,,,,>),
            typeof(RequestMessage<>), typeof(ResponseMessage<>),
            typeof(RpcRequest<,>), typeof(RpcResponse<>), typeof(RpcErrorResponse),
            typeof(DistributedDataUpdate),
        }) settings.AddAllowedType(type);

        return settings;
    }

    /// <inheritdoc/>
    public bool CanRead(byte[] typeInfoBuffer, int typeInfoStartIndex, int typeInfoLength)
    {
        byte[] typeInfo = TypedJsonMessageStreamWriter.typeInfo;
        return typeInfoLength == typeInfo.Length && typeInfoBuffer.CompareTo(typeInfo, typeInfoStartIndex, 0, typeInfoLength);
    }

    /// <inheritdoc/>
    public Task<object> ReadMessage(Stream stream, int messageLength, CancellationToken cancellationToken)
    {
        if (!deserializer.TryDeserialize(stream, out object message)) throw new MessageFormatException("The JSON message can't be deserialized.");
        return Task.FromResult(message);
    }

    /// <summary>
    /// Does nothing, because no resources are held.
    /// </summary>
    public void Dispose()
    {
    }
}

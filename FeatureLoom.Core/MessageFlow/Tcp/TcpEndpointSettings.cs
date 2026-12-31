using FeatureLoom.MessageFlow.Transport;
using FeatureLoom.Serialization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Common settings of <see cref="TcpServerEndpoint"/> and <see cref="TcpClientEndpoint"/>. Don't change them after the endpoint was created.
/// </summary>
public abstract class TcpEndpointSettings
{
    private readonly HashSet<Type> allowedMessageTypes = new HashSet<Type>();
    private readonly HashSet<string> allowedMessageNamespaces = new HashSet<string>();

    internal TcpEndpointSettings()
    {
    }

    /// <summary>
    /// The name or IP address of the server. A server listens on this address; <c>0.0.0.0</c> means all IPv4 addresses and <c>::</c> all
    /// IPv4 and IPv6 addresses of the machine. The default <c>localhost</c> only allows connections from the same machine.
    /// </summary>
    public string hostAddress = "localhost";

    /// <summary>The TCP port. A server uses any free port if it is 0 (see <see cref="TcpServerEndpoint.LocalEndPoint"/>).</summary>
    public int port = 3210;

    /// <summary>If false, <see cref="hostAddress"/> must be an IP address.</summary>
    public bool resolveByDns = true;

    /// <summary>
    /// If true, received messages are marked with the handle of their connection, and a message with the handle of another connection isn't
    /// sent. This way, an answer that carries the handle of the request only reaches the client that has sent the request.
    /// Disable it for an endpoint that forwards messages which were received by another TCP endpoint.
    /// </summary>
    /// <remarks>See <see cref="TcpConnection.TryGetConnectionHandleFromMessage"/> and <see cref="TcpConnection.AssignConnectionHandleToMessage"/>.</remarks>
    public bool useConnectionMetaDataForMessages = true;

    /// <summary>
    /// The maximum length of a serialized message in bytes. Longer messages aren't sent, and a remote side that sends one is disconnected.
    /// </summary>
    public int maxMessageLength = 64 * 1024 * 1024;

    /// <summary>The connection is closed if the TLS handshake takes longer.</summary>
    public TimeSpan tlsHandshakeTimeout = 10.Seconds();

    /// <summary>
    /// The connection is closed if sending a single message takes longer, because the remote side doesn't read or is unreachable.
    /// Values that aren't positive disable the timeout.
    /// </summary>
    public TimeSpan writeTimeout = 30.Seconds();

    /// <summary>
    /// The maximum number of messages that wait to be sent by a single connection. If the remote side reads so slowly that more messages
    /// accumulate, the connection is closed. Reduce it if the messages are large, because they stay in memory while they wait.
    /// </summary>
    public int maxQueuedMessages = 1_000_000;

    /// <summary>
    /// If true, the remote side can let this process create objects of every type that isn't explicitly forbidden by the deserializer.
    /// Only use it if every possible communication partner is trusted. Otherwise, use <see cref="AllowMessageType{T}"/>.
    /// </summary>
    public bool allowAllMessageTypes = false;

    /// <summary>Optional changes of the deserializer settings. It is called last, so it can overrule the other settings.</summary>
    public Action<JsonDeserializer.Settings> configureDeserializer = null;

    /// <summary>Optional changes of the serializer settings.</summary>
    public Action<JsonSerializer.Settings> configureSerializer = null;

    /// <summary>
    /// Allows to receive messages that are of this type or contain it.
    /// </summary>
    /// <remarks>
    /// Basic types, common collections and the messages of FeatureLoom are always allowed
    /// (see <see cref="TypedJsonMessageStreamReader.CreateDefaultSettings"/>). Messages with other types are logged and skipped.
    /// A member needs no own permission if its declared type is the actual type.
    /// </remarks>
    /// <typeparam name="T">The allowed type.</typeparam>
    public void AllowMessageType<T>() => AllowMessageType(typeof(T));

    /// <summary>
    /// Allows to receive messages that are of this type or contain it, e.g. a generic type definition such as <c>typeof(MyMessage&lt;&gt;)</c>.
    /// The type arguments must be allowed too.
    /// </summary>
    /// <param name="type">The allowed type.</param>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is null.</exception>
    public void AllowMessageType(Type type) => allowedMessageTypes.Add(type ?? throw new ArgumentNullException(nameof(type)));

    /// <summary>
    /// Allows to receive messages with types of all namespaces that start with this text.
    /// </summary>
    /// <param name="namespacePrefix">The start of the namespace, e.g. <c>MyApp.Messages</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="namespacePrefix"/> is null or empty.</exception>
    public void AllowMessageNamespace(string namespacePrefix)
    {
        if (string.IsNullOrWhiteSpace(namespacePrefix)) throw new ArgumentException("The namespace must not be empty.", nameof(namespacePrefix));
        allowedMessageNamespaces.Add(namespacePrefix);
    }

    internal virtual void Validate()
    {
        if (string.IsNullOrWhiteSpace(hostAddress)) throw new ArgumentException("The host address is missing.");
        if (port < 0 || port > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(port), port, "The port is invalid.");
        if (maxMessageLength <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageLength), maxMessageLength, "The message length must be positive.");
        if (maxQueuedMessages <= 0) throw new ArgumentOutOfRangeException(nameof(maxQueuedMessages), maxQueuedMessages, "The number of messages must be positive.");
        CheckTimeout(tlsHandshakeTimeout, nameof(tlsHandshakeTimeout));
        if (writeTimeout > TimeSpan.Zero) CheckTimeout(writeTimeout, nameof(writeTimeout));
    }

    internal static void CheckTimeout(TimeSpan timeout, string name)
    {
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(name, timeout, "The time must be positive and not longer than int.MaxValue milliseconds.");
        }
    }

    internal IGeneralMessageStreamReader CreateReader()
    {
        var deserializerSettings = TypedJsonMessageStreamReader.CreateDefaultSettings();
        foreach (var type in allowedMessageTypes) deserializerSettings.AddAllowedType(type);
        foreach (var prefix in allowedMessageNamespaces) deserializerSettings.AddAllowedNamespacePrefix(prefix);
        if (allowAllMessageTypes) deserializerSettings.typeWhitelistMode = JsonDeserializer.Settings.TypeWhitelistMode.Disabled;
        configureDeserializer?.Invoke(deserializerSettings);

        return new VariantStreamReader(
            new VariantStreamReader.Settings() { maxMessageLength = maxMessageLength },
            new TypedJsonMessageStreamReader(new JsonDeserializer(deserializerSettings)));
    }

    internal IGeneralMessageStreamWriter CreateWriter()
    {
        var serializerSettings = TypedJsonMessageStreamWriter.CreateDefaultSettings();
        configureSerializer?.Invoke(serializerSettings);

        return new VariantStreamWriter(
            new VariantStreamWriter.Settings() { maxMessageLength = maxMessageLength },
            new TypedJsonMessageStreamWriter(new JsonSerializer(serializerSettings)));
    }
}

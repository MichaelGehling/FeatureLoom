# 02 Remote Messaging over TCP

Part of the [MessageFlow manual](../README.md).

`TcpServerEndpoint` and `TcpClientEndpoint` extend a message flow to other processes and machines.
A message that is sent to one side comes out of the other side as an object of the same type.

| Element | Role |
|---|---|
| `TcpServerEndpoint` | Accepts any number of clients. A posted message is sent to all of them. |
| `TcpClientEndpoint` | Connects to one server and reconnects automatically. |
| `TcpConnection` | Identifies the connection a message came from, to answer only that client. |

Both endpoints are flow elements: as a sink they send, as a source they forward what they have received.

## Quick Start

```csharp
public class ChatMessage
{
	public string User { get; set; }
	public string Text { get; set; }
}
```

```csharp
// Server
var serverSettings = new TcpServerEndpoint.Settings { port = 3210 };
serverSettings.AllowMessageType<ChatMessage>();
var server = new TcpServerEndpoint(serverSettings, autoStart: false);
server.ProcessMessage<ChatMessage>(message => Console.WriteLine($"{message.User}: {message.Text}"));
await server.Start();

// Client
var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings { port = 3210 }, autoStart: false);
await client.Start();
client.Post(new ChatMessage { User = "Ada", Text = "Hello" });

// Expected output:
// Ada: Hello
```

- The default `hostAddress` is `localhost`: the server only accepts connections from the same machine.
  Use `0.0.0.0` for all IPv4 addresses or `::` for all IPv4 and IPv6 addresses. See [Security](#security) first.
- The receiving side must allow own message types, see [Message Types](#message-types).
- With `autoStart: true` (default), the constructor starts the endpoint in the background. Messages that are posted before the
  connection exists are dropped, so `await Start()` is the safer choice if messages follow immediately.

## Connection Behavior

| Situation | Behavior |
|---|---|
| Server can't use address, port or certificate | `Start()` returns `false`, the error is logged. |
| Client can't connect | `Start()` returns `false` after the first attempt. The client keeps trying every `connectionRetryTime` until `Stop()`. |
| Connection lost | The client reconnects automatically. |
| Message posted without a connection | Dropped. |
| Remote side reads slowly or not at all | Each connection has its own send queue, so other clients aren't affected. The connection is closed if a single message takes longer than `writeTimeout` or more than `maxQueuedMessages` are waiting. |
| Message can't be serialized, or is longer than `maxMessageLength` | Logged, the message is skipped. |
| Received message with a type that isn't allowed | Logged, the message is skipped. |
| Received data that isn't in the expected format or too long | The connection is closed. |
| `Stop()` | Closes all connections, queued messages are discarded. `Start()` can be called again. |
| `Dispose()` | Like `Stop()`, but final. |

TCP keeps the order of the messages of one connection. There is no acknowledgement: `Post` and `Send` return before the message was
transmitted, and a message can be lost together with the connection. Use [requests or RPC](01-request-response-rpc.md) if the sender
needs a confirmation.

`IsConnected` (client), `CountConnectedClients` (server) and `ConnectionWaitHandle` (both, signaled while connected) show the state.

Messages are serialized after `Post` has returned. Don't modify a message object after posting it.

## Message Types

The sender names the type of a message, so the receiver must restrict the types it is willing to create. Allowed by default are:

- primitive types, enums, strings and common value types such as `DateTime`, `TimeSpan` and `Guid`
- `List<>`, `HashSet<>`, `Dictionary<,>`, `KeyValuePair<,>`, value tuples and arrays of allowed types
- request, response, RPC and `DistributedData` messages of FeatureLoom

Everything else must be allowed in the settings of the **receiving** endpoint:

```csharp
settings.AllowMessageType<ChatMessage>();
settings.AllowMessageType(typeof(Envelope<>));      // the type argument must be allowed too
settings.AllowMessageNamespace("MyApp.Messages");   // also allows namespaces that start with this text
```

- The type must exist on both sides with the same name. Share the message classes in a common library.
- A member needs no own permission as long as its value has the declared type. Derived types must be allowed.
- `allowAllMessageTypes = true` switches the check off. Only use it if every possible communication partner is trusted.
- `configureDeserializer` and `configureSerializer` give access to all other [serializer settings](../../Serialization/docs/02-settings-model.md).

## Answering One Client

The server marks each received message with the handle of its connection. A posted message that carries a handle is only sent to that
client.

```csharp
server.ProcessMessage<string>(question =>
{
	var answer = new ChatMessage { User = "Server", Text = $"You said: {question}" };
	if (TcpConnection.TryGetConnectionHandleFromMessage(question, out ObjectHandle client))
	{
		TcpConnection.AssignConnectionHandleToMessage(answer, client);
	}
	server.Post(answer);
});
```

- A received object keeps its handle: `server.Post(message)` returns it to its sender only. Create a new message to send it to all clients.
- The handle is bound to the object. Empty strings and empty arrays are shared objects and never get one, and a value type loses it when
  it is unboxed, e.g. by a typed handler such as `ProcessMessage<int>`. Use a class if the answer must reach one client.
- `RequestSender` and the `Respond` extension don't transfer the handle: responses are sent to all clients, but only the sender of the
  request accepts them.
- Set `useConnectionMetaDataForMessages = false` for an endpoint that forwards messages of another TCP endpoint. Otherwise, it doesn't
  send them, because they carry the handle of a foreign connection.
- `server.TryCloseConnection(handle)` disconnects a client.

## Remote Procedure Calls

RPC works over TCP without further setup, because the endpoints forward messages in both directions:

```csharp
// Server
var callee = new RpcCallee();
callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
server.ConnectToAndBack(callee);

// Client
var caller = new RpcCaller(TimeSpan.FromSeconds(5));
caller.ConnectToAndBack(client);

Console.WriteLine(await caller.CallAsync<(int, int), int>("Add", (1, 2)));

// Expected output:
// 3
```

Own parameter types must be allowed on the server, own result types on the client.
RPC responses are sent to all connected clients; the others ignore them. Don't return confidential data if clients don't trust each other.

## Encryption with TLS

The server needs a certificate with private key, the client the name in this certificate.

```csharp
var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings
{
	hostAddress = "0.0.0.0",
	serverCertificate = certificate
});

var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings
{
	hostAddress = "messages.example.com",
	serverCertificateName = "messages.example.com"
});
```

- A server with a certificate rejects unencrypted clients, a client with `serverCertificateName` rejects unencrypted servers.
- `serverCertificateProvider` is an alternative to `serverCertificate`. It is called at every start, so a restart picks up a renewed certificate:
  `serverCertificateProvider = () => LoadCertificateAsync("messages")`.
- If the certificate is missing, can't be loaded or has no private key, the server doesn't start. It never falls back to plain text.
- For a self-signed certificate, compare the fingerprint in `serverCertificateValidation`:

```csharp
serverCertificateValidation = (sender, received, chain, errors) => received?.GetCertHashString() == expectedThumbprint
```

- `ignoreFailedServerAuthentication = true` accepts every certificate. The connection is encrypted, but anybody can pretend to be the
  server. Only use it for tests.

## Custom Formats

By default, messages are sent as JSON. Writers and readers for other formats can be added; the first writer that supports a message is used.
This writer sends byte arrays as they are:

```csharp
public sealed class RawBytesWriter : ISpecificMessageStreamWriter
{
	public bool CanWrite<T>(T message, out byte[] typeInfo)
	{
		typeInfo = null;   // no type info: the remote side receives the content as a byte array
		return message is byte[];
	}

	public Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken)
	{
		byte[] bytes = (byte[])(object)message;
		return stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken);
	}

	public void Dispose() { }
}
```

```csharp
var client = new TcpClientEndpoint(settings,
	createStreamWriter: () => new VariantStreamWriter(null, new RawBytesWriter(), new TypedJsonMessageStreamWriter()));
```

- A format with type info also needs an `ISpecificMessageStreamReader` on the remote side, passed via `createStreamReader`.
- An own reader or writer replaces the one built from the settings: `maxMessageLength`, `AllowMessageType`, `configureSerializer` and the
  like don't apply to it. Start with `TypedJsonMessageStreamReader.CreateDefaultSettings()` to keep the type restrictions.
- The interfaces are in the namespace `FeatureLoom.MessageFlow.Transport`.

Each message is sent as: byte `0xFE`, format version (1 byte), length of the type info (1 byte), type info, length of the content
(4 bytes, little endian), content.

## Security

- **Without TLS**, everybody in the network can read and change the messages.
- **Clients aren't authenticated**, not even with TLS. Everybody who reaches the port can send messages and call registered RPC methods.
  Restrict the access by address, firewall or VPN, or check credentials in the messages.
- Allow only the required message types, and validate their content like any other external input.
- There is no protection against flooding: the number of connections isn't limited, a connected client can send as fast as the receivers
  process the messages, and endless new combinations of allowed generic types slowly use up memory. Send queues are limited by the number
  of messages, not by their size. Reduce `maxMessageLength` and `maxQueuedMessages` to what the application needs.
- Don't expose the endpoints to the internet. They are made for networks whose participants are known.

## See Also

- [MessageFlow manual](../README.md)
- [01 Request/Response and RPC](01-request-response-rpc.md)
- [Type safety of the deserializer](../../Serialization/docs/06-polymorphism.md#type-safety)

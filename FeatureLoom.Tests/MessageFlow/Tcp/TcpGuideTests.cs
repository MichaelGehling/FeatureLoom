using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow.Transport;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static FeatureLoom.MessageFlow.TcpTestTools;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Compiles and runs the snippets of FeatureLoom.Core/MessageFlow/docs/02-tcp.md.
/// Differences: any free port is used, and <c>Console.WriteLine</c> is replaced by collecting the lines.
/// </summary>
public class TcpGuideTests
{
    public class ChatMessage
    {
        public string User { get; set; }
        public string Text { get; set; }
    }

    public class LongChatMessage : ChatMessage
    {
    }

    public class Envelope<T>
    {
        public T content;
        public ChatMessage chatMessage;
    }

    [Fact]
    public async Task QuickStart()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new QueueReceiver<string>();

        var serverSettings = new TcpServerEndpoint.Settings { port = 0 };
        serverSettings.AllowMessageType<ChatMessage>();
        using var server = new TcpServerEndpoint(serverSettings, autoStart: false);
        server.ProcessMessage<ChatMessage>(message => output.Post($"{message.User}: {message.Text}"));
        await server.Start();

        using var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings { port = server.LocalEndPoint.Port }, autoStart: false);
        await client.Start();
        client.Post(new ChatMessage { User = "Ada", Text = "Hello" });

        Assert.Equal("Ada: Hello", await output.Receive());
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task MessageTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new TcpServerEndpoint.Settings();
        settings.AllowMessageType(typeof(Envelope<>));
        using var server = await StartServer(settings);
        using var client = await ConnectClient(server);
        var received = new QueueReceiver<object>();
        server.ConnectTo(received);

        // The type argument isn't allowed, neither is the derived type in a member.
        client.Post(new Envelope<ChatMessage>());
        client.Post(new Envelope<int> { chatMessage = new LongChatMessage() });
        // A member with the declared type needs no permission.
        client.Post(new Envelope<int> { content = 42, chatMessage = new ChatMessage { Text = "Hello" } });

        var message = Assert.IsType<Envelope<int>>(await received.Receive());
        Assert.Equal(42, message.content);
        Assert.Equal("Hello", message.chatMessage.Text);
        Assert.Equal(2, testContext.logErrors.Count);
    }

    [Fact]
    public async Task AnsweringOneClient()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        var clientSettings = new TcpClientEndpoint.Settings();
        clientSettings.AllowMessageType<ChatMessage>();
        using var clientA = await ConnectClient(server, clientSettings);
        using var clientB = await ConnectClient(server, clientSettings);
        var receivedByA = new QueueReceiver<object>();
        var receivedByB = new QueueReceiver<object>();
        clientA.ConnectTo(receivedByA);
        clientB.ConnectTo(receivedByB);

        server.ProcessMessage<string>(question =>
        {
            var answer = new ChatMessage { User = "Server", Text = $"You said: {question}" };
            if (TcpConnection.TryGetConnectionHandleFromMessage(question, out ObjectHandle client))
            {
                TcpConnection.AssignConnectionHandleToMessage(answer, client);
            }
            server.Post(answer);
        });

        clientA.Post("Hello");
        Assert.Equal("You said: Hello", Assert.IsType<ChatMessage>(await receivedByA.Receive()).Text);
        server.Post(1);
        Assert.Equal(1, Convert.ToInt32(await receivedByB.Receive()));
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task ResponsesAreSentToAllClients()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var clientA = await ConnectClient(server);
        using var clientB = await ConnectClient(server);
        var receivedByB = new QueueReceiver<object>();
        clientB.ConnectTo(receivedByB);
        server.Respond<string, string>(question => $"You said: {question}");
        var requester = new RequestSender<string, string>(TimeSpan.FromSeconds(10));
        requester.ConnectToAndBack(clientA);

        Assert.Equal("You said: Hello", await requester.SendRequestAsync("Hello"));
        var response = Assert.IsAssignableFrom<IResponseMessage<string>>(await receivedByB.Receive());
        Assert.Equal("You said: Hello", response.Content);
    }

    [Fact]
    public async Task RemoteProcedureCalls()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var client = await ConnectClient(server);

        var callee = new RpcCallee();
        callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
        server.ConnectToAndBack(callee);

        var caller = new RpcCaller(TimeSpan.FromSeconds(5));
        caller.ConnectToAndBack(client);

        Assert.Equal(3, await caller.CallAsync<(int, int), int>("Add", (1, 2)));
    }

    [Fact]
    public async Task EncryptionWithTls()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("messages.example.com");
        string expectedThumbprint = certificate.Thumbprint;
        using var server = await StartServer(new TcpServerEndpoint.Settings { hostAddress = "0.0.0.0", serverCertificate = certificate });

        using var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings
        {
            hostAddress = "127.0.0.1",
            port = server.LocalEndPoint.Port,
            serverCertificateName = "messages.example.com",
            serverCertificateValidation = (sender, received, chain, errors) => received?.GetCertHashString() == expectedThumbprint
        }, autoStart: false);
        Assert.True(await client.Start());

        client.Stop();
        expectedThumbprint = "other";
        Assert.False(await client.Start());
    }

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

    [Fact]
    public async Task CustomFormats()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        var received = new QueueReceiver<object>();
        server.ConnectTo(received);

        var settings = new TcpClientEndpoint.Settings { port = server.LocalEndPoint.Port };
        using var client = new TcpClientEndpoint(settings, autoStart: false,
            createStreamWriter: () => new VariantStreamWriter(null, new RawBytesWriter(), new TypedJsonMessageStreamWriter()));
        Assert.True(await client.Start());

        byte[] bytes = { 1, 2, 3 };
        client.Post(bytes);
        client.Post("text");

        Assert.Equal(bytes, Assert.IsType<byte[]>(await received.Receive()));
        Assert.Equal("text", await received.Receive());
    }
}

using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow.Transport;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static FeatureLoom.MessageFlow.TcpTestTools;

namespace FeatureLoom.MessageFlow;

public class TcpEndpointTests
{
    public class CustomMessage
    {
        public string text;
    }

    public class OtherMessage
    {
        public string text;
    }

    [Fact]
    public async Task ServerCanBeStoppedAndStartedRepeatedly()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = 0 }, autoStart: false);
        server.Stop();
        Assert.Null(server.LocalEndPoint);

        for (int i = 0; i < 3; i++)
        {
            Task<bool> start = server.Start();
            Assert.Same(start, server.Start());
            Assert.True(await start);
            Assert.NotEqual(0, server.LocalEndPoint.Port);

            var received = new QueueReceiver<string>();
            server.ConnectTo(received);
            using var client = await ConnectClient(server);
            Assert.True(await server.ConnectionWaitHandle.WaitAsync(timeout));
            client.Post($"message {i}");
            Assert.Equal($"message {i}", await received.Receive());

            server.Stop();
            server.Stop();
            Assert.Null(server.LocalEndPoint);
            Assert.Equal(0, server.CountConnectedClients);
            Assert.True(server.ConnectionWaitHandle.WouldWait());
            Assert.True(await WaitUntil(() => !client.IsConnected));
            server.DisconnectFrom(received);
        }
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task RestartedServerDoesNotCollideWithItsPredecessor()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int port;
        using (var otherServer = await StartServer()) port = otherServer.LocalEndPoint.Port;
        using var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = port }, autoStart: false);

        for (int i = 0; i < 100; i++)
        {
            // The first start may be stopped at any point.
            _ = server.Start();
            if (i % 2 == 0) await Task.Yield();
            server.Stop();
            Assert.True(await server.Start(), $"Restart {i} failed.");
            Assert.Equal(port, server.LocalEndPoint.Port);
            server.Stop();
        }
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task ServerReportsUnusablePort()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var secondServer = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = server.LocalEndPoint.Port }, autoStart: false);

        Assert.False(await secondServer.Start());
        Assert.Null(secondServer.LocalEndPoint);
        server.Stop();
        Assert.True(await secondServer.Start());
    }

    [Fact]
    public async Task ClientReconnectsAfterInterruptionAndRestart()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        int port = server.LocalEndPoint.Port;
        using var client = await ConnectClient(server, new TcpClientEndpoint.Settings() { connectionRetryTime = TimeSpan.FromMilliseconds(50) });
        using var restartedServer = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = port }, autoStart: false);
        var received = new QueueReceiver<string>();
        restartedServer.ConnectTo(received);

        server.Dispose();
        Assert.True(await WaitUntil(() => !client.IsConnected && client.ConnectionWaitHandle.WouldWait()));

        Assert.True(await restartedServer.Start());
        Assert.True(await WaitUntil(() => client.IsConnected && restartedServer.CountConnectedClients == 1));
        client.Post("again");
        Assert.Equal("again", await received.Receive());

        client.Stop();
        client.Stop();
        Assert.False(client.IsConnected);
        Assert.True(client.ConnectionWaitHandle.WouldWait());
        Assert.True(await WaitUntil(() => restartedServer.CountConnectedClients == 0));
        Assert.True(await client.Start());
        Assert.True(await WaitUntil(() => restartedServer.CountConnectedClients == 1));
    }

    [Fact]
    public async Task ClientReportsFailedFirstAttempt()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int unusedPort;
        using (var server = await StartServer()) unusedPort = server.LocalEndPoint.Port;
        using var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { hostAddress = "127.0.0.1", resolveByDns = false, port = unusedPort }, autoStart: false);
        client.Stop();

        Assert.False(await client.Start());
        Assert.False(client.IsConnected);
        // Is dropped without an error.
        client.Post("lost");
        await client.PostAsync("lost");
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task StopEndsPendingConnecting()
    {
        using var testContext = TestHelper.PrepareTestContext();
        // The TLS handshake is never answered.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings()
            {
                hostAddress = "127.0.0.1",
                port = ((IPEndPoint)listener.LocalEndpoint).Port,
                serverCertificateName = "test",
                tlsHandshakeTimeout = TimeSpan.FromMinutes(1)
            }, autoStart: false);

            Task<bool> start = client.Start();
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            var hello = new byte[10_000];
            Assert.NotEqual(0, await accepted.GetStream().ReadAsync(hello, 0, hello.Length));
            Assert.False(start.IsCompleted);

            client.Stop();

            Assert.False(await start);
            Assert.True(await IsClosedByRemoteSide(accepted));
        }
        finally
        {
            listener.Stop();
        }
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task DisposedEndpointsCantBeStarted()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var server = await StartServer();
        var client = await ConnectClient(server);
        client.Dispose();
        client.Dispose();
        server.Dispose();
        server.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.Start());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.Start());
        client.Post("lost");
        server.Post("lost");
    }

    [Fact]
    public async Task SlowClientDoesNotDelayOthersAndIsDisconnected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer(new TcpServerEndpoint.Settings() { writeTimeout = TimeSpan.FromSeconds(2) });
        using var silentClient = await ConnectRawClient(server);
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1));
        using var client = await ConnectClient(server);
        var received = new QueueReceiver<string>();
        client.ConnectTo(received);

        // Too much for the buffers of the operating system.
        string message = new string('x', 10_000_000);
        for (int i = 0; i < 5; i++) server.Post(message);
        for (int i = 0; i < 5; i++) Assert.Equal(message.Length, (await received.Receive()).Length);

        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1));
        Assert.True(client.IsConnected);
        server.Post("still connected");
        Assert.Equal("still connected", await received.Receive());
    }

    [Fact]
    public async Task ClientWithTooManyWaitingMessagesIsDisconnected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer(new TcpServerEndpoint.Settings() { maxQueuedMessages = 100, writeTimeout = TimeSpan.Zero });
        using var silentClient = await ConnectRawClient(server);
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1));

        // Blocks the connection, because it is too much for the buffers of the operating system.
        server.Post(new string('x', 40_000_000));
        for (int i = 0; i < 90; i++) server.Post(i);
        await Task.Delay(200);
        Assert.Equal(1, server.CountConnectedClients);
        Assert.Empty(testContext.logErrors);

        for (int i = 0; i < 20; i++) server.Post(i);
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 0));
        Assert.Single(testContext.logErrors);
    }

    [Fact]
    public async Task UnreadableMessageKeepsConnection()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var client = await ConnectClient(server);
        var received = new QueueReceiver<object>();
        server.ConnectTo(received);

        client.Post(new CustomMessage() { text = "not allowed" });
        client.Post("allowed");

        Assert.Equal("allowed", await received.Receive());
        Assert.Equal(1, server.CountConnectedClients);
        Assert.Single(testContext.logErrors);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("namespace")]
    [InlineData("all")]
    public async Task ConfiguredMessageTypesAreReceived(string allowed)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var settings = new TcpServerEndpoint.Settings();
        if (allowed == "type") settings.AllowMessageType<CustomMessage>();
        else if (allowed == "namespace") settings.AllowMessageNamespace(typeof(CustomMessage).Namespace);
        else settings.allowAllMessageTypes = true;
        using var server = await StartServer(settings);
        using var client = await ConnectClient(server);
        var received = new QueueReceiver<object>();
        server.ConnectTo(received);

        client.Post(new OtherMessage() { text = "other" });
        client.Post(new CustomMessage() { text = "single" });
        client.Post(new List<CustomMessage>() { new CustomMessage() { text = "list" } });

        if (allowed != "type") Assert.Equal("other", Assert.IsType<OtherMessage>(await received.Receive()).text);
        Assert.Equal("single", Assert.IsType<CustomMessage>(await received.Receive()).text);
        Assert.Equal("list", Assert.IsType<List<CustomMessage>>(await received.Receive()).Single().text);
    }

    [Fact]
    public async Task SerializerSettingsCanBeConfigured()
    {
        using var testContext = TestHelper.PrepareTestContext();
        bool serializerConfigured = false;
        using var server = await StartServer(new TcpServerEndpoint.Settings()
        {
            configureDeserializer = settings => settings.AddAllowedType<CustomMessage>()
        });
        using var client = await ConnectClient(server, new TcpClientEndpoint.Settings() { configureSerializer = _ => serializerConfigured = true });
        var received = new QueueReceiver<CustomMessage>();
        server.ConnectTo(received);

        client.Post(new CustomMessage() { text = "x" });
        Assert.Equal("x", (await received.Receive()).text);
        Assert.True(serializerConfigured);
    }

    [Fact]
    public async Task CorruptedFramingClosesConnection()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var rawClient = await ConnectRawClient(server);
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1));

        byte[] request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n\r\n");
        await rawClient.GetStream().WriteAsync(request, 0, request.Length);

        Assert.True(await IsClosedByRemoteSide(rawClient));
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 0 && server.ConnectionWaitHandle.WouldWait()));
        Assert.Single(testContext.logErrors);
    }

    [Fact]
    public async Task TooLongMessageIsSkippedBySenderAndRejectedByReceiver()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer(new TcpServerEndpoint.Settings() { maxMessageLength = 1000 });
        using var limitedClient = await ConnectClient(server, new TcpClientEndpoint.Settings() { maxMessageLength = 1000 });
        var received = new QueueReceiver<string>();
        server.ConnectTo(received);

        limitedClient.Post(new string('x', 2000));
        limitedClient.Post("short");
        Assert.Equal("short", await received.Receive());
        Assert.True(limitedClient.IsConnected);

        using var unlimitedClient = await ConnectClient(server, new TcpClientEndpoint.Settings() { connectionRetryTime = TimeSpan.FromMinutes(1) });
        unlimitedClient.Post(new string('x', 2000));
        Assert.True(await WaitUntil(() => !unlimitedClient.IsConnected));
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1));
        Assert.Equal(0, received.Count);
    }

    [Fact]
    public async Task MessagesAreSentToAllClientsAndAnswersToTheRequestingOne()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var clientA = await ConnectClient(server);
        using var clientB = await ConnectClient(server);
        var receivedA = new QueueReceiver<string>();
        var receivedB = new QueueReceiver<string>();
        clientA.ConnectTo(receivedA);
        clientB.ConnectTo(receivedB);
        var answerer = new ProcessingEndpoint<string>(new Action<string>(message =>
        {
            string answer = $"answer to {message}";
            if (TcpConnection.TryGetConnectionHandleFromMessage(message, out var handle)) TcpConnection.AssignConnectionHandleToMessage(answer, handle);
            server.Post(answer);
        }));
        server.ConnectTo(answerer);

        clientA.Post("A");
        Assert.Equal("answer to A", await receivedA.Receive());
        clientB.Post("B");
        Assert.Equal("answer to B", await receivedB.Receive());
        server.Post("all");
        Assert.Equal("all", await receivedA.Receive());
        Assert.Equal("all", await receivedB.Receive());
        Assert.Equal(0, receivedA.Count + receivedB.Count);
    }

    [Fact]
    public async Task EmptyMessagesDontGetConnectionHandle()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var client = await ConnectClient(server);
        var received = new QueueReceiver<object>();
        server.ConnectTo(received);

        foreach (object message in new object[] { "", Array.Empty<byte>(), Array.Empty<string>() })
        {
            client.Post(message);
            object receivedMessage = await received.Receive();
            Assert.Equal(message, receivedMessage);
            Assert.False(TcpConnection.TryGetConnectionHandleFromMessage(receivedMessage, out _));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceivedMessageOnlyReachesOtherClientsWithoutMetaData(bool useMetaData)
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer(new TcpServerEndpoint.Settings() { useConnectionMetaDataForMessages = useMetaData });
        using var clientA = await ConnectClient(server);
        using var clientB = await ConnectClient(server);
        var receivedA = new QueueReceiver<string>();
        var receivedB = new QueueReceiver<string>();
        clientA.ConnectTo(receivedA);
        clientB.ConnectTo(receivedB);
        server.ConnectTo(server);

        clientA.Post("from A");
        Assert.Equal("from A", await receivedA.Receive());
        server.DisconnectAll();
        server.Post("end");

        if (!useMetaData) Assert.Equal("from A", await receivedB.Receive());
        Assert.Equal("end", await receivedB.Receive());
    }

    [Fact]
    public async Task SingleConnectionCanBeClosed()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var clientA = await ConnectClient(server, new TcpClientEndpoint.Settings() { connectionRetryTime = TimeSpan.FromMinutes(1) });
        using var clientB = await ConnectClient(server);
        var received = new QueueReceiver<string>();
        server.ConnectTo(received);
        clientA.Post("close me");
        Assert.True(TcpConnection.TryGetConnectionHandleFromMessage(await received.Receive(), out var handle));
        Assert.True(handle.TryGetObject(out TcpConnection connection));
        Assert.True(connection.IsConnected);
        Assert.Equal(handle, connection.GetConnectionHandle());

        Assert.True(server.TryCloseConnection(handle));
        Assert.Equal(1, server.CountConnectedClients);
        Assert.False(connection.IsConnected);
        Assert.False(server.TryCloseConnection(handle));
        Assert.False(server.TryCloseConnection(connection));
        Assert.False(server.TryCloseConnection((TcpConnection)null));

        Assert.True(await WaitUntil(() => !clientA.IsConnected));
        Assert.True(clientB.IsConnected);
        Assert.False(server.ConnectionWaitHandle.WouldWait());
    }

    [Fact]
    public async Task FailingSinkKeepsConnection()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var client = await ConnectClient(server);
        var received = new QueueReceiver<string>();
        var failing = new ProcessingEndpoint<string>(new Action<string>(message => throw new InvalidOperationException("Simulated")));
        server.ConnectTo(failing);
        client.Post("bad");
        Assert.True(await WaitUntil(() => testContext.logErrors.Count > 0));
        server.DisconnectAll();
        server.ConnectTo(received);

        client.Post("good");

        Assert.Equal("good", await received.Receive());
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task RequestsAndRpcWorkOverTcp()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var client = await ConnectClient(server);
        server.Respond<string, int>(text => text.Length);
        var requester = new RequestSender<string, int>(timeout: timeout);
        requester.ConnectToAndBack(client);
        Assert.Equal(4, await requester.SendRequestAsync("four"));
        server.DisconnectAll();

        var callee = new RpcCallee();
        callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
        callee.RegisterMethod<int, int>("Fail", new Func<int, int>(_ => throw new InvalidOperationException("Simulated")));
        server.ConnectToAndBack(callee);

        var caller = new RpcCaller(timeout);
        caller.ConnectToAndBack(client);
        Assert.Equal(3, await caller.CallAsync<(int, int), int>("Add", (1, 2)));
        var exception = await Assert.ThrowsAsync<RpcException>(() => caller.CallAsync<int, int>("Fail", 1));
        Assert.Contains("Simulated", exception.Message);

        var textCaller = new StringRpcCaller(timeout);
        textCaller.ConnectToAndBack(client);
        Assert.Equal("3", await textCaller.CallAsync("Add 1 2"));
    }

    [Fact]
    public async Task CustomReaderAndWriterAreUsedAndDisposed()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var formats = new List<LineFormat>();
        LineFormat Create()
        {
            var format = new LineFormat();
            lock (formats) formats.Add(format);
            return format;
        }
        var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = 0 }, false, Create, Create);
        Assert.True(await server.Start());
        var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = server.LocalEndPoint.Port }, false, Create, Create);
        Assert.True(await client.Start());
        var received = new QueueReceiver<string>();
        server.ConnectTo(received);

        client.Post("Hello");
        Assert.Equal("Hello", await received.Receive());

        client.Dispose();
        server.Dispose();
        Assert.Equal(4, formats.Count);
        Assert.True(await WaitUntil(() => formats.All(format => format.disposed)));
    }

    private sealed class LineFormat : IGeneralMessageStreamReader, IGeneralMessageStreamWriter
    {
        public volatile bool disposed;

        public async Task<object> ReadMessage(Stream stream, CancellationToken cancellationToken)
        {
            var line = new List<byte>();
            var next = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(next, 0, 1, cancellationToken) == 0) throw new EndOfStreamException();
                if (next[0] == '\n') return Encoding.UTF8.GetString(line.ToArray());
                line.Add(next[0]);
            }
        }

        public Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken)
        {
            byte[] line = Encoding.UTF8.GetBytes($"{message}\n");
            return stream.WriteAsync(line, 0, line.Length, cancellationToken);
        }

        public void Dispose() => disposed = true;
    }

    [Fact]
    public async Task FailingFactoryDoesNotStopServer()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int calls = 0;
        using var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = 0 }, false,
            () => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("Simulated") : new LineFormat(), () => new LineFormat());
        Assert.True(await server.Start());

        using var firstClient = await ConnectRawClient(server);
        Assert.True(await IsClosedByRemoteSide(firstClient));
        using var secondClient = await ConnectRawClient(server);
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("localhost", true)]
    public async Task HostAddressCanBeNameOrIpAddress(string hostAddress, bool resolveByDns)
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer(new TcpServerEndpoint.Settings() { hostAddress = hostAddress, resolveByDns = resolveByDns });
        // The client tries all addresses of localhost, so it also finds a server that only listens on one of them.
        using var client = await ConnectClient(server);
        Assert.True(client.IsConnected);
        if (hostAddress != "::") return;

        using var ipv4Client = await ConnectClient(server, new TcpClientEndpoint.Settings() { hostAddress = "127.0.0.1" });
        Assert.Equal(2, server.CountConnectedClients);
    }

    [Fact]
    public async Task HostNameWithoutDnsIsRejected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = 0, resolveByDns = false }, autoStart: false);
        Assert.False(await server.Start());
        using var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { resolveByDns = false }, autoStart: false);
        Assert.False(await client.Start());
    }

    [Fact]
    public void InvalidSettingsAreRejected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        static void Rejects<E>(Action<TcpEndpointSettings> change) where E : ArgumentException
        {
            var serverSettings = new TcpServerEndpoint.Settings();
            var clientSettings = new TcpClientEndpoint.Settings();
            change(serverSettings);
            change(clientSettings);
            Assert.Throws<E>(() => new TcpServerEndpoint(serverSettings, false));
            Assert.Throws<E>(() => new TcpClientEndpoint(clientSettings, false));
        }

        Rejects<ArgumentException>(settings => settings.hostAddress = "");
        Rejects<ArgumentOutOfRangeException>(settings => settings.port = -1);
        Rejects<ArgumentOutOfRangeException>(settings => settings.port = 65536);
        Rejects<ArgumentOutOfRangeException>(settings => settings.maxMessageLength = 0);
        Rejects<ArgumentOutOfRangeException>(settings => settings.maxQueuedMessages = 0);
        Rejects<ArgumentOutOfRangeException>(settings => settings.tlsHandshakeTimeout = TimeSpan.Zero);
        Rejects<ArgumentOutOfRangeException>(settings => settings.writeTimeout = TimeSpan.FromDays(100));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = 0 }, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpClientEndpoint(new TcpClientEndpoint.Settings() { connectionTimeout = TimeSpan.Zero }, false));
        Assert.Throws<ArgumentException>(() => new TcpClientEndpoint(new TcpClientEndpoint.Settings() { ignoreFailedServerAuthentication = true }, false));
        Assert.Throws<ArgumentException>(() => new TcpClientEndpoint(new TcpClientEndpoint.Settings() { serverCertificateValidation = (_, _, _, _) => true }, false));
        Assert.Throws<ArgumentException>(() => new TcpClientEndpoint.Settings().AllowMessageNamespace(" "));
        Assert.Throws<ArgumentNullException>(() => new TcpClientEndpoint.Settings().AllowMessageType(null));
    }

    [Fact]
    public async Task ConcurrentStartAndStopLeavesConsistentState()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var server = await StartServer();
        using var client = await ConnectClient(server);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                if ((i + index) % 2 == 0) _ = client.Start();
                else client.Stop();
            }
        })));

        client.Stop();
        Assert.False(client.IsConnected);
        Assert.True(client.ConnectionWaitHandle.WouldWait());
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 0));
        Assert.True(await client.Start());
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 1 && client.IsConnected));
    }
}

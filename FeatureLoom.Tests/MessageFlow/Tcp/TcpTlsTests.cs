using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Xunit;
using static FeatureLoom.MessageFlow.TcpTestTools;

namespace FeatureLoom.MessageFlow;

public class TcpTlsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransfersMessagesEncrypted(bool useProvider)
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("tcp.test");
        var settings = new TcpServerEndpoint.Settings();
        if (useProvider) settings.serverCertificateProvider = () => Task.FromResult(certificate);
        else settings.serverCertificate = certificate;
        using var server = await StartServer(settings);
        string thumbprint = null;
        SslPolicyErrors errors = SslPolicyErrors.None;
        using var client = await ConnectClient(server, new TcpClientEndpoint.Settings()
        {
            serverCertificateName = "tcp.test",
            serverCertificateValidation = (_, receivedCertificate, _, policyErrors) =>
            {
                thumbprint = receivedCertificate.GetCertHashString();
                errors = policyErrors;
                return true;
            }
        });
        var receivedByServer = new QueueReceiver<string>();
        var receivedByClient = new QueueReceiver<string>();
        server.ConnectTo(receivedByServer);
        client.ConnectTo(receivedByClient);

        string longMessage = new string('x', 200_000);
        client.Post(longMessage);
        server.Post("from server");

        Assert.Equal(longMessage, await receivedByServer.Receive());
        Assert.Equal("from server", await receivedByClient.Receive());
        Assert.Equal(certificate.Thumbprint, thumbprint);
        // The name fits, only the self-signed certificate isn't trusted.
        Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, errors);
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task UntrustedCertificateIsRejectedUnlessIgnored()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("tcp.test");
        using var server = await StartServer(new TcpServerEndpoint.Settings() { serverCertificate = certificate });

        using var strictClient = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = server.LocalEndPoint.Port, serverCertificateName = "tcp.test" }, autoStart: false);
        Assert.False(await strictClient.Start());
        Assert.False(strictClient.IsConnected);
        strictClient.Stop();
        Assert.True(await WaitUntil(() => server.CountConnectedClients == 0));

        using var tolerantClient = await ConnectClient(server, new TcpClientEndpoint.Settings() { serverCertificateName = "tcp.test", ignoreFailedServerAuthentication = true });
        Assert.True(tolerantClient.IsConnected);
    }

    [Fact]
    public async Task ServerWithoutUsableCertificateDoesNotStart()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("tcp.test");
#if NET9_0_OR_GREATER
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
#else
        using var publicCertificate = new X509Certificate2(certificate.Export(X509ContentType.Cert));
#endif
        X509Certificate2 provided = null;
        bool fail = false;
        using var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings()
        {
            port = 0,
            serverCertificateProvider = () => fail ? throw new FileNotFoundException("Simulated") : Task.FromResult(provided)
        }, autoStart: false);

        Assert.False(await server.Start());
        fail = true;
        Assert.False(await server.Start());
        fail = false;
        provided = publicCertificate;
        Assert.False(await server.Start());
        Assert.Null(server.LocalEndPoint);
        // The provider is asked again.
        provided = certificate;
        Assert.True(await server.Start());
    }

    [Fact]
    public async Task SilentClientDoesNotBlockOthersAndIsDisconnected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("tcp.test");
        using var server = await StartServer(new TcpServerEndpoint.Settings() { serverCertificate = certificate, tlsHandshakeTimeout = TimeSpan.FromSeconds(3) });
        using var silentClient = await ConnectRawClient(server);

        using var client = await ConnectClient(server, new TcpClientEndpoint.Settings() { serverCertificateName = "tcp.test", ignoreFailedServerAuthentication = true });
        Assert.Equal(1, server.CountConnectedClients);
        Assert.True(await IsClosedByRemoteSide(silentClient));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task StopClosesConnectionDuringHandshake()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("tcp.test");
        using var server = await StartServer(new TcpServerEndpoint.Settings() { serverCertificate = certificate, tlsHandshakeTimeout = TimeSpan.FromMinutes(1) });
        using var silentClient = await ConnectRawClient(server);
        await Task.Delay(200);

        server.Stop();

        Assert.True(await IsClosedByRemoteSide(silentClient));
        Assert.Empty(testContext.logErrors);
    }

    [Fact]
    public async Task UnencryptedClientIsRejected()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var certificate = CreateCertificate("tcp.test");
        using var server = await StartServer(new TcpServerEndpoint.Settings() { serverCertificate = certificate });
        var received = new QueueReceiver<object>();
        server.ConnectTo(received);
        using var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = server.LocalEndPoint.Port, connectionRetryTime = TimeSpan.FromMinutes(1) }, autoStart: false);
        await client.Start();

        client.Post("plain");

        Assert.True(await WaitUntil(() => !client.IsConnected));
        Assert.Equal(0, server.CountConnectedClients);
        Assert.Equal(0, received.Count);
    }
}

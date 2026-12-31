using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

internal static class TcpTestTools
{
    public static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);

    public static async Task<bool> WaitUntil(Func<bool> condition, TimeSpan? maxTime = null)
    {
        var time = Stopwatch.StartNew();
        while (!condition())
        {
            if (time.Elapsed > (maxTime ?? timeout)) return false;
            await Task.Delay(10);
        }
        return true;
    }

    public static async Task<T> Receive<T>(this QueueReceiver<T> receiver)
    {
        T message = default;
        if (!await WaitUntil(() => receiver.TryReceive(out message))) throw new TimeoutException("No message received.");
        return message;
    }

    public static async Task<TcpServerEndpoint> StartServer(TcpServerEndpoint.Settings settings = null)
    {
        settings ??= new TcpServerEndpoint.Settings();
        settings.port = 0;
        var server = new TcpServerEndpoint(settings, autoStart: false);
        if (!await server.Start()) throw new InvalidOperationException("The server wasn't started.");
        return server;
    }

    /// <summary> Creates a client and waits until both sides are connected. </summary>
    public static async Task<TcpClientEndpoint> ConnectClient(TcpServerEndpoint server, TcpClientEndpoint.Settings settings = null)
    {
        settings ??= new TcpClientEndpoint.Settings();
        settings.port = server.LocalEndPoint.Port;
        int countBefore = server.CountConnectedClients;
        var client = new TcpClientEndpoint(settings, autoStart: false);
        if (!await client.Start()) throw new InvalidOperationException("The client wasn't connected.");
        if (!await WaitUntil(() => server.CountConnectedClients > countBefore)) throw new TimeoutException("The server doesn't count the client.");
        return client;
    }

    /// <summary> Connects without using the protocol of the endpoints. </summary>
    public static async Task<TcpClient> ConnectRawClient(TcpServerEndpoint server)
    {
        var client = new TcpClient(server.LocalEndPoint.AddressFamily);
        await client.ConnectAsync(server.LocalEndPoint.Address, server.LocalEndPoint.Port);
        return client;
    }

    public static async Task<bool> IsClosedByRemoteSide(TcpClient client)
    {
        var buffer = new byte[1024];
        Task<int> read = client.GetStream().ReadAsync(buffer, 0, buffer.Length);
        if (await Task.WhenAny(read, Task.Delay(timeout)) != read) return false;
        try
        {
            return await read == 0;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public static X509Certificate2 CreateCertificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternativeNames = new SubjectAlternativeNameBuilder();
        alternativeNames.AddDnsName(name);
        request.CertificateExtensions.Add(alternativeNames.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows can't use the temporary key of a new certificate for TLS.
        byte[] pfx = certificate.Export(X509ContentType.Pfx);
#if NET9_0_OR_GREATER
        return X509CertificateLoader.LoadPkcs12(pfx, null);
#else
        return new X509Certificate2(pfx);
#endif
    }
}

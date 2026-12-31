using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Encrypts the server side of a connection with TLS. Clients are not authenticated.
/// </summary>
public sealed class ServerSslStreamUpgrader : IStreamUpgrader
{
    private readonly X509Certificate2 serverCertificate;

    /// <summary>
    /// Creates the upgrader.
    /// </summary>
    /// <param name="serverCertificate">The certificate of the server including its private key.</param>
    /// <exception cref="ArgumentNullException"><paramref name="serverCertificate"/> is null.</exception>
    /// <exception cref="ArgumentException">The certificate has no private key.</exception>
    public ServerSslStreamUpgrader(X509Certificate2 serverCertificate)
    {
        if (serverCertificate == null) throw new ArgumentNullException(nameof(serverCertificate));
        if (!serverCertificate.HasPrivateKey) throw new ArgumentException("The server certificate has no private key.", nameof(serverCertificate));
        this.serverCertificate = serverCertificate;
    }

    /// <inheritdoc/>
    public async Task<Stream> UpgradeAsync(Stream stream, CancellationToken cancellationToken)
    {
        var sslStream = new SslStream(stream, false);
        try
        {
#if NETSTANDARD2_0
            await sslStream.AuthenticateAsServerAsync(serverCertificate).ConfiguredAwait();
#else
            await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions() { ServerCertificate = serverCertificate }, cancellationToken).ConfiguredAwait();
#endif
            return sslStream;
        }
        catch
        {
            sslStream.Dispose();
            throw;
        }
    }
}

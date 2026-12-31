using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Encrypts the client side of a connection with TLS and authenticates the server by its certificate.
/// </summary>
public sealed class ClientSslStreamUpgrader : IStreamUpgrader
{
    private readonly string serverName;
    private readonly bool ignoreFailedAuthentication;
    private readonly RemoteCertificateValidationCallback validationCallback;

    /// <summary>
    /// Creates the upgrader.
    /// </summary>
    /// <param name="serverName">The name that the server's certificate must be issued for.</param>
    /// <param name="ignoreFailedAuthentication">
    /// If true, every certificate is accepted. The connection is encrypted, but not protected against a man in the middle. Only for tests.
    /// </param>
    /// <param name="validationCallback">
    /// Optional validation that replaces the standard one, e.g. to accept one specific self-signed certificate.
    /// <paramref name="ignoreFailedAuthentication"/> is not considered if it is set.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="serverName"/> is null.</exception>
    public ClientSslStreamUpgrader(string serverName, bool ignoreFailedAuthentication = false, RemoteCertificateValidationCallback validationCallback = null)
    {
        this.serverName = serverName ?? throw new ArgumentNullException(nameof(serverName));
        this.ignoreFailedAuthentication = ignoreFailedAuthentication;
        this.validationCallback = validationCallback;
    }

    /// <inheritdoc/>
    public async Task<Stream> UpgradeAsync(Stream stream, CancellationToken cancellationToken)
    {
        var sslStream = new SslStream(stream, false, validationCallback ?? ValidateServerCertificate);
        try
        {
#if NETSTANDARD2_0
            await sslStream.AuthenticateAsClientAsync(serverName).ConfiguredAwait();
#else
            await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions() { TargetHost = serverName }, cancellationToken).ConfiguredAwait();
#endif
            return sslStream;
        }
        catch
        {
            sslStream.Dispose();
            throw;
        }
    }

    private bool ValidateServerCertificate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors == SslPolicyErrors.None || ignoreFailedAuthentication) return true;

        OptLog.ERROR()?.Build($"The certificate of server {serverName} was rejected: {sslPolicyErrors.ToName()}");
        return false;
    }
}

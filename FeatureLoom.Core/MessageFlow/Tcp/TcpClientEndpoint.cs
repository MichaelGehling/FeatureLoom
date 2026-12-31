using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using FeatureLoom.MessageFlow.Transport;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Keeps a TCP connection to a <see cref="TcpServerEndpoint"/>. Posted messages are sent to the server and messages received from the
/// server are forwarded to the connected sinks.
/// </summary>
/// <remarks>
/// <para>
/// If the server isn't reachable or the connection is interrupted, connecting is repeated until <see cref="Stop"/> is called.
/// Messages that are posted while the client isn't connected are dropped.
/// </para>
/// <para>
/// Posting only puts the message into a queue. The message is serialized later, so it must not be modified afterwards. The order of the
/// messages is kept.
/// </para>
/// </remarks>
public sealed class TcpClientEndpoint : IMessageSink, IMessageSource, IRequester, IReplier, IDisposable
{
    /// <summary>
    /// Settings of a <see cref="TcpClientEndpoint"/>.
    /// </summary>
    public class Settings : TcpEndpointSettings
    {
        /// <summary>The time between two attempts to connect.</summary>
        public TimeSpan connectionRetryTime = 2.Seconds();

        /// <summary>An attempt to connect to an address of the server is given up if it takes longer.</summary>
        public TimeSpan connectionTimeout = 10.Seconds();

        /// <summary>
        /// If it is set, TLS is used and the server's certificate must be issued for this name and trusted by this machine.
        /// </summary>
        public string serverCertificateName = null;

        /// <summary>
        /// Optional validation of the server's certificate that replaces the standard one, e.g. to accept one specific self-signed certificate.
        /// Requires <see cref="serverCertificateName"/>.
        /// </summary>
        public RemoteCertificateValidationCallback serverCertificateValidation = null;

        /// <summary>
        /// If true, every certificate is accepted, so the client doesn't notice if it is connected with a different server. Only for tests.
        /// Requires <see cref="serverCertificateName"/>.
        /// </summary>
        public bool ignoreFailedServerAuthentication = false;

        internal override void Validate()
        {
            base.Validate();
            if (port == 0) throw new ArgumentOutOfRangeException(nameof(port), port, "The port of the server is missing.");
            CheckTimeout(connectionRetryTime, nameof(connectionRetryTime));
            CheckTimeout(connectionTimeout, nameof(connectionTimeout));
            // Without this check, the connection would silently be unencrypted.
            if (serverCertificateName == null && (serverCertificateValidation != null || ignoreFailedServerAuthentication))
            {
                throw new ArgumentException($"{nameof(serverCertificateName)} is required for TLS.");
            }
        }
    }

    /// <summary>
    /// The state between a start and the following stop.
    /// </summary>
    private sealed class Session
    {
        public readonly CancellationTokenSource cts = new CancellationTokenSource();
        public readonly TaskCompletionSource<bool> firstAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Settings settings;
    private readonly Func<IGeneralMessageStreamReader> createStreamReader;
    private readonly Func<IGeneralMessageStreamWriter> createStreamWriter;
    private readonly SourceHelper messagesToSend = new SourceHelper();
    private readonly SourceHelper receivedMessages = new SourceHelper();
    private readonly AsyncManualResetEvent connectionWaitEvent = new AsyncManualResetEvent(false);
    // Guards session, connection and disposed.
    private MicroLock stateLock = new MicroLock();
    private Session session;
    private volatile TcpConnection connection;
    private bool disposed = false;

    /// <summary>
    /// Creates the endpoint.
    /// </summary>
    /// <param name="settings">The settings or null for the default settings.</param>
    /// <param name="autoStart">If true, the client starts connecting in the background. Otherwise, call <see cref="Start"/>.</param>
    /// <param name="createStreamReader">Optionally creates the reader for each connection to use an own wire format or own message formats.</param>
    /// <param name="createStreamWriter">Optionally creates the writer for each connection.</param>
    /// <exception cref="ArgumentException">The settings are invalid.</exception>
    public TcpClientEndpoint(Settings settings = null, bool autoStart = true, Func<IGeneralMessageStreamReader> createStreamReader = null, Func<IGeneralMessageStreamWriter> createStreamWriter = null)
    {
        this.settings = settings ?? new Settings();
        this.settings.Validate();
        this.createStreamReader = createStreamReader ?? this.settings.CreateReader;
        this.createStreamWriter = createStreamWriter ?? this.settings.CreateWriter;

        if (autoStart) _ = Start();
    }

    /// <summary>Indicates whether the client is connected with the server. An interruption is only noticed when the network reports it.</summary>
    public bool IsConnected => connection?.IsConnected ?? false;

    /// <summary>Is set while the client is connected.</summary>
    public IAsyncWaitHandle ConnectionWaitHandle => connectionWaitEvent;

    /// <inheritdoc/>
    public int CountConnectedSinks => receivedMessages.CountConnectedSinks;

    /// <inheritdoc/>
    public bool NoConnectedSinks => receivedMessages.NoConnectedSinks;

    /// <summary>
    /// Starts connecting. If the first attempt fails or the connection is interrupted later, connecting is repeated in the background.
    /// Has no effect if the client is already started. It can be called again after <see cref="Stop"/>.
    /// </summary>
    /// <returns>Completes after the first attempt: true if it was successful.</returns>
    /// <exception cref="ObjectDisposedException">The endpoint was disposed.</exception>
    public Task<bool> Start()
    {
        using (stateLock.Lock())
        {
            if (disposed) throw new ObjectDisposedException(nameof(TcpClientEndpoint));
            if (session == null)
            {
                var newSession = new Session();
                session = newSession;
                _ = Task.Run(() => KeepConnected(newSession));
            }
            return session.firstAttempt.Task;
        }
    }

    /// <summary>
    /// Closes the connection and stops connecting. Messages that aren't sent yet are discarded.
    /// Has no effect if the client isn't started.
    /// </summary>
    public void Stop()
    {
        Session oldSession;
        TcpConnection oldConnection;
        using (stateLock.Lock())
        {
            oldSession = session;
            oldConnection = connection;
            session = null;
            connection = null;
        }

        oldSession?.cts.Cancel();
        oldSession?.firstAttempt.TrySetResult(false);
        if (oldConnection != null)
        {
            messagesToSend.DisconnectFrom(oldConnection.MessagesToSend);
            oldConnection.Close();
        }
        UpdateConnectionWaitEvent();
    }

    /// <summary>
    /// Stops the client for good.
    /// </summary>
    public void Dispose()
    {
        using (stateLock.Lock()) disposed = true;
        Stop();
    }

    private async Task KeepConnected(Session currentSession)
    {
        while (!currentSession.cts.IsCancellationRequested)
        {
            try
            {
                await RunConnection(currentSession).ConfiguredAwait();
            }
            catch (Exception e)
            {
                if (currentSession.cts.IsCancellationRequested) return;
                if (e is SocketException) OptLog.INFO()?.Build($"Can't connect to TCP server {settings.hostAddress}, port {settings.port}. Connecting will be repeated.", e);
                else OptLog.ERROR()?.Build($"Connecting to TCP server {settings.hostAddress}, port {settings.port} failed. Connecting will be repeated.", e);
            }
            currentSession.firstAttempt.TrySetResult(false);

            try
            {
                await Task.Delay(settings.connectionRetryTime, currentSession.cts.Token).ConfiguredAwait();
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Connects and completes when the connection is closed again.
    /// </summary>
    private async Task RunConnection(Session currentSession)
    {
        TcpClient client = await Connect(currentSession.cts.Token).ConfiguredAwait();
        TcpConnection newConnection;
        try
        {
            newConnection = new TcpConnection(client, settings, createStreamReader(), createStreamWriter(), receivedMessages);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        // Until the connection is opened, it isn't known to Stop().
        using (currentSession.cts.Token.Register(newConnection.Close))
        {
            IStreamUpgrader upgrader = settings.serverCertificateName == null ? null :
                new ClientSslStreamUpgrader(settings.serverCertificateName, settings.ignoreFailedServerAuthentication, settings.serverCertificateValidation);
            await newConnection.Run(upgrader, settings.tlsHandshakeTimeout, openedConnection => SetConnection(currentSession, openedConnection)).ConfiguredAwait();
        }

        messagesToSend.DisconnectFrom(newConnection.MessagesToSend);
        using (stateLock.Lock())
        {
            if (connection == newConnection) connection = null;
        }
        UpdateConnectionWaitEvent();
    }

    private async Task<TcpClient> Connect(CancellationToken cancellationToken)
    {
        IPAddress[] addresses = settings.resolveByDns ?
            await Dns.GetHostAddressesAsync(settings.hostAddress).ConfiguredAwait() :
            new[] { IPAddress.TryParse(settings.hostAddress, out var parsedAddress) ? parsedAddress : throw new ArgumentException($"The host address {settings.hostAddress} is no IP address.") };

        // A name such as localhost may have several addresses, but the server listens only on one of them.
        Exception lastException = null;
        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = new TcpClient(address.AddressFamily);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                // Closing interrupts connecting on all platforms.
                using var registration = timeoutCts.Token.Register(client.Close);
                timeoutCts.CancelAfter(settings.connectionTimeout);
                await client.ConnectAsync(address, settings.port).ConfiguredAwait();
                return client;
            }
            catch (Exception e)
            {
                lastException = e as SocketException ?? new SocketException((int)SocketError.TimedOut);
                client.Dispose();
            }
        }
        throw lastException ?? new SocketException((int)SocketError.HostNotFound);
    }

    private void SetConnection(Session currentSession, TcpConnection newConnection)
    {
        // Connected first, so messages can be sent as soon as the client is reported as connected.
        messagesToSend.ConnectTo(newConnection.MessagesToSend);
        bool stopped;
        using (stateLock.Lock())
        {
            stopped = session != currentSession;
            if (!stopped) connection = newConnection;
        }
        if (stopped)
        {
            messagesToSend.DisconnectFrom(newConnection.MessagesToSend);
            newConnection.Close();
            return;
        }
        UpdateConnectionWaitEvent();
        currentSession.firstAttempt.TrySetResult(true);
    }

    // Isn't called while the lock is held, because the event notifies its listeners. Repeated until the event fits to the current state,
    // because another thread may have changed it meanwhile.
    private void UpdateConnectionWaitEvent()
    {
        bool connected;
        do
        {
            connected = connection != null;
            if (connected) connectionWaitEvent.Set();
            else connectionWaitEvent.Reset();
        }
        while (connected != (connection != null));
    }

    /// <inheritdoc/>
    public void Post<M>(in M message) => messagesToSend.ForwardAsync(message);

    /// <inheritdoc/>
    public void Post<M>(M message) => messagesToSend.ForwardAsync(message);

    /// <inheritdoc/>
    public Task PostAsync<M>(M message) => messagesToSend.ForwardAsync(message);

    /// <inheritdoc/>
    public void ConnectTo(IMessageSink sink, bool weakReference = false) => receivedMessages.ConnectTo(sink, weakReference);

    /// <inheritdoc/>
    public IMessageSource ConnectTo(IMessageFlowConnection sink, bool weakReference = false) => receivedMessages.ConnectTo(sink, weakReference);

    /// <inheritdoc/>
    public void ConnectToAndBack(IReplier replier, bool weakReference = false)
    {
        this.ConnectTo(replier, weakReference);
        replier.ConnectTo(this, weakReference);
    }

    /// <inheritdoc/>
    public void DisconnectFrom(IMessageSink sink) => receivedMessages.DisconnectFrom(sink);

    /// <summary>
    /// Disconnects all message sinks. The TCP connection isn't affected.
    /// </summary>
    public void DisconnectAll() => receivedMessages.DisconnectAll();

    /// <inheritdoc/>
    public IMessageSink[] GetConnectedSinks() => receivedMessages.GetConnectedSinks();

    /// <inheritdoc/>
    bool IMessageSource.IsConnected(IMessageSink sink) => receivedMessages.IsConnected(sink);
}

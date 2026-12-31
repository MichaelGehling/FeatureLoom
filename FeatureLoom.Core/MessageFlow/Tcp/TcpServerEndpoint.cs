using FeatureLoom.DependencyInversion;
using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using FeatureLoom.MessageFlow.Transport;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Accepts TCP connections of several <see cref="TcpClientEndpoint"/>s. Posted messages are sent to all connected clients and
/// messages received from any client are forwarded to the connected sinks.
/// </summary>
/// <remarks>
/// <para>
/// A message with a connection handle is only sent to the client of this connection
/// (see <see cref="TcpEndpointSettings.useConnectionMetaDataForMessages"/>).
/// Messages that are posted while no client is connected are dropped.
/// </para>
/// <para>
/// Posting only puts the message into the queue of each connection. The message is serialized later, so it must not be modified afterwards.
/// The order of the messages is kept per connection. Sinks are called by the receiving threads of the connections, hence concurrently.
/// </para>
/// <para>
/// TLS authenticates the server, but clients aren't authenticated. Only use the endpoint in networks where every participant is allowed
/// to send messages.
/// </para>
/// </remarks>
public sealed class TcpServerEndpoint : IMessageSink, IMessageSource, IRequester, IReplier, IDisposable
{
    /// <summary>
    /// Settings of a <see cref="TcpServerEndpoint"/>.
    /// </summary>
    public class Settings : TcpEndpointSettings
    {
        /// <summary>The certificate including its private key. If it is set, only TLS connections are accepted.</summary>
        public X509Certificate2 serverCertificate = null;

        /// <summary>
        /// Loads the certificate at each start, as alternative to <see cref="serverCertificate"/>.
        /// The server doesn't start if it fails or returns null.
        /// </summary>
        public Func<Task<X509Certificate2>> serverCertificateProvider = null;
    }

    /// <summary>
    /// The state between a start and the following stop.
    /// </summary>
    private sealed class Session
    {
        public readonly List<TcpConnection> connections = new List<TcpConnection>();
        public readonly HashSet<TcpConnection> openConnections = new HashSet<TcpConnection>();
        public TcpListener listener;
        public ServerSslStreamUpgrader upgrader;
        public Task<bool> startTask;
        public volatile bool stopped = false;
    }

    private static readonly TimeSpan acceptRetryTime = TimeSpan.FromMilliseconds(500);

    private readonly Settings settings;
    private readonly Func<IGeneralMessageStreamReader> createStreamReader;
    private readonly Func<IGeneralMessageStreamWriter> createStreamWriter;
    private readonly SourceHelper messagesToSend = new SourceHelper();
    private readonly SourceHelper receivedMessages = new SourceHelper();
    private readonly AsyncManualResetEvent connectionWaitEvent = new AsyncManualResetEvent(false);
    // Guards session, its lists and disposed.
    private MicroLock stateLock = new MicroLock();
    private Session session;
    private bool disposed = false;
    private volatile int countConnectedClients = 0;

    /// <summary>
    /// Creates the endpoint.
    /// </summary>
    /// <param name="settings">The settings or null for the default settings.</param>
    /// <param name="autoStart">If true, the server is started without waiting for the result. Otherwise, call <see cref="Start"/>.</param>
    /// <param name="createStreamReader">Optionally creates the reader for each connection to use an own wire format or own message formats.</param>
    /// <param name="createStreamWriter">Optionally creates the writer for each connection.</param>
    /// <exception cref="ArgumentException">The settings are invalid.</exception>
    public TcpServerEndpoint(Settings settings = null, bool autoStart = true, Func<IGeneralMessageStreamReader> createStreamReader = null, Func<IGeneralMessageStreamWriter> createStreamWriter = null)
    {
        this.settings = settings ?? new Settings();
        this.settings.Validate();
        this.createStreamReader = createStreamReader ?? this.settings.CreateReader;
        this.createStreamWriter = createStreamWriter ?? this.settings.CreateWriter;

        if (autoStart) _ = Start();
    }

    /// <summary>Is set while at least one client is connected.</summary>
    public IAsyncWaitHandle ConnectionWaitHandle => connectionWaitEvent;

    /// <summary>The number of connected clients. Clients with an unfinished TLS handshake aren't counted.</summary>
    public int CountConnectedClients => countConnectedClients;

    /// <summary>The address and port the server listens on, or null if it isn't started.</summary>
    public IPEndPoint LocalEndPoint
    {
        get
        {
            using (stateLock.Lock()) return session?.listener?.LocalEndpoint as IPEndPoint;
        }
    }

    /// <inheritdoc/>
    public int CountConnectedSinks => receivedMessages.CountConnectedSinks;

    /// <inheritdoc/>
    public bool NoConnectedSinks => receivedMessages.NoConnectedSinks;

    /// <summary>
    /// Starts listening. Has no effect if the server is already started. It can be called again after a failed start or after <see cref="Stop"/>.
    /// </summary>
    /// <returns>True if the server listens. False if it couldn't be started (the reason is logged) or was stopped meanwhile.</returns>
    /// <exception cref="ObjectDisposedException">The endpoint was disposed.</exception>
    public Task<bool> Start()
    {
        using (stateLock.Lock())
        {
            if (disposed) throw new ObjectDisposedException(nameof(TcpServerEndpoint));
            if (session == null)
            {
                var newSession = new Session();
                newSession.startTask = Task.Run(() => StartSession(newSession));
                session = newSession;
            }
            return session.startTask;
        }
    }

    /// <summary>
    /// Stops listening and closes all connections. Messages that aren't sent yet are discarded.
    /// Has no effect if the server isn't started.
    /// </summary>
    public void Stop() => StopSession(null);

    /// <summary>
    /// Stops the server for good.
    /// </summary>
    public void Dispose()
    {
        using (stateLock.Lock()) disposed = true;
        Stop();
    }

    /// <summary>
    /// Closes the connection to one client. The client may connect again.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>False if it isn't an open connection of this server.</returns>
    public bool TryCloseConnection(TcpConnection connection)
    {
        if (connection == null) return false;
        Session currentSession;
        using (stateLock.Lock())
        {
            currentSession = session;
            if (currentSession == null || !currentSession.openConnections.Contains(connection)) return false;
        }
        RemoveConnection(currentSession, connection);
        connection.Close();
        return true;
    }

    /// <summary>
    /// Closes the connection to one client. The client may connect again.
    /// </summary>
    /// <param name="connectionHandle">The handle of the connection (see <see cref="TcpConnection.TryGetConnectionHandleFromMessage"/>).</param>
    /// <returns>False if it isn't an open connection of this server.</returns>
    public bool TryCloseConnection(ObjectHandle connectionHandle)
    {
        return connectionHandle.TryGetObject(out TcpConnection connection) && TryCloseConnection(connection);
    }

    private async Task<bool> StartSession(Session newSession)
    {
        TcpListener listener = null;
        try
        {
            newSession.upgrader = await CreateUpgrader().ConfiguredAwait();

            IPAddress address = await settings.hostAddress.ResolveToIpAddressAsync(settings.resolveByDns).ConfiguredAwait();
            if (address == null) throw new ArgumentException($"The host address {settings.hostAddress} is no IP address.");

            listener = new TcpListener(address, settings.port);
            if (address.Equals(IPAddress.IPv6Any)) listener.Server.DualMode = true;
            // The port is occupied and released only while the lock is held. Otherwise, a session that was already stopped could
            // still occupy the port of its successor.
            using (stateLock.Lock())
            {
                if (newSession.stopped)
                {
                    listener.Stop();
                    return false;
                }
                newSession.listener = listener;
                listener.Start();
            }
        }
        catch (Exception e)
        {
            OptLog.ERROR()?.Build($"The TCP server can't be started with host address {settings.hostAddress} and port {settings.port}.", e);
            listener?.Stop();
            StopSession(newSession);
            return false;
        }

        OptLog.INFO()?.Build($"The TCP server listens on {settings.hostAddress}, port {settings.port}.");
        _ = AcceptConnections(newSession, listener);
        return true;
    }

    private async Task<ServerSslStreamUpgrader> CreateUpgrader()
    {
        if (settings.serverCertificateProvider == null && settings.serverCertificate == null) return null;

        var certificate = settings.serverCertificateProvider == null ? settings.serverCertificate : await settings.serverCertificateProvider().ConfiguredAwait();
        // Without this check, the server would accept unencrypted connections although TLS was requested.
        if (certificate == null) throw new InvalidOperationException("The certificate of the TCP server is missing.");
        return new ServerSslStreamUpgrader(certificate);
    }

    /// <summary>
    /// Stops the expected session or, if it is null, the current one.
    /// </summary>
    private void StopSession(Session expectedSession)
    {
        Session oldSession;
        TcpConnection[] connections;
        using (stateLock.Lock())
        {
            oldSession = session;
            if (oldSession == null || (expectedSession != null && expectedSession != oldSession)) return;
            session = null;
            oldSession.stopped = true;
            connections = oldSession.connections.ToArray();
            oldSession.openConnections.Clear();
            countConnectedClients = 0;
            oldSession.listener?.Stop();
        }

        foreach (var connection in connections)
        {
            messagesToSend.DisconnectFrom(connection.MessagesToSend);
            connection.Close();
        }
        UpdateConnectionWaitEvent();
    }

    private async Task AcceptConnections(Session currentSession, TcpListener listener)
    {
        while (!currentSession.stopped)
        {
            try
            {
                TcpClient client = await listener.AcceptTcpClientAsync().ConfiguredAwait();
                // The handshake of one client must not delay the others.
                _ = Task.Run(() => HandleConnection(currentSession, client));
            }
            catch (Exception e)
            {
                if (currentSession.stopped) return;
                OptLog.ERROR()?.Build("The TCP server failed to accept a connection.", e);
                await Task.Delay(acceptRetryTime).ConfiguredAwait();
            }
        }
    }

    private async Task HandleConnection(Session currentSession, TcpClient client)
    {
        TcpConnection connection;
        try
        {
            connection = new TcpConnection(client, settings, createStreamReader(), createStreamWriter(), receivedMessages);
        }
        catch (Exception e)
        {
            OptLog.ERROR()?.Build("The TCP server failed to create a connection.", e);
            client.Dispose();
            return;
        }

        bool stopped;
        using (stateLock.Lock())
        {
            stopped = currentSession.stopped;
            if (!stopped) currentSession.connections.Add(connection);
        }
        // Also a rejected connection is run, because this releases its resources.
        if (stopped) connection.Close();
        await connection.Run(currentSession.upgrader, settings.tlsHandshakeTimeout, openedConnection => AddOpenConnection(currentSession, openedConnection)).ConfiguredAwait();
        RemoveConnection(currentSession, connection);
        using (stateLock.Lock()) currentSession.connections.Remove(connection);
    }

    private void AddOpenConnection(Session currentSession, TcpConnection connection)
    {
        // Connected first, so a client that is counted also receives the posted messages.
        messagesToSend.ConnectTo(connection.MessagesToSend);
        bool added = false;
        using (stateLock.Lock())
        {
            if (!currentSession.stopped)
            {
                currentSession.openConnections.Add(connection);
                countConnectedClients = currentSession.openConnections.Count;
                added = true;
            }
        }
        if (added) UpdateConnectionWaitEvent();
        else messagesToSend.DisconnectFrom(connection.MessagesToSend);
    }

    private void RemoveConnection(Session currentSession, TcpConnection connection)
    {
        messagesToSend.DisconnectFrom(connection.MessagesToSend);
        using (stateLock.Lock())
        {
            if (!currentSession.openConnections.Remove(connection)) return;
            countConnectedClients = currentSession.openConnections.Count;
        }
        UpdateConnectionWaitEvent();
    }

    // Isn't called while the lock is held, because the event notifies its listeners. Repeated until the event fits to the current state,
    // because another thread may have changed it meanwhile.
    private void UpdateConnectionWaitEvent()
    {
        bool connected;
        do
        {
            connected = countConnectedClients > 0;
            if (connected) connectionWaitEvent.Set();
            else connectionWaitEvent.Reset();
        }
        while (connected != countConnectedClients > 0);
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
    public bool IsConnected(IMessageSink sink) => receivedMessages.IsConnected(sink);
}

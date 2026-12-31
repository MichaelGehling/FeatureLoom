using FeatureLoom.DependencyInversion;
using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using FeatureLoom.MessageFlow.Transport;
using FeatureLoom.Synchronization;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// A single connection of a <see cref="TcpServerEndpoint"/> or <see cref="TcpClientEndpoint"/>.
/// Its handle marks the messages that were received by this connection.
/// </summary>
public sealed class TcpConnection
{
    /// <summary>
    /// Adds messages to the queue of the connection and closes the connection if the queue is full.
    /// </summary>
    private sealed class QueueSink : IMessageSink
    {
        private readonly TcpConnection connection;

        public QueueSink(TcpConnection connection)
        {
            this.connection = connection;
        }

        public void Post<M>(in M message)
        {
            if (connection.HasFreeQueue()) connection.sendQueue.Post(in message);
        }

        public void Post<M>(M message)
        {
            if (connection.HasFreeQueue()) connection.sendQueue.Post(message);
        }

        public Task PostAsync<M>(M message)
        {
            return connection.HasFreeQueue() ? connection.sendQueue.PostAsync(message) : Task.CompletedTask;
        }
    }

    /// <summary>The metadata key for the handle of a message's connection.</summary>
    public const string META_DATA_CONNECTION_KEY = "TcpConnectionHandle";

    private readonly TcpClient client;
    private readonly IGeneralMessageStreamReader reader;
    private readonly IGeneralMessageStreamWriter writer;
    private readonly SourceHelper receivedMessages;
    private readonly bool useConnectionMetaDataForMessages;
    private readonly TimeSpan writeTimeout;
    private readonly ObjectHandle handle;
    private readonly CancellationTokenSource cts = new CancellationTokenSource();
    // Every connection has its own queue, so a slow remote side doesn't delay the others.
    private readonly QueueForwarder sendQueue = new QueueForwarder();
    private readonly QueueSink queueSink;
    private readonly int maxQueuedMessages;
    // Guards the stream and the writer, so they aren't disposed while a message is written.
    private readonly FeatureLock writeLock = new FeatureLock();
    private readonly Timer writeTimer;
    private Stream stream;
    private volatile bool isOpen = false;
    // The time when the current write operation was started, or 0.
    private long writeStart = 0;

    internal TcpConnection(TcpClient client, TcpEndpointSettings settings, IGeneralMessageStreamReader reader, IGeneralMessageStreamWriter writer, SourceHelper receivedMessages)
    {
        this.client = client;
        this.reader = reader;
        this.writer = writer;
        this.receivedMessages = receivedMessages;
        useConnectionMetaDataForMessages = settings.useConnectionMetaDataForMessages;
        writeTimeout = settings.writeTimeout;
        maxQueuedMessages = settings.maxQueuedMessages;
        queueSink = new QueueSink(this);
        handle = this.GetHandle();
        writeTimer = new Timer(OnWriteTimeout);
        sendQueue.ConnectTo(new ProcessingEndpoint<object>(WriteMessage));
    }

    /// <summary>
    /// Indicates whether messages can be exchanged. An interruption is only noticed when the network reports it.
    /// </summary>
    public bool IsConnected => isOpen && !cts.IsCancellationRequested;

    internal IMessageSink MessagesToSend => queueSink;

    /// <summary>
    /// Gets the handle of the connection a message was received from.
    /// </summary>
    /// <remarks>
    /// The handle belongs to the received object. It gets lost if a value type is unboxed, and empty strings and arrays never have one.
    /// </remarks>
    /// <param name="message">The received message.</param>
    /// <param name="connectionHandle">The handle of the connection.</param>
    /// <returns>True if the message has a handle.</returns>
    public static bool TryGetConnectionHandleFromMessage(object message, out ObjectHandle connectionHandle)
    {
        return message.TryGetMetaData(META_DATA_CONNECTION_KEY, out connectionHandle);
    }

    /// <summary>
    /// Assigns a message to a connection, so a <see cref="TcpServerEndpoint"/> only sends it to this client.
    /// </summary>
    /// <remarks>The handle belongs to the object. Don't use it for value types and for objects that are used several times, such as string literals.</remarks>
    /// <param name="message">The message that will be sent.</param>
    /// <param name="connectionHandle">The handle of the connection.</param>
    public static void AssignConnectionHandleToMessage(object message, ObjectHandle connectionHandle)
    {
        message.SetMetaData(META_DATA_CONNECTION_KEY, connectionHandle);
    }

    /// <summary>
    /// Gets the handle that identifies this connection.
    /// </summary>
    /// <returns>The handle.</returns>
    public ObjectHandle GetConnectionHandle() => handle;

    /// <summary>
    /// Closes the connection. Messages that aren't sent yet are discarded. It can be called repeatedly.
    /// </summary>
    public void Close()
    {
        // The client is closed too, because cancelling doesn't interrupt pending stream operations on every platform.
        cts.Cancel();
        client.Close();
    }

    /// <summary>
    /// Opens the connection, receives messages until it is closed and releases all resources afterwards. Never throws.
    /// </summary>
    internal async Task Run(IStreamUpgrader upgrader, TimeSpan upgradeTimeout, Action<TcpConnection> onOpened)
    {
        try
        {
            client.NoDelay = true;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            stream = client.GetStream();
            if (upgrader != null) stream = await Upgrade(upgrader, upgradeTimeout).ConfiguredAwait();
            isOpen = true;
            onOpened(this);
            await ReceiveMessages().ConfiguredAwait();
        }
        catch (Exception e)
        {
            if (!cts.IsCancellationRequested) OptLog.ERROR()?.Build("The TCP connection failed.", e);
        }
        finally
        {
            Close();
            await Release().ConfiguredAwait();
        }
    }

    private async Task<Stream> Upgrade(IStreamUpgrader upgrader, TimeSpan timeout)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        using var registration = timeoutCts.Token.Register(client.Close);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await upgrader.UpgradeAsync(stream, timeoutCts.Token).ConfiguredAwait();
        }
        catch (Exception e) when (timeoutCts.IsCancellationRequested && !cts.IsCancellationRequested)
        {
            throw new TimeoutException($"The TLS handshake wasn't finished within {timeout}.", e);
        }
    }

    private async Task ReceiveMessages()
    {
        while (IsConnected)
        {
            object message;
            try
            {
                message = await reader.ReadMessage(stream, cts.Token).ConfiguredAwait();
            }
            catch (MessageFormatException e)
            {
                OptLog.ERROR()?.Build("A message received by a TCP connection can't be read and is skipped.", e);
                continue;
            }
            catch (EndOfStreamException)
            {
                OptLog.INFO()?.Build("The TCP connection was closed by the remote side.");
                return;
            }
            catch (InvalidDataException e)
            {
                OptLog.ERROR()?.Build("A TCP connection received invalid data and is closed.", e);
                return;
            }
            catch (IOException e) when (!cts.IsCancellationRequested)
            {
                OptLog.INFO()?.Build("The TCP connection was interrupted.", e);
                return;
            }

            if (message == null) continue;
            if (useConnectionMetaDataForMessages && !IsSharedInstance(message)) AssignConnectionHandleToMessage(message, handle);
            try
            {
                receivedMessages.Forward(message);
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build("Processing a message received by a TCP connection failed.", e);
            }
        }
    }

    // Empty strings and arrays are used everywhere in the process. A handle would affect all later messages of this kind.
    private static bool IsSharedInstance(object message) => message is string { Length: 0 } || message is Array { Length: 0 };

    private bool HasFreeQueue()
    {
        if (cts.IsCancellationRequested) return false;
        if (sendQueue.CountQueuedMessages < maxQueuedMessages) return true;
        OptLog.ERROR()?.Build($"More than {maxQueuedMessages} messages wait to be sent by a TCP connection. The connection is closed.");
        Close();
        return false;
    }

    private async Task WriteMessage(object message)
    {
        if (useConnectionMetaDataForMessages && TryGetConnectionHandleFromMessage(message, out var connectionHandle) && connectionHandle != handle) return;

        using (await writeLock.LockAsync().ConfiguredAwait())
        {
            if (!IsConnected) return;
            try
            {
                StartWriteTimeout();
                await writer.WriteMessage(message, stream, cts.Token).ConfiguredAwait();
            }
            catch (MessageFormatException e)
            {
                OptLog.ERROR()?.Build("A message can't be sent by a TCP connection and is skipped.", e);
            }
            catch (Exception e)
            {
                // A part of the message may have been sent already, so nothing else can follow.
                if (!cts.IsCancellationRequested) OptLog.ERROR()?.Build("Sending by a TCP connection failed. The connection is closed.", e);
                Close();
            }
            finally
            {
                StopWriteTimeout();
            }
        }
    }

    private void StartWriteTimeout()
    {
        if (writeTimeout <= TimeSpan.Zero) return;
        Volatile.Write(ref writeStart, Stopwatch.GetTimestamp());
        writeTimer.Change(writeTimeout, Timeout.InfiniteTimeSpan);
    }

    private void StopWriteTimeout()
    {
        if (writeTimeout <= TimeSpan.Zero) return;
        Volatile.Write(ref writeStart, 0);
        writeTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void OnWriteTimeout(object _)
    {
        long start = Volatile.Read(ref writeStart);
        if (start == 0 || cts.IsCancellationRequested) return;
        // A delayed call may belong to the previous write operation, so the time of the current one is checked.
        var remainingTime = writeTimeout - TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency);
        if (remainingTime > TimeSpan.Zero)
        {
            try
            {
                // Rounded up, because the timer has a resolution of 1 ms.
                writeTimer.Change((long)remainingTime.TotalMilliseconds + 1, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
            return;
        }
        OptLog.ERROR()?.Build($"Sending a message by a TCP connection wasn't finished within {writeTimeout}. The connection is closed.");
        Close();
    }

    private async Task Release()
    {
        sendQueue.DisconnectAll();
        // A running write operation fails, because the connection was closed before.
        using (await writeLock.LockAsync().ConfiguredAwait())
        {
            foreach (var resource in new IDisposable[] { writeTimer, stream, reader, writer, client })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception e)
                {
                    OptLog.WARNING()?.Build("Releasing a resource of a TCP connection failed.", e);
                }
            }
        }
    }
}

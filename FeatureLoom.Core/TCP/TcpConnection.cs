using FeatureLoom.MessageFlow;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Threading;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Scheduling;
using FeatureLoom.Time;
using FeatureLoom.Extensions;

namespace FeatureLoom.TCP
{
    public sealed class TcpConnection : IDisposable
    {
        private readonly TcpClient client;
        private Stream stream;
        IGeneralMessageStreamReader reader;
        IGeneralMessageStreamWriter writer;
        CancellationTokenSource cts = new CancellationTokenSource();
        Sender receivedMessageSender = new Sender();
        ProcessingEndpoint<object> messageWriter;
        AsyncManualResetEvent closingEvent = new AsyncManualResetEvent(false);
        bool useConnectionMetaDataForMessages;
        ObjectHandle handle;

        public const string META_DATA_CONNECTION_KEY = "TcpConnectionHandle";

        public IAsyncWaitHandle ClosingEvent => closingEvent;
        public bool IsConnected => client.Connected && !cts.Token.IsCancellationRequested;
        public IMessageSource ReceivedMessages => receivedMessageSender;
        public IMessageSink MessagesToSend => messageWriter;

        public TcpConnection(TcpClient client, IGeneralMessageStreamReader reader, IGeneralMessageStreamWriter writer, bool useConnectionMetaDataForMessages, IStreamUpgrader streamUpgrader = null)
        {
            handle = this.GetHandle();

            this.client = client;
            this.reader = reader;
            this.writer = writer;
            this.useConnectionMetaDataForMessages = useConnectionMetaDataForMessages;

            try
            {
                stream = streamUpgrader?.Upgrade(client.GetStream()) ?? client.GetStream();
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build($"Could not get stream from tcpClient or stream upgrade failed.", e);
            }

            messageWriter = new ProcessingEndpoint<object>(async msg => await WriteMessage(msg).ConfiguredAwait());
            Task.Run(StartReceiving);
        }

        public static bool TryGetConnectionHandleFromMessage(object message, out ObjectHandle connectionHandle)
        {
            return message.TryGetMetaData(META_DATA_CONNECTION_KEY, out connectionHandle);
        }

        public static void AssignConnectionHandleToMessage(object message, ObjectHandle connectionHandle)
        {
            message.SetMetaData(META_DATA_CONNECTION_KEY, connectionHandle);
        }

        public ObjectHandle GetConnectionHandle() => handle;

        async Task StartReceiving()
        {
            while(IsConnected && stream != null)
            {
                try
                {
                    object message = await reader.ReadMessage(stream, cts.Token).ConfiguredAwait();
                    if (message != null)
                    {
                        if (useConnectionMetaDataForMessages) message.SetMetaData(META_DATA_CONNECTION_KEY, handle);
                        receivedMessageSender.Send(message);
                    }
                }
                catch (EndOfStreamException)
                {
                    OptLog.INFO()?.Build("TCP connection was closed by the remote side.");
                    break;
                }
                catch (InvalidDataException e)
                {
                    // The framing is corrupted, so the following data can't be interpreted anymore.
                    OptLog.ERROR()?.Build("Received invalid data on TCP connection. Connection will be closed.", e);
                    break;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    OptLog.ERROR()?.Build("Receiving on TCP connection failed.", e);
                }
                if (!IsConnected) break;
            }

            Close();
        }

        async Task WriteMessage(object message)
        {
            if (useConnectionMetaDataForMessages &&
                message.TryGetMetaData(META_DATA_CONNECTION_KEY, out ObjectHandle connectionHandle) &&
                connectionHandle != handle) return;

            if (!IsConnected)
            {
                cts.Cancel();
                OptLog.WARNING()?.Build("Message cannot be written, because connection is interrupted.");                
                return;
            }

            try
            {                
                await writer.WriteMessage(message, stream, cts.Token).ConfiguredAwait();
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build("Writing on TCP connection failed.", e);
            }
        }

        public void Close()
        {
            cts.Cancel();
            client.Close();
            closingEvent.Set();
        }

        public void Dispose()
        {
            if (IsConnected) Close();
            writer.Dispose();
            reader.Dispose();
            stream?.Dispose();
            client.Dispose();
        }
    }
}
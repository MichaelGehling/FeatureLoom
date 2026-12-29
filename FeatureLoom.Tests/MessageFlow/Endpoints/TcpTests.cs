using FeatureLoom.MessageFlow;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using Xunit;
using FeatureLoom.Helpers;
using System.Threading;

namespace FeatureLoom.TCP
{
    public class TcpTests
    {
        public static volatile int testPortCounter = 5_001;

        [Fact]
        public void CanTransferByteArray2()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int testPort = Interlocked.Increment(ref TcpTests.testPortCounter);
            var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings()
            {
                port = testPort
            });
            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings()
            {
                port = testPort
            });
            var clientSender = new Sender();
            var serverSender = new Sender();
            var clientReceiver = new LatestMessageReceiver<byte[]>();
            var serverReceiver = new LatestMessageReceiver<byte[]>();
            clientSender.ConnectTo(client);
            client.ConnectTo(clientReceiver);
            serverSender.ConnectTo(server);
            server.ConnectTo(serverReceiver);

            Assert.True(client.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(server.ConnectionWaitHandle.Wait(2.Seconds()));

            var testData1 = new byte[] { 42, 43, 99 };
            clientSender.Send(testData1);
            Assert.True(serverReceiver.TryReceiveAsync(2.Seconds()).WaitFor(out byte[] receivedData1));
            Assert.Equal(testData1, receivedData1);

            var testData2 = new byte[] { 23, 11, 0 };
            serverSender.Send(testData2);
            Assert.True(clientReceiver.TryReceiveAsync(2.Seconds()).WaitFor(out byte[] receivedData2));
            Assert.Equal(testData2, receivedData2);

            client.Dispose();
            server.Dispose();
        }

        [Fact]
        public void CanTransferString2()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int testPort = Interlocked.Increment(ref TcpTests.testPortCounter); var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings()
            {
                port = testPort
            });
            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings()
            {
                port = testPort
            });
            var clientSender = new Sender();
            var serverSender = new Sender();
            var clientReceiver = new LatestMessageReceiver<string>();
            var serverReceiver = new LatestMessageReceiver<string>();
            clientSender.ConnectTo(client);
            client.ConnectTo(clientReceiver);
            serverSender.ConnectTo(server);
            server.ConnectTo(serverReceiver);

            Assert.True(client.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(server.ConnectionWaitHandle.Wait(2.Seconds()));

            var testData1 = "Test Data 1";
            clientSender.Send(testData1);
            Assert.True(serverReceiver.TryReceiveAsync(2.Seconds()).WaitFor(out string receivedData1));
            Assert.Equal(testData1, receivedData1);

            var testData2 = "{ testData: 2 }";
            serverSender.Send(testData2);
            Assert.True(clientReceiver.TryReceiveAsync(2.Seconds()).WaitFor(out string receivedData2));
            Assert.Equal(testData2, receivedData2);

            client.Dispose();
            server.Dispose();
        }

        [Fact]
        public void CanTransferByteArray()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int testPort = Interlocked.Increment(ref TcpTests.testPortCounter);
            var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings()
            {
                port = testPort
            });
            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings()
            {
                port = testPort
            });
            var clientSender = new Sender();
            var serverSender = new Sender();
            var clientReceiver = new LatestMessageReceiver<byte[]>();
            var serverReceiver = new LatestMessageReceiver<byte[]>();
            clientSender.ConnectTo(client);
            client.ConnectTo(clientReceiver);
            serverSender.ConnectTo(server);
            server.ConnectTo(serverReceiver);

            Assert.True(client.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(server.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(client.IsConnected);
            Assert.Equal(1, server.CountConnectedClients);

            var testData1 = new byte[] { 42, 43, 99 };
            clientSender.Send(testData1);
            Assert.True(serverReceiver.TryReceiveAsync(1.Seconds()).WaitFor(out byte[] receivedData1));
            Assert.Equal(testData1, receivedData1);

            var testData2 = new byte[] { 23, 11, 0 };
            serverSender.Send(testData2);
            Assert.True(clientReceiver.TryReceiveAsync(1.Seconds()).WaitFor(out byte[] receivedData2));
            Assert.Equal(testData2, receivedData2);

            client.Stop();
        }

        [Fact]
        public void CanTransferString()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int testPort = Interlocked.Increment(ref TcpTests.testPortCounter);
            var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings()
            {
                port = testPort
            });
            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings()
            {
                port = testPort
            });
            var clientSender = new Sender();
            var serverSender = new Sender();
            var clientReceiver = new LatestMessageReceiver<string>();
            var serverReceiver = new LatestMessageReceiver<string>();
            clientSender.ConnectTo(client);
            client.ConnectTo(clientReceiver);
            serverSender.ConnectTo(server);
            server.ConnectTo(serverReceiver);

            Assert.True(client.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(server.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(client.IsConnected);
            Assert.Equal(1, server.CountConnectedClients);

            var testData1 = "Test Data 1";
            clientSender.Send(testData1);
            Assert.True(serverReceiver.TryReceiveAsync(1.Seconds()).WaitFor(out string receivedData1));
            Assert.Equal(testData1, receivedData1);

            var testData2 = "{ testData: 2 }";
            serverSender.Send(testData2);
            Assert.True(clientReceiver.TryReceiveAsync(1.Seconds()).WaitFor(out string receivedData2));
            Assert.Equal(testData2, receivedData2);

            client.Stop();
        }

        [Fact]
        public void StopWithoutConnectionDoesNotThrow()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = Interlocked.Increment(ref TcpTests.testPortCounter) }, autoStart: false);
            client.Stop();
            Assert.False(client.IsConnected);
        }

        [Fact]
        public void BurstOfMessagesIsReceivedCompletelyAndInOrder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int testPort = Interlocked.Increment(ref TcpTests.testPortCounter);
            var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = testPort });
            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = testPort });
            var clientSender = new Sender();
            var serverReceiver = new QueueReceiver<string>();
            clientSender.ConnectTo(client);
            server.ConnectTo(serverReceiver);

            Assert.True(client.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(server.ConnectionWaitHandle.Wait(2.Seconds()));

            // Many messages sent at once are likely to arrive in shared network chunks, which tests the frame buffering.
            const int numMessages = 200;
            for (int i = 0; i < numMessages; i++) clientSender.Send($"Message {i} " + new string('x', i * 7));

            for (int i = 0; i < numMessages; i++)
            {
                Assert.True(serverReceiver.TryReceiveAsync(2.Seconds()).WaitFor(out string received), $"Message {i} was not received.");
                Assert.Equal($"Message {i} " + new string('x', i * 7), received);
            }

            client.Dispose();
            server.Dispose();
        }

        [Fact]
        public void ServerDetectsClosedClientConnection()
        {
            using var testContext = TestHelper.PrepareTestContext();

            int testPort = Interlocked.Increment(ref TcpTests.testPortCounter);
            var server = new TcpServerEndpoint(new TcpServerEndpoint.Settings() { port = testPort, checkDisconnectionCycleTime = 50.Milliseconds() });
            var client = new TcpClientEndpoint(new TcpClientEndpoint.Settings() { port = testPort });

            Assert.True(client.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.True(server.ConnectionWaitHandle.Wait(2.Seconds()));
            Assert.Equal(1, server.CountConnectedClients);

            client.Stop();

            var timeout = AppTime.Now + 5.Seconds();
            while (server.CountConnectedClients > 0 && AppTime.Now < timeout) Thread.Sleep(20);
            Assert.Equal(0, server.CountConnectedClients);

            server.Dispose();
        }
    }
}
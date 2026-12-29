using FeatureLoom.Logging;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Xunit;

namespace FeatureLoom.Helpers;

public class TestHelperTests
{
    [Fact]
    public void PrepareTestContext_DisposesTheDefaultFileLogger()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Before the fix, every context left a running file logger that archived and wrote logs/log.txt.
        Assert.Throws<ObjectDisposedException>(() => Log.DefaultFileLogger.Start());
    }

    [Fact]
    public void PrepareTestContext_CapturesErrorsAndWarnings()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.False(TestHelper.HasAnyLogError());

        Log.WARNING("warning");
        Log.ERROR("error");

        Assert.True(TestHelper.HasAnyLogError(testContext));
        Assert.Single(testContext.logWarnings);
        Assert.Single(testContext.logErrors);
    }

    [Fact]
    public void BorrowPort_IsReturnedOnDispose()
    {
        int port;
        using (var testContext = TestHelper.PrepareTestContext())
        {
            port = testContext.BorrowPort();
            Assert.InRange(port, 1, 65535);
            Assert.Contains(port, testContext.borrowedPorts);
            Assert.Equal(0, CountInPool(port));
        }
        Assert.Equal(1, CountInPool(port));
    }

    [Fact]
    public void ReturnPort_DoesNotAddPortTwice()
    {
        // The last port of the default range is rarely borrowed by other tests.
        const int port = 54500;
        TestHelper.PortPoolService.ReturnPort(port);
        TestHelper.PortPoolService.ReturnPort(port);

        // Before the fix, every call enqueued the port again. A parallel test may have borrowed it meanwhile.
        Assert.InRange(CountInPool(port), 0, 1);
    }

    private static int CountInPool(int port)
    {
        var field = typeof(TestHelper.PortPoolService).GetField("availablePorts", BindingFlags.NonPublic | BindingFlags.Static);
        var availablePorts = (ConcurrentQueue<int>)field.GetValue(null);
        return availablePorts.Count(p => p == port);
    }

    [Fact]
    public void ReturnBorrowedPorts_ReturnsPortsBeforeDispose()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int port = testContext.BorrowPort();

        testContext.ReturnBorrowedPorts();

        Assert.Empty(testContext.borrowedPorts);
        Assert.InRange(CountInPool(port), 0, 1);
    }

    internal static int CountInPoolInternal(int port) => CountInPool(port);
}

/// <summary>Tests that replace the global port pool must not run in parallel with tests borrowing ports.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PortPoolCollection
{
    public const string Name = "Port pool";
}

[Collection(PortPoolCollection.Name)]
public class TestHelperPortPoolTests
{
    [Fact]
    public void BorrowPort_SkipsOccupiedPortsAndThrowsWhenPoolIsExhausted()
    {
        var occupier = new TcpListener(IPAddress.Loopback, 0);
        occupier.Start();
        int port = ((IPEndPoint)occupier.LocalEndpoint).Port;
        try
        {
            TestHelper.PortPoolService.Initialize(new[] { (port, port) });
            var context = new TestHelper.TestContext();

            // The only port is in use: it is put back and borrowing fails after checking every port once.
            Assert.Throws<InvalidOperationException>(() => context.BorrowPort());
            Assert.Equal(1, TestHelperTests.CountInPoolInternal(port));

            occupier.Stop();
            Assert.Equal(port, context.BorrowPort());
            // Now the queue is empty.
            Assert.Throws<InvalidOperationException>(() => context.BorrowPort());

            context.Dispose();
            Assert.Equal(1, TestHelperTests.CountInPoolInternal(port));

            // Ports outside the pool are ignored.
            TestHelper.PortPoolService.ReturnPort(port == 1 ? 2 : port - 1);
            Assert.Equal(0, TestHelperTests.CountInPoolInternal(port == 1 ? 2 : port - 1));
        }
        finally
        {
            occupier.Stop();
            TestHelper.PortPoolService.Initialize(new[] { (54000, 54500) });
        }
    }
}

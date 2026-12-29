using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

public class ReceiverExtensionsTests
{
    public enum WaitKind { Token, Timeout, TimeoutAndToken }

    /// <summary>
    /// Uniform view on the 12 waiting receive/peek extension overloads.
    /// </summary>
    public sealed class WaitingCall
    {
        public readonly string name;
        public readonly WaitKind kind;
        public readonly bool peek;
        public readonly Func<IReceiver<int>, TimeSpan, CancellationToken, Task<(bool, int)>> call;

        public WaitingCall(string name, WaitKind kind, bool peek, Func<IReceiver<int>, TimeSpan, CancellationToken, Task<(bool, int)>> call)
        {
            this.name = name;
            this.kind = kind;
            this.peek = peek;
            this.call = call;
        }

        public override string ToString() => name;
    }

    private static readonly WaitingCall[] calls = new[]
    {
        new WaitingCall("TryReceive(token)", WaitKind.Token, false, (r, t, c) => Task.FromResult((r.TryReceive(out int m, c), m))),
        new WaitingCall("TryPeek(token)", WaitKind.Token, true, (r, t, c) => Task.FromResult((r.TryPeek(out int m, c), m))),
        new WaitingCall("TryReceiveAsync(token)", WaitKind.Token, false, (r, t, c) => r.TryReceiveAsync(c)),
        new WaitingCall("TryPeekAsync(token)", WaitKind.Token, true, (r, t, c) => r.TryPeekAsync(c)),
        new WaitingCall("TryReceive(timeout)", WaitKind.Timeout, false, (r, t, c) => Task.FromResult((r.TryReceive(out int m, t), m))),
        new WaitingCall("TryPeek(timeout)", WaitKind.Timeout, true, (r, t, c) => Task.FromResult((r.TryPeek(out int m, t), m))),
        new WaitingCall("TryReceiveAsync(timeout)", WaitKind.Timeout, false, (r, t, c) => r.TryReceiveAsync(t)),
        new WaitingCall("TryPeekAsync(timeout)", WaitKind.Timeout, true, (r, t, c) => r.TryPeekAsync(t)),
        new WaitingCall("TryReceive(timeout, token)", WaitKind.TimeoutAndToken, false, (r, t, c) => Task.FromResult((r.TryReceive(out int m, t, c), m))),
        new WaitingCall("TryPeek(timeout, token)", WaitKind.TimeoutAndToken, true, (r, t, c) => Task.FromResult((r.TryPeek(out int m, t, c), m))),
        new WaitingCall("TryReceiveAsync(timeout, token)", WaitKind.TimeoutAndToken, false, (r, t, c) => r.TryReceiveAsync(t, c)),
        new WaitingCall("TryPeekAsync(timeout, token)", WaitKind.TimeoutAndToken, true, (r, t, c) => r.TryPeekAsync(t, c)),
    };

    public static TheoryData<int> AllCalls()
    {
        var data = new TheoryData<int>();
        for (int i = 0; i < calls.Length; i++) data.Add(i);
        return data;
    }

    public static TheoryData<int> TimedCalls()
    {
        var data = new TheoryData<int>();
        for (int i = 0; i < calls.Length; i++) if (calls[i].kind != WaitKind.Token) data.Add(i);
        return data;
    }

    /// <summary>
    /// Receiver whose wait handle is always signaled although it never holds a message,
    /// simulating a competing consumer that always wins the race after a wake-up.
    /// </summary>
    private sealed class SpuriousWakeupReceiver : IReceiver<int>
    {
        private readonly AsyncManualResetEvent signaled = new AsyncManualResetEvent(true);
        public bool IsEmpty => true;
        public bool IsFull => false;
        public int Count => 0;
        public IAsyncWaitHandle WaitHandle => signaled;
        public IMessageSource<bool> Notifier => null;
        public Type ConsumedMessageType => typeof(int);
        public bool TryReceive(out int message) { message = default; return false; }
        public bool TryPeek(out int nextItem) { nextItem = default; return false; }
        public ArraySegment<int> ReceiveMany(int maxItems = 0, SlicedBuffer<int> buffer = null) => new ArraySegment<int>(Array.Empty<int>());
        public ArraySegment<int> PeekMany(int maxItems = 0, SlicedBuffer<int> buffer = null) => new ArraySegment<int>(Array.Empty<int>());
        public void Post<M>(in M message) { }
        public void Post<M>(M message) { }
        public Task PostAsync<M>(M message) => Task.CompletedTask;
    }

    [Theory]
    [MemberData(nameof(AllCalls))]
    public async Task ReturnsAvailableMessageImmediately(int callIndex)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var call = calls[callIndex];
        var receiver = new QueueReceiver<int>();
        receiver.Post(5);

        var (success, message) = await call.call(receiver, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(success);
        Assert.Equal(5, message);
        Assert.Equal(call.peek ? 1 : 0, receiver.Count);
    }

    [Theory]
    [MemberData(nameof(AllCalls))]
    public async Task ReturnsMessageThatArrivesDuringWait(int callIndex)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var call = calls[callIndex];
        var receiver = new QueueReceiver<int>();
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var waitTask = Task.Run(() => call.call(receiver, TimeSpan.FromSeconds(10), safetyCts.Token));
        await Task.Delay(20);
        receiver.Post(6);

        var (success, message) = await waitTask;
        Assert.True(success);
        Assert.Equal(6, message);
        Assert.Equal(call.peek ? 1 : 0, receiver.Count);
    }

    [Theory]
    [MemberData(nameof(AllCalls))]
    public async Task ReturnsFalseWhenCancelledOrTimedOut(int callIndex)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var call = calls[callIndex];
        var receiver = new QueueReceiver<int>();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        if (call.kind != WaitKind.Timeout)
        {
            var (success, message) = await call.call(receiver, TimeSpan.FromSeconds(10), cancelled.Token);
            Assert.False(success);
            Assert.Equal(0, message);
        }
        if (call.kind != WaitKind.Token)
        {
            var (success, message) = await call.call(receiver, TimeSpan.FromMilliseconds(10), CancellationToken.None);
            Assert.False(success);
            Assert.Equal(0, message);
        }
    }

    [Theory]
    [MemberData(nameof(TimedCalls))]
    public async Task TimedCallsGiveUpAfterTimeoutDespiteSpuriousWakeups(int callIndex)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var call = calls[callIndex];

        var (success, message) = await call.call(new SpuriousWakeupReceiver(), TimeSpan.FromMilliseconds(20), CancellationToken.None);

        Assert.False(success);
        Assert.Equal(0, message);
    }

    [Fact]
    public void TryReceiveRequestReturnsContentAndIdOrFalse()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var receiver = new QueueReceiver<IRequestMessage<string>>();

        Assert.False(receiver.TryReceiveRequest(out string message, out long requestId));
        Assert.Null(message);
        Assert.Equal(0, requestId);

        receiver.Post(new RequestMessage<string>("req", 77));
        Assert.True(receiver.TryReceiveRequest(out message, out requestId));
        Assert.Equal("req", message);
        Assert.Equal(77, requestId);
    }

    [Fact]
    public void ReceiveAllAndPeekAllSupportExplicitBuffers()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var receiver = new QueueReceiver<int>();
        var buffer = new SlicedBuffer<int>(16);
        receiver.Post(1);
        receiver.Post(2);

        Assert.Equal(new[] { 1, 2 }, receiver.PeekAll(buffer).ToArray());
        Assert.Equal(new[] { 1, 2 }, receiver.PeekAll().ToArray());
        Assert.Equal(2, receiver.Count);
        Assert.Equal(new[] { 1, 2 }, receiver.ReceiveAll(buffer).ToArray());
        Assert.True(receiver.IsEmpty);

        receiver.Post(3);
        Assert.Equal(new[] { 3 }, receiver.ReceiveAll().ToArray());
    }
}

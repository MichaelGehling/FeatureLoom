using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Serialization;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

public class RpcErrorAndTimeoutTests
{
    // Long enough that a test which runs into the timeout is clearly distinguishable from an immediate answer.
    static readonly TimeSpan longTimeout = 20.Seconds();
    static readonly TimeSpan shortTimeout = 100.Milliseconds();

    static async Task<T> WithoutTimeout<T>(Task<T> task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(5000)));
        return await task;
    }

    static async Task WithoutTimeout(Task task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(5000)));
        await task;
    }

    static (RpcCaller caller, RpcCallee callee) CreatePair(TimeSpan timeout)
    {
        var caller = new RpcCaller(timeout);
        var callee = new RpcCallee();
        caller.ConnectToAndBack(callee);
        return (caller, callee);
    }

    static (StringRpcCaller caller, RpcCallee callee) CreateStringPair(TimeSpan timeout)
    {
        var caller = new StringRpcCaller(timeout);
        var callee = new RpcCallee();
        caller.ConnectToAndBack(callee);
        return (caller, callee);
    }

    [Fact]
    public async Task CallAsync_SupportsAllVariants()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        var log = new List<string>();
        callee.RegisterMethod("A0", () => { log.Add("A0"); });
        callee.RegisterMethod<int>("A1", a => { log.Add($"A1:{a}"); });
        callee.RegisterMethod<int, int>("A2", (a, b) => { log.Add($"A2:{a}{b}"); });
        callee.RegisterMethod<int, int, int>("A3", (a, b, c) => { log.Add($"A3:{a}{b}{c}"); });
        callee.RegisterMethod<int, int, int, int>("A4", (a, b, c, d) => { log.Add($"A4:{a}{b}{c}{d}"); });
        callee.RegisterMethod<int, int, int, int, int>("A5", (a, b, c, d, e) => { log.Add($"A5:{a}{b}{c}{d}{e}"); });
        callee.RegisterMethod<int, string>("F1", a => $"{a}");
        callee.RegisterMethod<int, int, int, string>("F3", (a, b, c) => $"{a}{b}{c}");
        callee.RegisterMethod<int, int, int, int, string>("F4", (a, b, c, d) => $"{a}{b}{c}{d}");
        callee.RegisterMethod<int, int, int, int, int, string>("F5", (a, b, c, d, e) => $"{a}{b}{c}{d}{e}");

        await WithoutTimeout(caller.CallAsync("A0"));
        await WithoutTimeout(caller.CallAsync("A1", 1));
        await WithoutTimeout(caller.CallAsync("A2", (1, 2)));
        await WithoutTimeout(caller.CallAsync("A3", (1, 2, 3)));
        await WithoutTimeout(caller.CallAsync("A4", (1, 2, 3, 4)));
        await WithoutTimeout(caller.CallAsync("A5", (1, 2, 3, 4, 5)));
        Assert.Equal(new[] { "A0", "A1:1", "A2:12", "A3:123", "A4:1234", "A5:12345" }, log);

        Assert.Equal("1", await WithoutTimeout(caller.CallAsync<int, string>("F1", 1)));
        Assert.Equal("123", await WithoutTimeout(caller.CallAsync<(int, int, int), string>("F3", (1, 2, 3))));
        Assert.Equal("1234", await WithoutTimeout(caller.CallAsync<(int, int, int, int), string>("F4", (1, 2, 3, 4))));
        Assert.Equal("12345", await WithoutTimeout(caller.CallAsync<(int, int, int, int, int), string>("F5", (1, 2, 3, 4, 5))));
    }

    [Fact]
    public void CallNoResponse_SupportsAllVariants()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        var responses = new QueueReceiver<IRpcResponse>();
        callee.ConnectTo(responses);
        var log = new List<string>();
        callee.RegisterMethod("Action", () => { log.Add("Action"); });
        callee.RegisterMethod<int>("ActionP", p => { log.Add($"ActionP:{p}"); });
        callee.RegisterMethod("Func", () => { log.Add("Func"); return 1; });
        callee.RegisterMethod<int, int>("FuncP", (int p) => { log.Add($"FuncP:{p}"); return 1; });

        caller.CallNoResponse("Action");
        caller.CallNoResponse("ActionP", 1);
        caller.CallNoResponse<int>("Func");
        caller.CallNoResponse<int, int>("FuncP", 2);

        Assert.Equal(new[] { "Action", "ActionP:1", "Func", "FuncP:2" }, log);
        Assert.Equal(0, responses.Count);
    }

    [Fact]
    public async Task CallAsync_WithoutAnswer_IsCanceledAfterTheTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var caller = new RpcCaller(shortTimeout);
        var stringCaller = new StringRpcCaller(shortTimeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithoutTimeout(caller.CallAsync<int>("Unknown")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithoutTimeout(stringCaller.CallAsync("Unknown")));
        GC.KeepAlive(caller);
        GC.KeepAlive(stringCaller);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (Task call, WeakReference caller) CallWithUnreferencedCaller()
    {
        var caller = new RpcCaller(500.Milliseconds());
        return (caller.CallAsync<int>("Unknown"), new WeakReference(caller));
    }

    [Fact]
    public async Task CallAsync_TimesOut_EvenIfTheCallerIsNotReferenced()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (call, caller) = CallWithUnreferencedCaller();
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithoutTimeout(call));
        GC.KeepAlive(caller);
    }

    [Fact]
    public async Task MethodException_FailsTheCall()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        callee.RegisterMethod("Fail", new Func<int, int>(p => throw new InvalidOperationException("broken " + p)));

        var exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(caller.CallAsync<int, int>("Fail", 7)));
        Assert.False(exception.MethodNotFound);
        Assert.Contains("InvalidOperationException", exception.Message);
        Assert.Contains("broken 7", exception.Message);
        // Stack traces of the callee must not be sent to a remote caller.
        Assert.DoesNotContain(nameof(RpcErrorAndTimeoutTests), exception.Message);

        var (stringCaller, stringCallee) = CreateStringPair(longTimeout);
        stringCallee.RegisterMethod("Fail", new Func<int, int>(p => throw new InvalidOperationException("broken " + p)));
        exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(stringCaller.CallAsync("Fail 7")));
        Assert.Contains("broken 7", exception.Message);
    }

    [Fact]
    public async Task UnknownMethod_FailsTheCallAtTheTimeout_WithExplanation()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(shortTimeout);
        callee.RegisterMethod("Known", () => 42);

        var exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(caller.CallAsync<int>("Unknown")));
        Assert.True(exception.MethodNotFound);
        Assert.Contains("Unknown", exception.Message);

        // Same name, but other result type
        exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(caller.CallAsync<string>("Known")));
        Assert.True(exception.MethodNotFound);
        Assert.Contains("types", exception.Message);

        var (stringCaller, stringCallee) = CreateStringPair(shortTimeout);
        stringCallee.RegisterMethod<int, int>("Known", (int p) => p);
        exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(stringCaller.CallAsync("Unknown 1")));
        Assert.True(exception.MethodNotFound);
        exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(stringCaller.CallAsync("Known {\"a\":1}")));
        Assert.True(exception.MethodNotFound);
    }

    [Fact]
    public async Task UnknownMethodOnOneCallee_DoesNotPreventTheAnswerOfAnother()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var caller = new RpcCaller(longTimeout);
        var stringCaller = new StringRpcCaller(longTimeout);
        var calleeA = new RpcCallee();
        var calleeB = new QueuingRpcCallee();
        foreach (var requester in new IRequester[] { caller, stringCaller })
        {
            requester.ConnectToAndBack(calleeA);
            requester.ConnectToAndBack(calleeB);
        }
        calleeB.RegisterMethod("GetValue", () => 99);

        var call = caller.CallAsync<int>("GetValue");
        var stringCall = stringCaller.CallAsync("GetValue");
        Assert.True(calleeB.HandleNextRpcRequest());
        Assert.False(calleeB.HandleNextRpcRequest());
        Assert.Equal(99, await WithoutTimeout(call));
        Assert.Equal("99", await WithoutTimeout(stringCall));
    }

    [Fact]
    public void FailedCallWithoutResponse_SendsNothing()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        var responses = new QueueReceiver<IRpcResponse>();
        callee.ConnectTo(responses);
        callee.RegisterMethod("Fail", new Action(() => throw new InvalidOperationException()));

        caller.CallNoResponse("Fail");
        caller.CallNoResponse("Unknown");
        Assert.Equal(0, responses.Count);
    }

    [Fact]
    public async Task AsyncMethods_AreAwaited()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        var log = new List<string>();
        callee.RegisterMethod("F0", async () => { await Task.Delay(1); return 42; });
        callee.RegisterMethod("F1", async (int a) => { await Task.Delay(1); return $"{a}"; });
        callee.RegisterMethod("F2", async (int a, int b) => { await Task.Delay(1); return $"{a}{b}"; });
        callee.RegisterMethod("F3", async (int a, int b, int c) => { await Task.Delay(1); return $"{a}{b}{c}"; });
        callee.RegisterMethod("F4", async (int a, int b, int c, int d) => { await Task.Delay(1); return $"{a}{b}{c}{d}"; });
        callee.RegisterMethod("F5", async (int a, int b, int c, int d, int e) => { await Task.Delay(1); return $"{a}{b}{c}{d}{e}"; });
        callee.RegisterMethod("A0", async () => { await Task.Delay(1); log.Add("A0"); });
        callee.RegisterMethod("A1", async (int a) => { await Task.Delay(1); log.Add($"A1:{a}"); });
        callee.RegisterMethod("A2", async (int a, int b) => { await Task.Delay(1); log.Add($"A2:{a}{b}"); });
        callee.RegisterMethod("A3", async (int a, int b, int c) => { await Task.Delay(1); log.Add($"A3:{a}{b}{c}"); });
        callee.RegisterMethod("A4", async (int a, int b, int c, int d) => { await Task.Delay(1); log.Add($"A4:{a}{b}{c}{d}"); });
        callee.RegisterMethod("A5", async (int a, int b, int c, int d, int e) => { await Task.Delay(1); log.Add($"A5:{a}{b}{c}{d}{e}"); });
        callee.RegisterMethod("Fail", async () => { await Task.Delay(1); if (log != null) throw new InvalidOperationException("async broken"); return 1; });

        Assert.Equal(42, await WithoutTimeout(caller.CallAsync<int>("F0")));
        Assert.Equal("1", await WithoutTimeout(caller.CallAsync<int, string>("F1", 1)));
        Assert.Equal("12", await WithoutTimeout(caller.CallAsync<(int, int), string>("F2", (1, 2))));
        Assert.Equal("123", await WithoutTimeout(caller.CallAsync<(int, int, int), string>("F3", (1, 2, 3))));
        Assert.Equal("1234", await WithoutTimeout(caller.CallAsync<(int, int, int, int), string>("F4", (1, 2, 3, 4))));
        Assert.Equal("12345", await WithoutTimeout(caller.CallAsync<(int, int, int, int, int), string>("F5", (1, 2, 3, 4, 5))));

        await WithoutTimeout(caller.CallAsync("A0"));
        await WithoutTimeout(caller.CallAsync("A1", 1));
        await WithoutTimeout(caller.CallAsync("A2", (1, 2)));
        await WithoutTimeout(caller.CallAsync("A3", (1, 2, 3)));
        await WithoutTimeout(caller.CallAsync("A4", (1, 2, 3, 4)));
        await WithoutTimeout(caller.CallAsync("A5", (1, 2, 3, 4, 5)));
        Assert.Equal(new[] { "A0", "A1:1", "A2:12", "A3:123", "A4:1234", "A5:12345" }, log);

        var exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(caller.CallAsync<int>("Fail")));
        Assert.Contains("async broken", exception.Message);
    }

    [Fact]
    public async Task ResponseSink_CanMakeAnotherCall()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        callee.RegisterMethod("First", () => 1);
        callee.RegisterMethod<int, int>("Second", (int p) => p + 1);
        var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new ProcessingEndpoint<int>(value => caller.CallAsync<int, int>("Second", value).ContinueWith(t => result.TrySetResult(t.Result)));

        // Executed by another thread, because the call blocked forever when the sink was executed under the caller's lock.
        _ = Task.Run(() => caller.CallMultiResponse<int>("First", sink));
        Assert.Equal(2, await WithoutTimeout(result.Task));
    }

    [Fact]
    public async Task MultiResponse_WithParameters_ReceivesUntilTheTimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var caller = new RpcCaller(shortTimeout);
        var callee = new QueuingRpcCallee();
        var failingCallee = new RpcCallee();
        caller.ConnectToAndBack(callee);
        caller.ConnectToAndBack(failingCallee);
        callee.RegisterMethod<int, int>("Inc", (int p) => p + 1);
        failingCallee.RegisterMethod("Inc", new Func<int, int>(p => throw new InvalidOperationException()));

        var receiver = new QueueReceiver<int>();
        caller.CallMultiResponse<int, int>("Inc", 1, receiver);
        callee.HandleQueuedRpcRequests();
        Assert.Equal(2, Assert.Single(receiver.PeekAll()));

        caller.CallMultiResponse<int, int>("Inc", 5, receiver);
        await Task.Delay(1000);
        callee.HandleQueuedRpcRequests();
        Assert.Equal(2, Assert.Single(receiver.PeekAll()));
    }

    [Theory]
    [InlineData("Echo \"with \\\"quotes\\\" and space\"", "with \"quotes\" and space")]
    [InlineData("Echo \"line\\nbreak \\u00e4\"", "line\nbreak \u00e4")]
    [InlineData("Echo \"\\\"\"", "\"")]
    [InlineData("Echo word", "word")]
    [InlineData("Echo 2026-01-31", "2026-01-31")]
    [InlineData("  Echo   word  ", "word")]
    [InlineData("Echo \"\"", "")]
    [InlineData("Join a  b", "a|b")]
    [InlineData("Join \"a }\" \"{ b\"", "a }|{ b")]
    [InlineData("Join\t\"a\"\r\n\"b\"", "a|b")]
    [InlineData("Sum [1, 2, 3]", "6")]
    [InlineData("SumTimes [1, [2], 3] 2", "12")]
    [InlineData("Count {\"a\": [1, 2], \"b\": {\"c\": \"} ]\"}} ", "2")]
    [InlineData("Not true", "false")]
    [InlineData("Neg -1.5", "1.5")]
    [InlineData("Null null", "null")]
    [InlineData("Echo 007", "007")]
    [InlineData("Echo 1.", "1.")]
    [InlineData("Echo -.5", "-.5")]
    public async Task StringCall_ParsesTheParameters(string call, string expected)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreateStringPair(longTimeout);
        callee.RegisterMethod<string, string>("Echo", (string s) => s);
        callee.RegisterMethod<string, string, string>("Join", (a, b) => a + "|" + b);
        callee.RegisterMethod<int[], int>("Sum", (int[] values) => values.Sum());
        callee.RegisterMethod<object[], int, int>("SumTimes", (values, factor) => factor * values.Sum(v => v is System.Collections.IEnumerable list ? list.Cast<object>().Sum(Convert.ToInt32) : Convert.ToInt32(v)));
        callee.RegisterMethod<Dictionary<string, JsonFragment>, int>("Count", (Dictionary<string, JsonFragment> d) => d.Count);
        callee.RegisterMethod<bool, bool>("Not", (bool b) => !b);
        callee.RegisterMethod<double, double>("Neg", (double d) => -d);
        callee.RegisterMethod<string, string>("Null", (string s) => s);

        Assert.Equal(expected, await WithoutTimeout(caller.CallAsync(call)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("Echo \"open")]
    [InlineData("Echo {\"a\":1")]
    [InlineData("Echo [1, 2")]
    [InlineData("Echo 1]")]
    [InlineData("Echo [1,2}")]
    [InlineData("Echo [INFO]")]
    [InlineData("Echo \"Ada\"Lovelace")]
    [InlineData("Echo \"a\",\"method\":\"Delete\"")]
    [InlineData("Echo {},\"noResponse\":true")]
    [InlineData("Echo \"a\\x\"")]
    public async Task StringCall_InvalidText_IsRejected(string call)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var caller = new StringRpcCaller(shortTimeout);
        var requests = new QueueReceiver<string>();
        caller.ConnectTo(requests);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => caller.CallAsync(call));
        Assert.ThrowsAny<ArgumentException>(() => caller.CallNoResponse(call));
        Assert.ThrowsAny<ArgumentException>(() => caller.CallMultiResponse(call, new QueueReceiver<string>()));
        Assert.Equal(0, requests.Count);
    }

    [Fact]
    public async Task StringCall_NumberOfParametersMustMatch()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreateStringPair(shortTimeout);
        bool resetAll = false;
        bool deleted = false;
        callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
        callee.RegisterMethod<int, int, int, int>("Add", (a, b, c) => a + b + c);
        callee.RegisterMethod<bool>("Reset", all => { resetAll = true; });
        callee.RegisterMethod("Delete", () => { deleted = true; });
        callee.RegisterMethod<string, int>("Length", (string s) => s.Length);

        Assert.Equal("3", await caller.CallAsync("Add 1 2"));
        Assert.Equal("6", await caller.CallAsync("Add 1 2 3"));
        foreach (string call in new[] { "Add 1", "Add 1 2 3 4", "Reset", "Delete false", "Length", "Length a b" })
        {
            var exception = await Assert.ThrowsAsync<RpcException>(() => WithoutTimeout(caller.CallAsync(call)));
            Assert.True(exception.MethodNotFound);
        }
        Assert.False(resetAll);
        Assert.False(deleted);
    }

    [Fact]
    public async Task StringCall_ValueTupleIsCountedAsSeveralParameters()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreateStringPair(longTimeout);
        callee.RegisterMethod<(int a, int b), int>("Add", ((int a, int b) p) => p.a + p.b);
        Assert.Equal("3", await WithoutTimeout(caller.CallAsync("Add 1 2")));
    }

    [Fact]
    public void Callee_AcceptsJsonRequestsWithoutParameterCount()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var callee = new RpcCallee();
        var responses = new QueueReceiver<RpcResponse<int>>();
        callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
        callee.ConnectTo(responses);

        callee.Post("{\"method\":\"Add\",\"requestId\":5,\"parameterSet\":{\"Item1\":1,\"Item2\":2}}");
        Assert.True(responses.TryReceive(out var response));
        Assert.Equal(5, response.RequestId);
        Assert.Equal(3, response.Result);
    }

    [Fact]
    public async Task StringCall_ResultsWithStringRepresentation_HaveNoQuotationMarks()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreateStringPair(longTimeout);
        var id = Guid.NewGuid();
        callee.RegisterMethod("GetId", () => id);
        Assert.Equal(id, Guid.Parse(await WithoutTimeout(caller.CallAsync("GetId"))));
    }

    [Fact]
    public void StringCall_MethodNameIsEscaped()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var caller = new StringRpcCaller(shortTimeout);
        var requests = new QueueReceiver<string>();
        caller.ConnectTo(requests);

        caller.CallNoResponse("a\",\"method\":\"b 1");
        Assert.True(requests.TryReceive(out string json));
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize(json, out RpcRequest<int, bool> request));
        Assert.Equal("a\",\"method\":\"b", request.Method);
        Assert.Equal(1, request.parameterSet);
        Assert.True(request.noResponse);
    }

    [Fact]
    public void StringCall_NoResponse_ExecutesTheMethod()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreateStringPair(longTimeout);
        var responses = new QueueReceiver<IRpcResponse>();
        callee.ConnectTo(responses);
        int value = 0;
        callee.RegisterMethod<int>("Set", v => { value = v; });

        caller.CallNoResponse("Set 5");
        caller.CallNoResponse("Unknown 5");
        Assert.Equal(5, value);
        Assert.Equal(0, responses.Count);
    }

    [Theory]
    [InlineData("just a text")]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("{\"other\":1}")]
    public void Callee_IgnoresStringsThatAreNoRequests(string text)
    {
        using var testContext = TestHelper.PrepareTestContext();
        var callee = new RpcCallee();
        callee.RegisterMethod("Get", () => 1);
        var responses = new QueueReceiver<IRpcResponse>();
        callee.ConnectTo(responses);
        var sender = new Sender();
        sender.ConnectTo(callee);

        sender.Send(text);
        sender.Send(42);
        Assert.Equal(0, responses.Count);
    }

    [Fact]
    public async Task ConcurrentCalls_GetTheirOwnResults()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var (caller, callee) = CreatePair(longTimeout);
        callee.RegisterMethod("Delayed", async (int p) => { await Task.Delay(p % 5); return p; });

        var calls = Enumerable.Range(0, 200).Select(i => Task.Run(() => caller.CallAsync<int, int>("Delayed", i))).ToArray();
        Assert.Equal(Enumerable.Range(0, 200), await WithoutTimeout(Task.WhenAll(calls)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Callers_RejectInvalidTimeouts(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RpcCaller(milliseconds.Milliseconds()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StringRpcCaller(milliseconds.Milliseconds()));
    }

    [Fact]
    public void Callers_RejectTimeoutsThatExceedTheTimerRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RpcCaller(TimeSpan.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StringRpcCaller(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)));
        new RpcCaller(TimeSpan.FromMilliseconds(int.MaxValue));
    }

    [Fact]
    public void RegisterMethod_RejectsAwaitablesAsResult()
    {
        var callee = new RpcCallee();
        Assert.Throws<ArgumentException>(() => callee.RegisterMethod<int, Task>("A", (Func<int, Task>)(i => Task.CompletedTask)));
#if !NETFRAMEWORK
        Assert.Throws<ArgumentException>(() => callee.RegisterMethod("A", (int i) => new ValueTask()));
        Assert.Throws<ArgumentException>(() => callee.RegisterMethod("A", () => new ValueTask<int>(1)));
#endif
    }

    [Fact]
    public void Messages_RoundTripViaJson()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var request = new RpcRequest<(string, int), string>(5, "Repeat", ("a", 2), true);
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize(JsonHelper.DefaultSerializer.Serialize(request), out RpcRequest<(string, int), string> request2));
        Assert.Equal(request, request2);

        var response = new RpcResponse<string>(6, "r");
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize(JsonHelper.DefaultSerializer.Serialize(response), out RpcResponse<string> response2));
        Assert.Equal(response, response2);
        Assert.Equal("\"r\"", response.ResultToJson());

        var error = new RpcErrorResponse(7, "bad \"thing\"");
        Assert.True(JsonHelper.DefaultDeserializer.TryDeserialize(JsonHelper.DefaultSerializer.Serialize(error), out RpcErrorResponse error2));
        Assert.Equal(error, error2);
        Assert.Equal("\"bad \\\"thing\\\"\"", error.ResultToJson());
    }

    [Fact]
    public void Connections_CanBeManaged()
    {
        using var testContext = TestHelper.PrepareTestContext();
        foreach (var source in new IMessageSource[] { new RpcCaller(longTimeout), new StringRpcCaller(longTimeout), new RpcCallee() })
        {
            var sink = new QueueReceiver<object>();
            var connection = new Forwarder();
            Assert.True(source.NoConnectedSinks);
            source.ConnectTo(sink);
            Assert.Same(connection, source.ConnectTo(connection));
            Assert.Equal(2, source.CountConnectedSinks);
            Assert.Equal(new IMessageSink[] { sink, connection }, source.GetConnectedSinks());
            source.DisconnectFrom(sink);
            Assert.False(source.IsConnected(sink));
            Assert.True(source.IsConnected(connection));
            source.DisconnectAll();
            Assert.True(source.NoConnectedSinks);
        }
    }

    [Fact]
    public void RegisterMethod_RejectsNull()
    {
        var callee = new RpcCallee();
        Assert.Throws<ArgumentNullException>(() => callee.RegisterMethod("A", (Action)null));
        Assert.Throws<ArgumentNullException>(() => callee.RegisterMethod("A", (Action<int>)null));
        Assert.Throws<ArgumentNullException>(() => callee.RegisterMethod("A", (Func<int>)null));
        Assert.Throws<ArgumentNullException>(() => callee.RegisterMethod("A", (Func<int, Task<int>>)null));
        Assert.Throws<ArgumentNullException>(() => callee.RegisterMethod("A", (Func<int, Task>)null));
        Assert.Throws<ArgumentNullException>(() => callee.RegisterMethod(null, () => 1));
    }

    private class FailingSink : IMessageSink
    {
        public readonly List<object> messages = new List<object>();

        public void Post<M>(in M message)
        {
            messages.Add(message);
            throw new InvalidOperationException("sink broken");
        }

        public void Post<M>(M message) => Post(in message);

        public Task PostAsync<M>(M message)
        {
            Post(in message);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void ResponseSinkException_IsNotReportedAsMethodFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var callee = new RpcCallee();
        callee.RegisterMethod("Get", () => 1);
        var sink = new FailingSink();
        callee.ConnectTo(sink);

        try
        {
            callee.Post(new RpcRequest<bool, int>(1, "Get", true));
        }
        catch (InvalidOperationException)
        {
            // Whether the exception reaches the poster is not subject of this test
        }

        Assert.IsType<RpcResponse<int>>(Assert.Single(sink.messages));
    }
}

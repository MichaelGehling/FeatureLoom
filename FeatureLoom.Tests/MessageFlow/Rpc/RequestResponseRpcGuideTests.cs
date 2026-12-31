using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Compiles and runs the snippets of FeatureLoom.Core/MessageFlow/docs/01-request-response-rpc.md.
/// <c>Console.WriteLine</c> of the snippets is replaced by collecting the lines, which are compared to the documented expected output.
/// </summary>
public class RequestResponseRpcGuideTests
{
    [Fact]
    public async Task RemoteProcedureCalls()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var callee = new RpcCallee();
        callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
        callee.RegisterMethod<string>("Log", text => output.Add($"Callee: {text}"));

        var caller = new RpcCaller(TimeSpan.FromSeconds(5));
        caller.ConnectToAndBack(callee);

        int sum = await caller.CallAsync<(int, int), int>("Add", (1, 2));
        await caller.CallAsync("Log", "done");
        output.Add($"Sum: {sum}");

        Assert.Equal(new[] { "Callee: done", "Sum: 3" }, output);

        callee.RegisterMethod("Load", async (string key) =>
        {
            await Task.Delay(10);
            return $"Value of {key}";
        });

        string value = await caller.CallAsync<string, string>("Load", "A");
        Assert.Equal("Value of A", value);

        caller.CallNoResponse("Log", "fire and forget");
        Assert.Equal("Callee: fire and forget", output[2]);
        caller.CallNoResponse<(int, int), int>("Add", (1, 2));

        callee.RegisterMethod<int, int, int>("Divide", (a, b) => a / b);
        var exception = await Assert.ThrowsAsync<RpcException>(() => caller.CallAsync<(int, int), int>("Divide", (1, 0)));
        Assert.StartsWith("DivideByZeroException", exception.Message);
    }

    [Fact]
    public async Task ParameterTypesMustMatchExactly()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var callee = new RpcCallee();
        callee.RegisterMethod<long, long>("Get", p => p);
        var caller = new RpcCaller(TimeSpan.FromMilliseconds(100));
        caller.ConnectToAndBack(callee);

        var exception = await Assert.ThrowsAsync<RpcException>(() => caller.CallAsync<int, long>("Get", 1));
        Assert.True(exception.MethodNotFound);
    }

    [Fact]
    public void CallingSeveralCallees()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var calleeA = new RpcCallee();
        var calleeB = new RpcCallee();
        calleeA.RegisterMethod("GetName", () => "A");
        calleeB.RegisterMethod("GetName", () => "B");

        var caller = new RpcCaller(TimeSpan.FromSeconds(5));
        caller.ConnectToAndBack(calleeA);
        caller.ConnectToAndBack(calleeB);

        var names = new QueueReceiver<string>();
        caller.CallMultiResponse<string>("GetName", names);

        while (names.TryReceive(out string name)) output.Add(name);

        Assert.Equal(new[] { "A", "B" }, output);
    }

    [Fact]
    public async Task CallsByText()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var output = new List<string>();

        var callee = new RpcCallee();
        callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
        callee.RegisterMethod<string, string>("Greet", name => $"Hello {name}!");

        var caller = new StringRpcCaller(TimeSpan.FromSeconds(5));
        caller.ConnectToAndBack(callee);

        output.Add(await caller.CallAsync("Add 1 2"));
        output.Add(await caller.CallAsync("Greet Ada"));
        output.Add(await caller.CallAsync("Greet \"Ada Lovelace\""));

        Assert.Equal(new[] { "3", "Hello Ada!", "Hello Ada Lovelace!" }, output);
    }

    [Fact]
    public void ChoosingTheThread()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var callee = new QueuingRpcCallee();
        callee.RegisterMethod("GetThread", () => Thread.CurrentThread.ManagedThreadId);

        var caller = new RpcCaller(TimeSpan.FromSeconds(5));
        caller.ConnectToAndBack(callee);

        Task<int> call = caller.CallAsync<int>("GetThread");
        Assert.Equal(1, callee.Count);
        Assert.True(callee.WaitHandle.Wait(TimeSpan.FromSeconds(5)));

        callee.HandleQueuedRpcRequests();
        Assert.True(call.IsCompleted);
        Assert.Equal(Thread.CurrentThread.ManagedThreadId, call.Result);
    }
}

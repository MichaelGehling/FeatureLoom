# 01 Request/Response and RPC

Part of the [MessageFlow manual](../README.md).

Messages normally flow in one direction. This page covers the elements that return an answer to the sender.

| Element | Use it when |
|---|---|
| `RequestSender<REQ, RESP>` | One kind of request with one kind of response. |
| `RpcCaller` / `RpcCallee` | Several named methods with typed parameters and results. |
| `StringRpcCaller` / `RpcCallee` | The same methods, called by text, e.g. from a console or a web request. |
| `QueuingRpcCallee` | The methods must be executed in one specific thread. |

All of them are ordinary flow elements: requests and responses are messages that can be filtered, forwarded or logged on their way.
Caller and callee can be connected directly or via any flow that forwards the messages in both directions.

## Typed Requests

```csharp
var requester = new RequestSender<string, int>(timeout: TimeSpan.FromSeconds(2));

requester.Respond<string, int>(text => text.Length);

int length = await requester.SendRequestAsync("FeatureLoom");
Console.WriteLine(length);

// Expected output:
// 11
```

## Remote Procedure Calls

The callee registers methods by name, the caller calls them. `ConnectToAndBack` connects both directions.

```csharp
var callee = new RpcCallee();
callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
callee.RegisterMethod<string>("Log", text => Console.WriteLine($"Callee: {text}"));

var caller = new RpcCaller(TimeSpan.FromSeconds(5));
caller.ConnectToAndBack(callee);

int sum = await caller.CallAsync<(int, int), int>("Add", (1, 2));
await caller.CallAsync("Log", "done");
Console.WriteLine($"Sum: {sum}");

// Expected output:
// Callee: done
// Sum: 3
```

- `RegisterMethod` takes methods with up to five parameters, with or without result.
- Several parameters are passed as a value tuple, in the order of the method's parameters.
- Name, parameter types and result type must match exactly: a method registered with `long` isn't found by a call with `int`.
- Methods with the same name but different types can be registered side by side.

### Asynchronous methods

Methods that return a `Task` or `Task<R>` are registered in the same way. The caller uses the type `R`, not the task.

```csharp
callee.RegisterMethod("Load", async (string key) =>
{
	await Task.Delay(10);
	return $"Value of {key}";
});

string value = await caller.CallAsync<string, string>("Load", "A");
Console.WriteLine(value);

// Expected output:
// Value of A
```

The callee starts an asynchronous method and doesn't wait for it, so several calls can be in progress at the same time.

A `ValueTask` isn't supported as a result. Convert it with `AsTask()`.

A lambda that only throws fits both kinds, which the compiler rejects as ambiguous. State the delegate type in this case:
`new Func<int, int>(p => throw …)`.

### Calls without response

`CallNoResponse` returns immediately. The callee sends neither a result nor an error; failures are only logged on its side.

```csharp
caller.CallNoResponse("Log", "fire and forget");
```

The result type is part of the signature. For a method with a result, it must be stated although the result is ignored:
`caller.CallNoResponse<(int, int), int>("Add", (1, 2))`.

### Calling several callees

`CallAsync` returns the first answer. `CallMultiResponse` collects the results of all connected callees in a sink until the timeout.

```csharp
var calleeA = new RpcCallee();
var calleeB = new RpcCallee();
calleeA.RegisterMethod("GetName", () => "A");
calleeB.RegisterMethod("GetName", () => "B");

var caller = new RpcCaller(TimeSpan.FromSeconds(5));
caller.ConnectToAndBack(calleeA);
caller.ConnectToAndBack(calleeB);

var names = new QueueReceiver<string>();
caller.CallMultiResponse<string>("GetName", names);

while (names.TryReceive(out string name)) Console.WriteLine(name);

// Expected output:
// A
// B
```

The example can read the results at once, because directly connected callees answer synchronously. With asynchronous methods or a
remote callee, the results arrive later. The sink isn't informed about the end of the timeout, and errors are only logged.

## Errors and Timeouts

| Situation | Result of `CallAsync` |
|---|---|
| The method throws | fails immediately with `RpcException`; the message contains type and message of the original exception |
| No callee has a matching method | fails **after the timeout** with `RpcException`, `MethodNotFound` is `true` |
| No answer | canceled after the timeout (`TaskCanceledException`) |

```csharp
callee.RegisterMethod<int, int, int>("Divide", (a, b) => a / b);

try
{
	await caller.CallAsync<(int, int), int>("Divide", (1, 0));
}
catch (RpcException e)
{
	Console.WriteLine(e.Message.StartsWith("DivideByZeroException"));
}

// Expected output:
// True
```

- An unknown method doesn't fail immediately, because another callee may still answer.
- The timeout doesn't stop the method; the callee isn't informed.
- Stack traces stay on the callee's side, where the complete exception is logged.

## Calls by Text

`StringRpcCaller` calls the same methods without knowing their types. The result is returned as text.

```csharp
var callee = new RpcCallee();
callee.RegisterMethod<int, int, int>("Add", (a, b) => a + b);
callee.RegisterMethod<string, string>("Greet", name => $"Hello {name}!");

var caller = new StringRpcCaller(TimeSpan.FromSeconds(5));
caller.ConnectToAndBack(callee);

Console.WriteLine(await caller.CallAsync("Add 1 2"));
Console.WriteLine(await caller.CallAsync("Greet Ada"));
Console.WriteLine(await caller.CallAsync("Greet \"Ada Lovelace\""));

// Expected output:
// 3
// Hello Ada!
// Hello Ada Lovelace!
```

| Part of the text | Passed as |
|---|---|
| first word | method name |
| number, `true`, `false`, `null` | JSON value |
| `"text"` | string; `\"` for a quotation mark, needed for whitespace or for text that looks like another JSON value |
| `{…}`, `[…]` | JSON object or array |
| any other word | string |

- A result whose JSON is a string (`string`, `Guid`, `DateTime`, …) is returned without quotation marks, every other result as JSON.
  Methods without result return `true`.
- An empty call throws an `ArgumentException`, and so does a parameter that starts with a quotation mark or a bracket but isn't valid JSON.
- The number of parameters must match. The first registered method with a matching name whose parameters can be deserialized is executed.
  Avoid methods with the same name and number of parameters if they are called by text.

## Choosing the Thread

`RpcCallee` executes a method in the thread that delivers the message. `QueuingRpcCallee` keeps the calls until they are handled:

```csharp
var callee = new QueuingRpcCallee();
callee.RegisterMethod("GetThread", () => Thread.CurrentThread.ManagedThreadId);

var caller = new RpcCaller(TimeSpan.FromSeconds(5));
caller.ConnectToAndBack(callee);

Task<int> call = caller.CallAsync<int>("GetThread");
Console.WriteLine(callee.Count);

callee.HandleQueuedRpcRequests();
Console.WriteLine(await call == Thread.CurrentThread.ManagedThreadId);

// Expected output:
// 1
// True
```

In a loop, wait for `callee.WaitHandle` before handling the calls. Don't wait synchronously for a call in the thread that handles the queue:
nobody could answer it.

## Security

- Every connected peer can call every registered method. Neither caller nor callee authenticates or authorizes.
- Treat parameters from other processes as untrusted input and validate them in the method.
- Type and message of exceptions are sent to the caller. Catch exceptions whose message must not leave the process.
- The queue of `QueuingRpcCallee` isn't bounded.

## See Also

- [MessageFlow manual](../README.md)
- [Serialization](../../Serialization/README.md): the JSON format used for calls by text.

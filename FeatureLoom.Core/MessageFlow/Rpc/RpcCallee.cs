using FeatureLoom.Logging;
using FeatureLoom.Serialization;
using FeatureLoom.Synchronization;
using System;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Executes registered methods that are called by a <see cref="RpcCaller"/> or <see cref="StringRpcCaller"/> via messages and sends the
/// results back.
/// </summary>
/// <remarks>
/// <para>
/// A call matches if name, parameter types and result type are the same as registered. Methods with the same name but different types can be
/// registered side by side. JSON calls (messages of type <see cref="string"/>, sent by a <see cref="StringRpcCaller"/>) have no type
/// information: the first registered method with a matching name and number of parameters whose parameters can be deserialized is executed.
/// </para>
/// <para>
/// Synchronous methods are executed in the thread that posts the message. Asynchronous methods are started there, but not awaited, so
/// several calls may be executed at the same time. Use <see cref="QueuingRpcCallee"/> to decide about the thread.
/// </para>
/// <para>
/// If a method throws, type and message of the exception are sent to the caller; the complete exception is only logged locally. If there
/// is no matching method, an error is sent as well.
/// </para>
/// <para>
/// Methods that return a <c>ValueTask</c> aren't supported directly; convert the result with <c>AsTask()</c>. A lambda expression that
/// returns a <c>ValueTask</c> may be compiled as a method without result, whose end isn't awaited.
/// </para>
/// <para>
/// Security: every connected peer can call every registered method. Only register methods that may be used by all of them.
/// </para>
/// <para>Thread-safe. Manual: FeatureLoom.Core/MessageFlow/docs/01-request-response-rpc.md</para>
/// </remarks>
/// <example>
/// <code>
/// var callee = new RpcCallee();
/// callee.RegisterMethod&lt;int, int, int&gt;("Add", (a, b) => a + b);
/// callee.RegisterMethod("Load", async (string key) => await LoadAsync(key));
/// </code>
/// </example>
public class RpcCallee : IMessageSink, IMessageSource, IReplier
{
    private readonly Sender sender = new Sender();
    // Copied on every change, so it can be read without lock.
    private volatile Method[] methods = Array.Empty<Method>();
    private MicroLock methodsLock = new MicroLock();

    /// <summary>Executes the called method and sends the response, if the message is a call. Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    public virtual void Post<M>(in M message) => HandleMessage(in message);

    /// <summary>Executes the called method and sends the response, if the message is a call. Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    public virtual void Post<M>(M message) => HandleMessage(in message);

    /// <summary>Executes the called method and sends the response, if the message is a call. Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <returns>A completed task. Asynchronous methods are not awaited.</returns>
    public Task PostAsync<M>(M message)
    {
        Post(message);
        return Task.CompletedTask;
    }

    /// <summary>Registers a method with no parameter and a result.</summary>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<R>(string methodName, Func<R> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<bool, R>(methodName, p => method(), null, 0));
    }

    /// <summary>Registers a method with one parameter and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, R>(string methodName, Func<P1, R> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<P1, R>(methodName, method, null));
    }

    /// <summary>Registers a method with two parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, R>(string methodName, Func<P1, P2, R> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2), R>(methodName, p => method(p.Item1, p.Item2), null));
    }

    /// <summary>Registers a method with three parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, R>(string methodName, Func<P1, P2, P3, R> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3), R>(methodName, p => method(p.Item1, p.Item2, p.Item3), null));
    }

    /// <summary>Registers a method with four parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4, R>(string methodName, Func<P1, P2, P3, P4, R> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4), R>(methodName, p => method(p.Item1, p.Item2, p.Item3, p.Item4), null));
    }

    /// <summary>Registers a method with five parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <typeparam name="P5">Type of parameter 5.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4, P5, R>(string methodName, Func<P1, P2, P3, P4, P5, R> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4, P5), R>(methodName, p => method(p.Item1, p.Item2, p.Item3, p.Item4, p.Item5), null));
    }

    /// <summary>Registers a method with no parameter and no result.</summary>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod(string methodName, Action method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<bool, bool>(methodName, p => { method(); return true; }, null, 0));
    }

    /// <summary>Registers a method with one parameter and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1>(string methodName, Action<P1> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<P1, bool>(methodName, p => { method(p); return true; }, null));
    }

    /// <summary>Registers a method with two parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2>(string methodName, Action<P1, P2> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2), bool>(methodName, p => { method(p.Item1, p.Item2); return true; }, null));
    }

    /// <summary>Registers a method with three parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3>(string methodName, Action<P1, P2, P3> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3), bool>(methodName, p => { method(p.Item1, p.Item2, p.Item3); return true; }, null));
    }

    /// <summary>Registers a method with four parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4>(string methodName, Action<P1, P2, P3, P4> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4), bool>(methodName, p => { method(p.Item1, p.Item2, p.Item3, p.Item4); return true; }, null));
    }

    /// <summary>Registers a method with five parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <typeparam name="P5">Type of parameter 5.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4, P5>(string methodName, Action<P1, P2, P3, P4, P5> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4, P5), bool>(methodName, p => { method(p.Item1, p.Item2, p.Item3, p.Item4, p.Item5); return true; }, null));
    }

    /// <summary>Registers an asynchronous method with no parameter and a result.</summary>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<R>(string methodName, Func<Task<R>> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<bool, R>(methodName, null, p => method(), 0));
    }

    /// <summary>Registers an asynchronous method with one parameter and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, R>(string methodName, Func<P1, Task<R>> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<P1, R>(methodName, null, method));
    }

    /// <summary>Registers an asynchronous method with two parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, R>(string methodName, Func<P1, P2, Task<R>> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2), R>(methodName, null, p => method(p.Item1, p.Item2)));
    }

    /// <summary>Registers an asynchronous method with three parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, R>(string methodName, Func<P1, P2, P3, Task<R>> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3), R>(methodName, null, p => method(p.Item1, p.Item2, p.Item3)));
    }

    /// <summary>Registers an asynchronous method with four parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4, R>(string methodName, Func<P1, P2, P3, P4, Task<R>> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4), R>(methodName, null, p => method(p.Item1, p.Item2, p.Item3, p.Item4)));
    }

    /// <summary>Registers an asynchronous method with five parameters and a result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <typeparam name="P5">Type of parameter 5.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4, P5, R>(string methodName, Func<P1, P2, P3, P4, P5, Task<R>> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4, P5), R>(methodName, null, p => method(p.Item1, p.Item2, p.Item3, p.Item4, p.Item5)));
    }

    /// <summary>Registers an asynchronous method with no parameter and no result.</summary>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod(string methodName, Func<Task> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<bool, bool>(methodName, null, async p => { await method().ConfiguredAwait(); return true; }, 0));
    }

    /// <summary>Registers an asynchronous method with one parameter and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1>(string methodName, Func<P1, Task> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<P1, bool>(methodName, null, async p => { await method(p).ConfiguredAwait(); return true; }));
    }

    /// <summary>Registers an asynchronous method with two parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2>(string methodName, Func<P1, P2, Task> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2), bool>(methodName, null, async p => { await method(p.Item1, p.Item2).ConfiguredAwait(); return true; }));
    }

    /// <summary>Registers an asynchronous method with three parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3>(string methodName, Func<P1, P2, P3, Task> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3), bool>(methodName, null, async p => { await method(p.Item1, p.Item2, p.Item3).ConfiguredAwait(); return true; }));
    }

    /// <summary>Registers an asynchronous method with four parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4>(string methodName, Func<P1, P2, P3, P4, Task> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4), bool>(methodName, null, async p => { await method(p.Item1, p.Item2, p.Item3, p.Item4).ConfiguredAwait(); return true; }));
    }

    /// <summary>Registers an asynchronous method with five parameters and no result.</summary>
    /// <typeparam name="P1">Type of parameter 1.</typeparam>
    /// <typeparam name="P2">Type of parameter 2.</typeparam>
    /// <typeparam name="P3">Type of parameter 3.</typeparam>
    /// <typeparam name="P4">Type of parameter 4.</typeparam>
    /// <typeparam name="P5">Type of parameter 5.</typeparam>
    /// <param name="methodName">The name used by the callers.</param>
    /// <param name="method">The method to be executed.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public void RegisterMethod<P1, P2, P3, P4, P5>(string methodName, Func<P1, P2, P3, P4, P5, Task> method)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        AddMethod(new Method<(P1, P2, P3, P4, P5), bool>(methodName, null, async p => { await method(p.Item1, p.Item2, p.Item3, p.Item4, p.Item5).ConfiguredAwait(); return true; }));
    }

    /// <inheritdoc/>
    public int CountConnectedSinks => sender.CountConnectedSinks;

    /// <summary>Indicates whether there are no connected sinks.</summary>
    public bool NoConnectedSinks => sender.NoConnectedSinks;

    /// <inheritdoc/>
    public void ConnectTo(IMessageSink sink, bool weakReference = false) => sender.ConnectTo(sink, weakReference);

    /// <inheritdoc/>
    public IMessageSource ConnectTo(IMessageFlowConnection sink, bool weakReference = false) => sender.ConnectTo(sink, weakReference);

    /// <inheritdoc/>
    public void DisconnectFrom(IMessageSink sink) => sender.DisconnectFrom(sink);

    /// <inheritdoc/>
    public void DisconnectAll() => sender.DisconnectAll();

    /// <inheritdoc/>
    public IMessageSink[] GetConnectedSinks() => sender.GetConnectedSinks();

    /// <inheritdoc/>
    public bool IsConnected(IMessageSink sink) => sender.IsConnected(sink);

    private void HandleMessage<M>(in M message)
    {
        if (message is IRpcRequest request) HandleRequest(request, null, null);
        else if (message is string text && text.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            // Everything but the parameters is read first, because the parameter type depends on the method.
            if (!JsonHelper.DefaultDeserializer.TryDeserialize(text, out JsonRequestHeader header) || header.method == null) return;
            HandleRequest(header, text, header.parameterCount);
        }
    }

    private void HandleRequest(IRpcRequest request, string json, int? parameterCount)
    {
        bool nameFound = false;
        foreach (var method in methods)
        {
            if (method.name != request.Method) continue;
            nameFound = true;
            if (parameterCount.HasValue && parameterCount != method.parameterCount) continue;
            if (json == null ? method.TryExecute(this, request) : method.TryExecute(this, json)) return;
        }

        SendError(request, nameFound
            ? $"RPC method {request.Method} is registered with other parameter or result types."
            : $"RPC method {request.Method} is not registered.", true);
    }

    private void SendError(IRpcRequest request, string errorMessage, bool methodNotFound)
    {
        if (request.NoResponse)
        {
            if (methodNotFound) OptLog.WARNING()?.Build("RPC call without response could not be executed.", errorMessage);
            return;
        }
        var error = new RpcErrorResponse(request.RequestId, errorMessage, methodNotFound);
        sender.Send(in error);
    }

    private void AddMethod(Method method)
    {
        using (methodsLock.Lock())
        {
            var newMethods = new Method[methods.Length + 1];
            methods.CopyTo(newMethods, 0);
            newMethods[methods.Length] = method;
            methods = newMethods;
        }
    }

    /// <summary>The fields of a JSON call that don't depend on the types of the method.</summary>
    private struct JsonRequestHeader : IRpcRequest
    {
        public string method;
        public long requestId;
        public bool noResponse;
        // Not set if the JSON wasn't created by a StringRpcCaller
        public int? parameterCount;

        [JsonIgnore]
        public long RequestId => requestId;
        [JsonIgnore]
        public string Method => method;
        [JsonIgnore]
        public bool NoResponse => noResponse;
    }

    private abstract class Method
    {
        public readonly string name;
        public readonly int parameterCount;

        protected Method(string methodName, int parameterCount)
        {
            name = methodName ?? throw new ArgumentNullException(nameof(methodName));
            this.parameterCount = parameterCount;
        }

        /// <summary>Returns false if the types of the request don't match.</summary>
        public abstract bool TryExecute(RpcCallee callee, IRpcRequest request);

        /// <summary>Returns false if the parameters can't be deserialized.</summary>
        public abstract bool TryExecute(RpcCallee callee, string json);
    }

    private sealed class Method<P, R> : Method
    {
        // Exactly one of both is set.
        private readonly Func<P, R> method;
        private readonly Func<P, Task<R>> asyncMethod;

        public Method(string methodName, Func<P, R> method, Func<P, Task<R>> asyncMethod) : this(methodName, method, asyncMethod, CountParameters())
        {
        }

        public Method(string methodName, Func<P, R> method, Func<P, Task<R>> asyncMethod, int parameterCount) : base(methodName, parameterCount)
        {
            // Otherwise the task would be sent as the result.
            string resultType = typeof(R).FullName ?? "";
            if (typeof(Task).IsAssignableFrom(typeof(R)) || resultType.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal))
            {
                throw new ArgumentException($"The result type of RPC method {methodName} is an awaitable. Register a method that returns Task or Task<R> without stating the task as result type; convert a ValueTask with AsTask().", nameof(method));
            }

            this.method = method;
            this.asyncMethod = asyncMethod;
        }

        /// <summary>Several parameters are a value tuple.</summary>
        private static int CountParameters()
        {
            bool isTuple = typeof(P).IsGenericType && typeof(P).GetGenericTypeDefinition().FullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal);
            return isTuple ? typeof(P).GetGenericArguments().Length : 1;
        }

        public override bool TryExecute(RpcCallee callee, IRpcRequest request)
        {
            if (!(request is RpcRequest<P, R> typedRequest)) return false;
            Execute(callee, typedRequest);
            return true;
        }

        public override bool TryExecute(RpcCallee callee, string json)
        {
            if (!JsonHelper.DefaultDeserializer.TryDeserialize(json, out RpcRequest<P, R> request)) return false;
            Execute(callee, request);
            return true;
        }

        private void Execute(RpcCallee callee, RpcRequest<P, R> request)
        {
            if (asyncMethod != null)
            {
                _ = ExecuteAsync(callee, request);
                return;
            }

            R result;
            try
            {
                result = method(request.parameterSet);
            }
            catch (Exception e)
            {
                HandleException(callee, request, e);
                return;
            }
            SendResult(callee, request, result);
        }

        private async Task ExecuteAsync(RpcCallee callee, RpcRequest<P, R> request)
        {
            try
            {
                R result;
                try
                {
                    result = await asyncMethod(request.parameterSet).ConfiguredAwait();
                }
                catch (Exception e)
                {
                    HandleException(callee, request, e);
                    return;
                }
                SendResult(callee, request, result);
            }
            catch (Exception e)
            {
                // Nobody observes the task
                OptLog.ERROR()?.Build($"Sending the response of RPC method {name} failed!", e);
            }
        }

        private static void SendResult(RpcCallee callee, RpcRequest<P, R> request, R result)
        {
            if (request.noResponse) return;
            var response = new RpcResponse<R>(request.requestId, result);
            callee.sender.Send(in response);
        }

        private void HandleException(RpcCallee callee, RpcRequest<P, R> request, Exception e)
        {
            // The stack trace stays local, because the caller may be a remote peer.
            OptLog.ERROR()?.Build($"RPC method {name} failed!", e);
            callee.SendError(request, $"{e.GetType().Name}: {e.Message}", false);
        }
    }
}

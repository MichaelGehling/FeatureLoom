using FeatureLoom.Helpers;
using System;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Calls methods that are registered at a <see cref="RpcCallee"/> by sending messages. The callee can be connected directly or via any
/// message flow that forwards the messages in both directions, also to another process.
/// </summary>
/// <remarks>
/// <para>
/// Name, parameter types and result type must match the registered method exactly. Several parameters are passed as a value tuple.
/// </para>
/// <para>
/// The timeout applies to every call. A failed method fails the call immediately with a <see cref="RpcException"/>. If a callee answers
/// that it has no matching method, the call keeps waiting for other callees and fails with a <see cref="RpcException"/> after the timeout.
/// Without any answer, the call is canceled after the timeout.
/// </para>
/// <para>Thread-safe: any number of calls can be pending at the same time.</para>
/// <para>Manual: FeatureLoom.Core/MessageFlow/docs/01-request-response-rpc.md</para>
/// </remarks>
/// <example>
/// <code>
/// var callee = new RpcCallee();
/// callee.RegisterMethod&lt;int, int, int&gt;("Add", (a, b) => a + b);
///
/// var caller = new RpcCaller(TimeSpan.FromSeconds(5));
/// caller.ConnectToAndBack(callee);
/// int sum = await caller.CallAsync&lt;(int, int), int&gt;("Add", (1, 2));
/// </code>
/// </example>
public sealed class RpcCaller : IMessageSource, IMessageSink, IRequester
{
    private SourceValueHelper sourceHelper;
    private readonly PendingRpcCalls pendingCalls;

    /// <summary>
    /// Creates a caller.
    /// </summary>
    /// <param name="timeout">Maximum time to wait for the response of a call.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not greater than zero or longer than <see cref="int.MaxValue"/> milliseconds (24 days).</exception>
    public RpcCaller(TimeSpan timeout)
    {
        pendingCalls = new PendingRpcCalls(timeout);
    }

    /// <summary>
    /// Calls a method with parameters and result.
    /// </summary>
    /// <typeparam name="P">Type of the parameter; a value tuple for several parameters.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <param name="parameterTuple">The parameter or the value tuple of parameters.</param>
    /// <returns>The result of the method.</returns>
    /// <exception cref="RpcException">(via the task) The method failed, or no callee has a matching method.</exception>
    /// <exception cref="TaskCanceledException">(via the task) There was no answer within the timeout.</exception>
    public Task<R> CallAsync<P, R>(string method, P parameterTuple)
    {
        var request = new RpcRequest<P, R>(RandomGenerator.Int64(), method, parameterTuple);
        Task<R> task = pendingCalls.Add(request.requestId, ResultReader<R>.getResult);
        sourceHelper.Forward(in request);
        return task;
    }

    /// <summary>
    /// Calls a method with parameters, but without result.
    /// </summary>
    /// <typeparam name="P">Type of the parameter; a value tuple for several parameters.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <param name="parameterTuple">The parameter or the value tuple of parameters.</param>
    /// <returns>A task that is completed when the method was executed.</returns>
    /// <exception cref="RpcException">(via the task) The method failed, or no callee has a matching method.</exception>
    /// <exception cref="TaskCanceledException">(via the task) There was no answer within the timeout.</exception>
    public Task CallAsync<P>(string method, P parameterTuple) => CallAsync<P, bool>(method, parameterTuple);

    /// <summary>
    /// Calls a method with result, but without parameters.
    /// </summary>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <returns>The result of the method.</returns>
    /// <exception cref="RpcException">(via the task) The method failed, or no callee has a matching method.</exception>
    /// <exception cref="TaskCanceledException">(via the task) There was no answer within the timeout.</exception>
    public Task<R> CallAsync<R>(string method) => CallAsync<bool, R>(method, true);

    /// <summary>
    /// Calls a method without parameters and result.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <returns>A task that is completed when the method was executed.</returns>
    /// <exception cref="RpcException">(via the task) The method failed, or no callee has a matching method.</exception>
    /// <exception cref="TaskCanceledException">(via the task) There was no answer within the timeout.</exception>
    public Task CallAsync(string method) => CallAsync<bool, bool>(method, true);

    /// <summary>
    /// Calls a method of all connected callees. Every result that arrives within the timeout is posted to the sink.
    /// Errors are only logged.
    /// </summary>
    /// <typeparam name="P">Type of the parameter; a value tuple for several parameters.</typeparam>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <param name="parameterTuple">The parameter or the value tuple of parameters.</param>
    /// <param name="responseSink">Receives the results as messages of type <typeparamref name="R"/>.</param>
    public void CallMultiResponse<P, R>(string method, P parameterTuple, IMessageSink responseSink)
    {
        var request = new RpcRequest<P, R>(RandomGenerator.Int64(), method, parameterTuple);
        pendingCalls.AddMultiResponse(request.requestId, ResultReader<R>.getResult, responseSink);
        sourceHelper.Forward(in request);
    }

    /// <summary>
    /// Calls a method without parameters of all connected callees. Every result that arrives within the timeout is posted to the sink.
    /// Errors are only logged.
    /// </summary>
    /// <typeparam name="R">Type of the result.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <param name="responseSink">Receives the results as messages of type <typeparamref name="R"/>.</param>
    public void CallMultiResponse<R>(string method, IMessageSink responseSink) => CallMultiResponse<bool, R>(method, true, responseSink);

    /// <summary>
    /// Calls a method without waiting for a response. Errors are only logged by the callee.
    /// </summary>
    /// <typeparam name="P">Type of the parameter; a value tuple for several parameters.</typeparam>
    /// <typeparam name="R">Type of the (ignored) result. Must be stated, because it is part of the method's signature.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <param name="parameterTuple">The parameter or the value tuple of parameters.</param>
    public void CallNoResponse<P, R>(string method, P parameterTuple)
    {
        var request = new RpcRequest<P, R>(RandomGenerator.Int64(), method, parameterTuple, true);
        sourceHelper.Forward(in request);
    }

    /// <summary>
    /// Calls a method without result and doesn't wait for a response. Errors are only logged by the callee.
    /// </summary>
    /// <typeparam name="P">Type of the parameter; a value tuple for several parameters.</typeparam>
    /// <param name="method">Name of the method.</param>
    /// <param name="parameterTuple">The parameter or the value tuple of parameters.</param>
    public void CallNoResponse<P>(string method, P parameterTuple) => CallNoResponse<P, bool>(method, parameterTuple);

    /// <summary>
    /// Calls a method without parameters and doesn't wait for a response. Errors are only logged by the callee.
    /// </summary>
    /// <typeparam name="R">Type of the (ignored) result. Must be stated, because it is part of the method's signature.</typeparam>
    /// <param name="method">Name of the method.</param>
    public void CallNoResponse<R>(string method) => CallNoResponse<bool, R>(method, true);

    /// <summary>
    /// Calls a method without parameters and result and doesn't wait for a response. Errors are only logged by the callee.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    public void CallNoResponse(string method) => CallNoResponse<bool, bool>(method, true);

    /// <summary>Receives the responses of the callees. Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    public void Post<M>(in M message) => pendingCalls.HandleMessage(in message);

    /// <summary>Receives the responses of the callees. Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    public void Post<M>(M message) => pendingCalls.HandleMessage(in message);

    /// <summary>Receives the responses of the callees. Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <returns>A completed task.</returns>
    public Task PostAsync<M>(M message)
    {
        pendingCalls.HandleMessage(in message);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public void ConnectToAndBack(IReplier replier, bool weakReference = false)
    {
        this.ConnectTo(replier, weakReference);
        replier.ConnectTo(this, weakReference);
    }

    /// <inheritdoc/>
    public int CountConnectedSinks => sourceHelper.CountConnectedSinks;

    /// <summary>Indicates whether there are no connected sinks.</summary>
    public bool NoConnectedSinks => sourceHelper.NoConnectedSinks;

    /// <inheritdoc/>
    public void ConnectTo(IMessageSink sink, bool weakReference = false) => sourceHelper.ConnectTo(sink, weakReference);

    /// <inheritdoc/>
    public IMessageSource ConnectTo(IMessageFlowConnection sink, bool weakReference = false) => sourceHelper.ConnectTo(sink, weakReference);

    /// <inheritdoc/>
    public void DisconnectFrom(IMessageSink sink) => sourceHelper.DisconnectFrom(sink);

    /// <inheritdoc/>
    public void DisconnectAll() => sourceHelper.DisconnectAll();

    /// <inheritdoc/>
    public IMessageSink[] GetConnectedSinks() => sourceHelper.GetConnectedSinks();

    /// <inheritdoc/>
    public bool IsConnected(IMessageSink sink) => sourceHelper.IsConnected(sink);

    private static class ResultReader<R>
    {
        public static readonly Func<IRpcResponse, R> getResult = response => response is RpcResponse<R> typedResponse
            ? typedResponse.Result
            : throw new RpcException($"The callee answered with an unexpected message type ({response.GetType()}).");
    }
}

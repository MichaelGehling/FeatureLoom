using FeatureLoom.Helpers;
using FeatureLoom.Serialization;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Calls methods that are registered at a <see cref="RpcCallee"/> by a text like <c>Add 1 2</c>, e.g. from a console or a web request.
/// The request is sent as a JSON <see cref="string"/> message, the result is returned as text.
/// </summary>
/// <remarks>
/// <para>
/// The text consists of the method name and the parameters, separated by whitespace. A parameter is either JSON (number, <c>true</c>,
/// <c>false</c>, <c>null</c>, <c>"text"</c>, <c>{...}</c>, <c>[...]</c>) or a word, which is passed as a string. A string with whitespace
/// or a string that looks like another JSON value must be quoted. The method must have the same number of parameters.
/// </para>
/// <para>
/// A result whose JSON is a string (e.g. of type <see cref="string"/>, <see cref="Guid"/> or <see cref="DateTime"/>) is returned without
/// quotation marks and escape sequences, every other result as JSON. Timeout and errors are handled as described for <see cref="RpcCaller"/>.
/// </para>
/// <para>Thread-safe: any number of calls can be pending at the same time.</para>
/// <para>Manual: FeatureLoom.Core/MessageFlow/docs/01-request-response-rpc.md</para>
/// </remarks>
/// <example>
/// <code>
/// var callee = new RpcCallee();
/// callee.RegisterMethod&lt;int, int, int&gt;("Add", (a, b) => a + b);
///
/// var caller = new StringRpcCaller(TimeSpan.FromSeconds(5));
/// caller.ConnectToAndBack(callee);
/// string result = await caller.CallAsync("Add 1 2"); // 3
/// </code>
/// </example>
public sealed class StringRpcCaller : IMessageSource, IMessageSink, IRequester
{
    private static readonly Func<IRpcResponse, string> getResultText = GetResultText;

    private SourceValueHelper sourceHelper;
    private readonly PendingRpcCalls pendingCalls;

    /// <summary>
    /// Creates a caller.
    /// </summary>
    /// <param name="timeout">Maximum time to wait for the response of a call.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not greater than zero or longer than <see cref="int.MaxValue"/> milliseconds (24 days).</exception>
    public StringRpcCaller(TimeSpan timeout)
    {
        pendingCalls = new PendingRpcCalls(timeout);
    }

    /// <summary>
    /// Calls a method and returns its result as text.
    /// </summary>
    /// <param name="methodCall">The method name and the parameters, separated by whitespace.</param>
    /// <returns>The result: a string without quotation marks, everything else as JSON (<c>true</c> for methods without result).</returns>
    /// <exception cref="ArgumentException"><paramref name="methodCall"/> is empty, or a parameter that starts with a quotation mark or a bracket is no valid JSON.</exception>
    /// <exception cref="RpcException">(via the task) The method failed, or no callee has a matching method.</exception>
    /// <exception cref="TaskCanceledException">(via the task) There was no answer within the timeout.</exception>
    public Task<string> CallAsync(string methodCall)
    {
        long requestId = RandomGenerator.Int64();
        string request = CreateJsonRequest(methodCall, requestId, false);
        Task<string> task = pendingCalls.Add(requestId, getResultText);
        sourceHelper.Forward(in request);
        return task;
    }

    /// <summary>
    /// Calls a method of all connected callees. Every result that arrives within the timeout is posted to the sink.
    /// Errors are only logged.
    /// </summary>
    /// <param name="methodCall">The method name and the parameters, separated by whitespace.</param>
    /// <param name="sink">Receives the results as <see cref="string"/> messages.</param>
    /// <exception cref="ArgumentException"><paramref name="methodCall"/> is empty, or a parameter that starts with a quotation mark or a bracket is no valid JSON.</exception>
    public void CallMultiResponse(string methodCall, IMessageSink sink)
    {
        long requestId = RandomGenerator.Int64();
        string request = CreateJsonRequest(methodCall, requestId, false);
        pendingCalls.AddMultiResponse(requestId, getResultText, sink);
        sourceHelper.Forward(in request);
    }

    /// <summary>
    /// Calls a method without waiting for a response. Errors are only logged by the callee.
    /// </summary>
    /// <param name="methodCall">The method name and the parameters, separated by whitespace.</param>
    /// <exception cref="ArgumentException"><paramref name="methodCall"/> is empty, or a parameter that starts with a quotation mark or a bracket is no valid JSON.</exception>
    public void CallNoResponse(string methodCall)
    {
        string request = CreateJsonRequest(methodCall, RandomGenerator.Int64(), true);
        sourceHelper.Forward(in request);
    }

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

    private static string GetResultText(IRpcResponse response)
    {
        string json = response.ResultToJson();
        if (json.StartsWith("\"", StringComparison.Ordinal) && JsonHelper.DefaultDeserializer.TryDeserialize(json, out string text)) return text;
        return json;
    }

    /// <summary>
    /// Creates the JSON of a <see cref="RpcRequest{P, R}"/>, extended by the parameter count. The count lets the callee detect missing and
    /// surplus parameters, which the deserializer would ignore.
    /// </summary>
    private static string CreateJsonRequest(string methodCall, long requestId, bool noResponse)
    {
        List<string> parts = SplitCall(methodCall);

        var json = new StringBuilder();
        json.Append("{\"method\":").Append(ToJsonString(parts[0]));
        json.Append(",\"requestId\":").Append(requestId.ToString(CultureInfo.InvariantCulture));
        json.Append(",\"noResponse\":").Append(noResponse ? "true" : "false");
        json.Append(",\"parameterCount\":").Append((parts.Count - 1).ToString(CultureInfo.InvariantCulture));
        json.Append(",\"parameterSet\":");
        if (parts.Count == 1) json.Append("true");
        else if (parts.Count == 2) json.Append(ToJsonValue(parts[1]));
        else
        {
            // Several parameters are a value tuple
            for (int i = 1; i < parts.Count; i++)
            {
                json.Append(i == 1 ? "{" : ",");
                json.Append("\"Item").Append(i.ToString(CultureInfo.InvariantCulture)).Append("\":").Append(ToJsonValue(parts[i]));
            }
            json.Append('}');
        }
        json.Append('}');
        return json.ToString();
    }

    /// <summary>
    /// Splits at whitespace outside of quotation marks and brackets. Both have no special meaning in the first part, the method name.
    /// </summary>
    private static List<string> SplitCall(string methodCall)
    {
        if (string.IsNullOrWhiteSpace(methodCall)) throw new ArgumentException("The method name is missing.", nameof(methodCall));

        var parts = new List<string>();
        int start = -1;
        int openBrackets = 0;
        bool quoted = false;
        for (int i = 0; i < methodCall.Length; i++)
        {
            char c = methodCall[i];
            if (!quoted && openBrackets == 0 && char.IsWhiteSpace(c))
            {
                if (start >= 0) parts.Add(methodCall.Substring(start, i - start));
                start = -1;
                continue;
            }
            if (start < 0) start = i;
            if (parts.Count == 0) continue;

            if (quoted)
            {
                if (c == '\\') i++;
                else if (c == '"') quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == '{' || c == '[') openBrackets++;
            else if ((c == '}' || c == ']') && --openBrackets < 0) throw new ArgumentException("The call contains an unexpected closing bracket.", nameof(methodCall));
        }
        if (quoted) throw new ArgumentException("The call contains an unclosed quotation mark.", nameof(methodCall));
        if (openBrackets > 0) throw new ArgumentException("The call contains an unclosed bracket.", nameof(methodCall));
        if (start >= 0) parts.Add(methodCall.Substring(start));
        return parts;
    }

    private static string ToJsonValue(string parameter)
    {
        // The parameter becomes part of the request, so anything but exactly one JSON value could add or replace fields of the request.
        if (JsonHelper.IsValidJson(parameter)) return parameter;

        char first = parameter[0];
        if (first == '"' || first == '{' || first == '[') throw new ArgumentException($"The parameter {parameter} is no valid JSON.", "methodCall");
        return ToJsonString(parameter);
    }

    private static string ToJsonString(string text) => JsonHelper.DefaultSerializer.Serialize(text);
}

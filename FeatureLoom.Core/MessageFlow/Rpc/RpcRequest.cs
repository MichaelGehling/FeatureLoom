using FeatureLoom.Serialization;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// The message that is sent by <see cref="RpcCaller"/> to call a method of a <see cref="RpcCallee"/>.
/// </summary>
/// <typeparam name="P">Type of the parameter; a value tuple for several parameters, <see cref="bool"/> for none.</typeparam>
/// <typeparam name="R">Type of the result; <see cref="bool"/> for methods without result.</typeparam>
public readonly struct RpcRequest<P, R> : IRpcRequest
{
    /// <summary>Name of the called method.</summary>
    public readonly string method;
    /// <summary>Correlates the responses with the request.</summary>
    public readonly long requestId;
    /// <summary>True if the caller doesn't expect any response, not even an error.</summary>
    public readonly bool noResponse;
    /// <summary>The parameter or the value tuple of parameters.</summary>
    public readonly P parameterSet;

    /// <summary>
    /// Creates a request message.
    /// </summary>
    /// <param name="requestId">Correlates the responses with the request.</param>
    /// <param name="method">Name of the called method.</param>
    /// <param name="parameterSet">The parameter or the value tuple of parameters.</param>
    /// <param name="noResponse">True if no response is expected.</param>
    public RpcRequest(long requestId, string method, P parameterSet, bool noResponse = false)
    {
        this.requestId = requestId;
        this.method = method;
        this.parameterSet = parameterSet;
        this.noResponse = noResponse;
    }

    /// <inheritdoc/>
    [JsonIgnore]
    public long RequestId => requestId;

    /// <inheritdoc/>
    [JsonIgnore]
    public string Method => method;

    /// <inheritdoc/>
    [JsonIgnore]
    public bool NoResponse => noResponse;
}

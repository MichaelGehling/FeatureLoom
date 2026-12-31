using FeatureLoom.Serialization;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// The answer of a <see cref="RpcCallee"/> to a successful call.
/// </summary>
/// <typeparam name="R">Type of the result; <see cref="bool"/> for methods without result.</typeparam>
public readonly struct RpcResponse<R> : IRpcResponse
{
    /// <summary>The id of the answered request.</summary>
    public readonly long requestId;
    /// <summary>The result of the method.</summary>
    public readonly R result;

    /// <summary>
    /// Creates a response message.
    /// </summary>
    /// <param name="requestId">The id of the answered request.</param>
    /// <param name="result">The result of the method.</param>
    public RpcResponse(long requestId, R result)
    {
        this.requestId = requestId;
        this.result = result;
    }

    /// <inheritdoc/>
    [JsonIgnore]
    public long RequestId => requestId;

    /// <summary>The result of the method.</summary>
    [JsonIgnore]
    public R Result => result;

    /// <inheritdoc/>
    public string ResultToJson() => JsonHelper.DefaultSerializer.Serialize(result);
}

using FeatureLoom.Serialization;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// The answer of a <see cref="RpcCallee"/> to a call that failed or that doesn't match any registered method.
/// </summary>
public readonly struct RpcErrorResponse : IRpcResponse
{
    /// <summary>The id of the answered request.</summary>
    public readonly long requestId;
    /// <summary>Description of the error.</summary>
    public readonly string errorMessage;
    /// <summary>True if the callee has no matching method; false if the method failed.</summary>
    public readonly bool methodNotFound;

    /// <summary>
    /// Creates an error message.
    /// </summary>
    /// <param name="requestId">The id of the answered request.</param>
    /// <param name="errorMessage">Description of the error.</param>
    /// <param name="methodNotFound">True if the callee has no matching method; false if the method failed.</param>
    public RpcErrorResponse(long requestId, string errorMessage, bool methodNotFound = false)
    {
        this.requestId = requestId;
        this.errorMessage = errorMessage;
        this.methodNotFound = methodNotFound;
    }

    /// <inheritdoc/>
    [JsonIgnore]
    public long RequestId => requestId;

    /// <summary>Description of the error.</summary>
    [JsonIgnore]
    public string ErrorMessage => errorMessage;

    /// <summary>True if the callee has no matching method; false if the method failed.</summary>
    [JsonIgnore]
    public bool MethodNotFound => methodNotFound;

    /// <inheritdoc/>
    public string ResultToJson() => JsonHelper.DefaultSerializer.Serialize(errorMessage);
}

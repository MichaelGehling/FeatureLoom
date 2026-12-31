namespace FeatureLoom.MessageFlow;

/// <summary>
/// A remote procedure call message, independent of its parameter and result types.
/// </summary>
public interface IRpcRequest
{
    /// <summary>Correlates the responses with the request.</summary>
    long RequestId { get; }

    /// <summary>Name of the called method.</summary>
    string Method { get; }

    /// <summary>True if the caller doesn't expect any response, not even an error.</summary>
    bool NoResponse { get; }
}

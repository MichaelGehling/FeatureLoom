namespace FeatureLoom.MessageFlow;

/// <summary>
/// The answer to a remote procedure call, independent of its result type.
/// </summary>
public interface IRpcResponse
{
    /// <summary>The id of the answered <see cref="IRpcRequest"/>.</summary>
    long RequestId { get; }

    /// <summary>Serializes the result (or the error message) with <see cref="Serialization.JsonHelper.DefaultSerializer"/>.</summary>
    /// <returns>The result as JSON.</returns>
    string ResultToJson();
}

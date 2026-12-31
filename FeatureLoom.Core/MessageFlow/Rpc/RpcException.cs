using System;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Thrown by a remote procedure call that was answered with an error, i.e. the called method failed or no matching method is registered.
/// A call without any answer is canceled after its timeout instead.
/// </summary>
public class RpcException : Exception
{
    /// <summary>
    /// Creates the exception for a failed call.
    /// </summary>
    /// <param name="message">The error description, usually provided by the callee.</param>
    /// <param name="methodNotFound">True if no callee has a method with the called name and matching parameter and result types.</param>
    public RpcException(string message, bool methodNotFound = false) : base(message)
    {
        MethodNotFound = methodNotFound;
    }

    /// <summary>
    /// True if no callee has a method with the called name and matching parameter and result types;
    /// false if the method was executed, but failed.
    /// </summary>
    public bool MethodNotFound { get; }
}

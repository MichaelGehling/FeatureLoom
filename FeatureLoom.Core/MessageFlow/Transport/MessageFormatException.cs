using System;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// A single message can't be converted from or to its transport format. Other messages of the same stream aren't affected.
/// </summary>
public sealed class MessageFormatException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">Describes the problem.</param>
    /// <param name="innerException">The cause, if there is one.</param>
    public MessageFormatException(string message, Exception innerException = null) : base(message, innerException)
    {
    }
}

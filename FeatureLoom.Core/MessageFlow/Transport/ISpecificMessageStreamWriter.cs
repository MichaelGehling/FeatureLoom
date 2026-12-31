using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Writes the content of messages in one format. Used by <see cref="VariantStreamWriter"/>.
/// </summary>
/// <remarks>An instance isn't used concurrently.</remarks>
public interface ISpecificMessageStreamWriter : IDisposable
{
    /// <summary>
    /// Checks if this writer supports the message.
    /// </summary>
    /// <typeparam name="T">The static type of the message.</typeparam>
    /// <param name="message">The message to write.</param>
    /// <param name="typeInfo">
    /// Names the format, so the remote side can select the matching <see cref="ISpecificMessageStreamReader"/>. Up to 255 bytes.
    /// If it is empty or null, the remote side receives the content as a byte array.
    /// </param>
    /// <returns>True if the writer can write the message.</returns>
    bool CanWrite<T>(T message, out byte[] typeInfo);

    /// <summary>
    /// Writes the content of the message.
    /// </summary>
    /// <typeparam name="T">The static type of the message.</typeparam>
    /// <param name="message">The message to write.</param>
    /// <param name="stream">Collects the content. If the method fails, the content is discarded and the message isn't sent.</param>
    /// <param name="cancellationToken">Cancels writing.</param>
    /// <returns>A task that completes when the content was written.</returns>
    Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken);
}

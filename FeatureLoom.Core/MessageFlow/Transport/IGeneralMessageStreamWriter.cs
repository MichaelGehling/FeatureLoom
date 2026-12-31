using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Writes messages of any kind to a stream. It defines the wire format together with an <see cref="IGeneralMessageStreamReader"/>.
/// </summary>
/// <remarks>An instance isn't used concurrently.</remarks>
public interface IGeneralMessageStreamWriter : IDisposable
{
    /// <summary>
    /// Writes a complete message and flushes the stream.
    /// </summary>
    /// <typeparam name="T">The static type of the message.</typeparam>
    /// <param name="message">The message to write.</param>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="cancellationToken">Cancels writing. The stream can't be used for further messages afterwards.</param>
    /// <returns>A task that completes when the message was written.</returns>
    /// <exception cref="MessageFormatException">The message can't be converted. Nothing was written, so further messages can follow.</exception>
    Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken);
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Reads complete messages of any kind from a stream. It defines the wire format together with an <see cref="IGeneralMessageStreamWriter"/>.
/// </summary>
/// <remarks>
/// An instance belongs to one stream, because it may buffer data that was already received. It isn't used concurrently.
/// </remarks>
public interface IGeneralMessageStreamReader : IDisposable
{
    /// <summary>
    /// Waits for the next message and reads it.
    /// </summary>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="cancellationToken">Cancels waiting and reading. The stream can't be used for further messages afterwards.</param>
    /// <returns>The message.</returns>
    /// <exception cref="MessageFormatException">This message can't be converted, but the following ones can still be read.</exception>
    /// <exception cref="InvalidDataException">The data doesn't follow the wire format. No further messages can be read.</exception>
    /// <exception cref="EndOfStreamException">The stream has ended.</exception>
    Task<object> ReadMessage(Stream stream, CancellationToken cancellationToken);
}

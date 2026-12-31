using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Reads the content of messages of one format, selected by the type info of the message. Used by <see cref="VariantStreamReader"/>.
/// </summary>
/// <remarks>An instance isn't used concurrently.</remarks>
public interface ISpecificMessageStreamReader : IDisposable
{
    /// <summary>
    /// Checks if this reader supports the format named by the type info.
    /// </summary>
    /// <param name="typeInfoBuffer">A buffer that contains the type info. It must not be modified or kept.</param>
    /// <param name="typeInfoStartIndex">The start of the type info in the buffer.</param>
    /// <param name="typeInfoLength">The length of the type info. The buffer may contain other data behind it.</param>
    /// <returns>True if the reader can read the message.</returns>
    bool CanRead(byte[] typeInfoBuffer, int typeInfoStartIndex, int typeInfoLength);

    /// <summary>
    /// Reads the content of one message.
    /// </summary>
    /// <param name="stream">Contains exactly the content of this message. It must not be used after the returned task has completed.</param>
    /// <param name="messageLength">The length of the content in bytes.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <returns>The message. If the method fails, only this message is skipped.</returns>
    Task<object> ReadMessage(Stream stream, int messageLength, CancellationToken cancellationToken);
}

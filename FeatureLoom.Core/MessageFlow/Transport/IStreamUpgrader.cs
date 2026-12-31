using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Wraps the stream of a new connection into another stream before messages are exchanged, e.g. for encryption.
/// </summary>
public interface IStreamUpgrader
{
    /// <summary>
    /// Wraps the stream. The returned stream owns the passed one. If the upgrade fails, an exception is thrown and the connection is closed.
    /// </summary>
    /// <param name="stream">The stream of the connection.</param>
    /// <param name="cancellationToken">
    /// Cancelled if the connection is closed or the upgrade takes too long. The connection is closed in this case,
    /// so pending operations on the stream fail also on platforms where they don't support cancellation.
    /// </param>
    /// <returns>The stream that is used for the messages.</returns>
    Task<Stream> UpgradeAsync(Stream stream, CancellationToken cancellationToken);
}

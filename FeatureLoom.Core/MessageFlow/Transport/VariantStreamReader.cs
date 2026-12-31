using FeatureLoom.Extensions;
using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Reads the frames of <see cref="VariantStreamWriter"/> and lets the <see cref="ISpecificMessageStreamReader"/> that matches the frame's
/// type info read the message.
/// </summary>
/// <remarks>
/// <para>
/// Frame: optional start marker, <c>0xFE</c>, version <c>0x01</c>, length of the type info (1 byte), type info,
/// length of the content (4 bytes, little endian), content.
/// </para>
/// <para>
/// The content of a frame without type info is returned as byte array.
/// </para>
/// </remarks>
public sealed class VariantStreamReader : IGeneralMessageStreamReader
{
    internal const byte FrameMagic = 0xFE;
    internal const byte FrameVersion = 1;
    internal const int MaxRetainedBufferSize = 1024 * 1024;

    /// <summary>
    /// Settings of a <see cref="VariantStreamReader"/>.
    /// </summary>
    public class Settings
    {
        /// <summary>
        /// Optional text in front of each frame. Everything before it is skipped. It must be the same as in <see cref="VariantStreamWriter.Settings.headerStartMarker"/>.
        /// </summary>
        public string headerStartMarker = "";

        /// <summary>
        /// Initial size of the receive buffer in bytes. The buffer grows with the received messages.
        /// </summary>
        public int initialBufferSize = 16 * 1024;

        /// <summary>
        /// Frames that announce a longer content are rejected with an <see cref="InvalidDataException"/> to protect against memory exhaustion.
        /// </summary>
        public int maxMessageLength = 64 * 1024 * 1024;
    }

    private readonly ISpecificMessageStreamReader[] readers;
    private readonly int initialBufferSize;
    private readonly int maxMessageLength;
    private readonly byte[] startMarker;
    private readonly int[] startMarkerFallback;

    // The unread data is located between start and end.
    private byte[] buffer;
    private int start = 0;
    private int end = 0;

    /// <summary>
    /// Creates a reader.
    /// </summary>
    /// <param name="settings">The settings or null for the default settings.</param>
    /// <param name="readers">The readers for the supported formats. The first one that supports a message is used.</param>
    public VariantStreamReader(Settings settings = null, params ISpecificMessageStreamReader[] readers)
    {
        settings ??= new Settings();
        this.readers = readers ?? Array.Empty<ISpecificMessageStreamReader>();
        initialBufferSize = Math.Max(settings.initialBufferSize, 1);
        maxMessageLength = settings.maxMessageLength;
        startMarker = (settings.headerStartMarker ?? "").ToByteArray();
        startMarkerFallback = CreateFallbackTable(startMarker);
        buffer = new byte[initialBufferSize];
    }

    /// <inheritdoc/>
    public async Task<object> ReadMessage(Stream stream, CancellationToken cancellationToken)
    {
        if (startMarker.Length > 0) await SkipStartMarker(stream, cancellationToken).ConfiguredAwait();

        await EnsureAvailable(stream, 3, cancellationToken).ConfiguredAwait();
        if (buffer[start] != FrameMagic) throw new InvalidDataException("The received data isn't a message frame.");
        if (buffer[start + 1] != FrameVersion) throw new InvalidDataException($"Version {buffer[start + 1]} of the message frame isn't supported.");
        int typeInfoLength = buffer[start + 2];
        start += 3;

        await EnsureAvailable(stream, typeInfoLength + sizeof(int), cancellationToken).ConfiguredAwait();
        var reader = FindMessageReader(typeInfoLength);
        string unknownTypeInfo = reader == null && typeInfoLength > 0 ? BitConverter.ToString(buffer, start, typeInfoLength) : null;
        start += typeInfoLength;
        int messageLength = buffer[start] | buffer[start + 1] << 8 | buffer[start + 2] << 16 | buffer[start + 3] << 24;
        start += sizeof(int);
        if (messageLength < 0 || messageLength > maxMessageLength)
        {
            throw new InvalidDataException($"Invalid message length {messageLength} (allowed: 0 to {maxMessageLength}).");
        }

        await EnsureAvailable(stream, messageLength, cancellationToken).ConfiguredAwait();
        int messageStart = start;
        // The frame is consumed before its content is read, so a failing reader doesn't affect the next frame.
        start += messageLength;
        try
        {
            if (unknownTypeInfo != null) throw new MessageFormatException($"No reader supports the type info {unknownTypeInfo}.");
            if (reader == null) return buffer.CopySection(messageStart, messageLength);

            using var messageStream = new MemoryStream(buffer, messageStart, messageLength, false);
            return await reader.ReadMessage(messageStream, messageLength, cancellationToken).ConfiguredAwait();
        }
        catch (Exception e) when (!(e is MessageFormatException) && !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            throw new MessageFormatException("The content of the message can't be read.", e);
        }
        finally
        {
            ReleaseOversizedBuffer();
        }
    }

    private ISpecificMessageStreamReader FindMessageReader(int typeInfoLength)
    {
        if (typeInfoLength == 0) return null;
        foreach (var reader in readers)
        {
            if (reader.CanRead(buffer, start, typeInfoLength)) return reader;
        }
        return null;
    }

    private async Task SkipStartMarker(Stream stream, CancellationToken cancellationToken)
    {
        int matched = 0;
        while (matched < startMarker.Length)
        {
            await EnsureAvailable(stream, 1, cancellationToken).ConfiguredAwait();
            byte next = buffer[start++];
            while (matched > 0 && next != startMarker[matched]) matched = startMarkerFallback[matched - 1];
            if (next == startMarker[matched]) matched++;
        }
    }

    /// <summary>
    /// Failure function of the Knuth-Morris-Pratt search: the length of the longest proper prefix that is also a suffix of the first i+1 bytes.
    /// </summary>
    private static int[] CreateFallbackTable(byte[] marker)
    {
        var table = new int[marker.Length];
        int matched = 0;
        for (int i = 1; i < marker.Length; i++)
        {
            while (matched > 0 && marker[i] != marker[matched]) matched = table[matched - 1];
            if (marker[i] == marker[matched]) matched++;
            table[i] = matched;
        }
        return table;
    }

    /// <summary>
    /// Reads from the stream until at least <paramref name="size"/> unread bytes are buffered.
    /// </summary>
    private async Task EnsureAvailable(Stream stream, int size, CancellationToken cancellationToken)
    {
        while (end - start < size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureFreeCapacity(size);
            int numBytes = await stream.ReadAsync(buffer, end, buffer.Length - end, cancellationToken).ConfiguredAwait();
            if (numBytes <= 0) throw new EndOfStreamException("The stream was closed by the remote side.");
            end += numBytes;
        }
    }

    private void EnsureFreeCapacity(int size)
    {
        if (start == end) start = end = 0;
        if (buffer.Length - start >= size && end < buffer.Length) return;

        if (start > 0)
        {
            Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
            end -= start;
            start = 0;
        }

        // The buffer only grows if it is full, so memory is allocated for received data, not for the announced length.
        if (end == buffer.Length)
        {
            int newSize = (int)Math.Min(buffer.Length * 2L, size);
            Array.Resize(ref buffer, newSize);
        }
    }

    private void ReleaseOversizedBuffer()
    {
        if (buffer.Length <= MaxRetainedBufferSize || buffer.Length <= initialBufferSize || end - start > initialBufferSize) return;

        var newBuffer = new byte[initialBufferSize];
        Buffer.BlockCopy(buffer, start, newBuffer, 0, end - start);
        end -= start;
        start = 0;
        buffer = newBuffer;
    }

    /// <summary>
    /// Disposes the specific readers.
    /// </summary>
    public void Dispose()
    {
        foreach (var reader in readers) reader.Dispose();
    }
}

using FeatureLoom.Extensions;
using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow.Transport;

/// <summary>
/// Writes messages as frames. The content is written by the first <see cref="ISpecificMessageStreamWriter"/> that supports the message.
/// The frame format is described at <see cref="VariantStreamReader"/>.
/// </summary>
public sealed class VariantStreamWriter : IGeneralMessageStreamWriter
{
    /// <summary>
    /// Settings of a <see cref="VariantStreamWriter"/>.
    /// </summary>
    public class Settings
    {
        /// <summary>
        /// Optional text in front of each frame. It must be the same as in <see cref="VariantStreamReader.Settings.headerStartMarker"/>.
        /// </summary>
        public string headerStartMarker = "";

        /// <summary>
        /// Messages with a longer content are rejected with a <see cref="MessageFormatException"/>, because the remote side would close the connection.
        /// </summary>
        public int maxMessageLength = 64 * 1024 * 1024;
    }

    private readonly ISpecificMessageStreamWriter[] writers;
    private readonly int maxMessageLength;
    private readonly byte[] startMarker;
    private readonly MemoryStream frame = new MemoryStream();

    /// <summary>
    /// Creates a writer.
    /// </summary>
    /// <param name="settings">The settings or null for the default settings.</param>
    /// <param name="writers">The writers for the supported formats. The first one that supports a message is used.</param>
    public VariantStreamWriter(Settings settings = null, params ISpecificMessageStreamWriter[] writers)
    {
        settings ??= new Settings();
        this.writers = writers ?? Array.Empty<ISpecificMessageStreamWriter>();
        maxMessageLength = settings.maxMessageLength;
        startMarker = (settings.headerStartMarker ?? "").ToByteArray();
    }

    /// <inheritdoc/>
    public async Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            await CreateFrame(message, cancellationToken).ConfiguredAwait();
            await stream.WriteAsync(frame.GetBuffer(), 0, (int)frame.Length, cancellationToken).ConfiguredAwait();
            await stream.FlushAsync(cancellationToken).ConfiguredAwait();
        }
        finally
        {
            frame.SetLength(0);
            if (frame.Capacity > VariantStreamReader.MaxRetainedBufferSize) frame.Capacity = 0;
        }
    }

    private async Task CreateFrame<T>(T message, CancellationToken cancellationToken)
    {
        try
        {
            var writer = FindMessageWriter(message, out byte[] typeInfo);

            frame.Write(startMarker, 0, startMarker.Length);
            frame.WriteByte(VariantStreamReader.FrameMagic);
            frame.WriteByte(VariantStreamReader.FrameVersion);
            frame.WriteByte((byte)typeInfo.Length);
            frame.Write(typeInfo, 0, typeInfo.Length);
            // The length is filled in when the content is known.
            int lengthPosition = (int)frame.Position;
            for (int i = 0; i < sizeof(int); i++) frame.WriteByte(0);

            int contentPosition = (int)frame.Position;
            await writer.WriteMessage(message, frame, cancellationToken).ConfiguredAwait();
            long length = frame.Length - contentPosition;
            if (length > maxMessageLength) throw new MessageFormatException($"The message is too long ({length} bytes, allowed: {maxMessageLength}).");

            byte[] buffer = frame.GetBuffer();
            for (int i = 0; i < sizeof(int); i++) buffer[lengthPosition + i] = (byte)(length >> (8 * i));
        }
        catch (Exception e) when (!(e is MessageFormatException) && !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            throw new MessageFormatException($"The message of type {message?.GetType()} can't be written.", e);
        }
    }

    private ISpecificMessageStreamWriter FindMessageWriter<T>(T message, out byte[] typeInfo)
    {
        foreach (var writer in writers)
        {
            if (!writer.CanWrite(message, out typeInfo)) continue;

            typeInfo ??= Array.Empty<byte>();
            if (typeInfo.Length > byte.MaxValue) throw new MessageFormatException($"The type info is longer than {byte.MaxValue} bytes.");
            return writer;
        }
        throw new MessageFormatException($"No writer supports the message type {message?.GetType()}.");
    }

    /// <summary>
    /// Disposes the specific writers.
    /// </summary>
    public void Dispose()
    {
        foreach (var writer in writers) writer.Dispose();
        frame.Dispose();
    }
}

using FeatureLoom.Collections;
using System;
using System.IO;
using System.Text;

namespace FeatureLoom.Serialization;

/// <summary>
/// A write-only stream that Base64-encodes all written bytes into an underlying stream.
/// <see cref="Flush"/> only writes complete quartets; the final (padded) quartet is written by
/// <see cref="FlushFinalBlock"/> or when the stream is disposed.
/// </summary>
public class Base64EncodingStream : Stream
{
    private readonly Stream _outputStream;
    private readonly byte[] _inputBuffer = new byte[3]; // Buffer for input bytes (3 bytes = 4 Base64 chars)
    private int _inputBufferIndex = 0;

    private readonly byte[] _outputBuffer;
    private int _outputBufferIndex = 0;

    private bool _propagateFlush;
    private bool _propagateDispose;
    private bool _disposed;

    private static readonly byte[] Base64Chars = System.Text.Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/");

    /// <summary>
    /// Creates an encoding stream.
    /// </summary>
    /// <param name="outputStream">The stream receiving the Base64 text.</param>
    /// <param name="bufferSize">The size of the internal output buffer (minimum 4).</param>
    /// <param name="propagateFlush">If true, flushing this stream also flushes <paramref name="outputStream"/>.</param>
    /// <param name="propagateDispose">If true, disposing this stream also disposes <paramref name="outputStream"/>.</param>
    public Base64EncodingStream(Stream outputStream, int bufferSize = 4096, bool propagateFlush = true, bool propagateDispose = true)
    {
        _outputStream = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        if (bufferSize < 4) bufferSize = 4;
        _outputBuffer = new byte[bufferSize];
        _propagateFlush = propagateFlush;
        _propagateDispose = propagateDispose;
    }

    /// <inheritdoc/>
    /// <remarks>Always false.</remarks>
    public override bool CanRead => false; // This stream only supports writing (encoding)
    /// <inheritdoc/>
    /// <remarks>Always false.</remarks>
    public override bool CanSeek => false;
    /// <inheritdoc/>
    /// <remarks>Always true.</remarks>
    public override bool CanWrite => true;
    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public override long Length => throw new NotSupportedException();
    /// <inheritdoc/>
    /// <remarks>Not supported: getting or setting always throws <see cref="NotSupportedException"/>.</remarks>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    // Write the Base64-encoded data in chunks to the output buffer and flush it when full
    /// <inheritdoc/>
    /// <remarks>
    /// Encodes the bytes into the internal output buffer, which is written to the underlying stream when full.
    /// Up to two trailing bytes stay pending until more data is written or <see cref="FlushFinalBlock"/> is called.
    /// </remarks>
    public override void Write(byte[] buffer, int offset, int count)
    {        
        int inputPos = offset;
        int maxInputPos = inputPos + count - 1;

        // Step 1: Fill remaining input buffer if partially full
        while (_inputBufferIndex > 0 && inputPos <= maxInputPos)
        {
            _inputBuffer[_inputBufferIndex++] = buffer[inputPos++];
            if (_inputBufferIndex == 3)
            {
                WriteBufferedBytesToBase64();
                _inputBufferIndex = 0;
            }
        }

        // Step 2: Process full chunks of 3 bytes directly (current byte + 2)
        while (inputPos + 2 <= maxInputPos)
        {            
            _inputBuffer[0] = buffer[inputPos++];
            _inputBuffer[1] = buffer[inputPos++];
            _inputBuffer[2] = buffer[inputPos++];
            _inputBufferIndex = 3;
            WriteBufferedBytesToBase64();
            _inputBufferIndex = 0;
        }

        // Step 3: Handle any remaining bytes (less than 3)
        while (inputPos <= maxInputPos)
        {
            _inputBuffer[_inputBufferIndex++] = buffer[inputPos++];
        }
    }

    private void WriteBufferedBytesToBase64()
    {
        // If the output buffer can't take another quartet, write it to the underlying stream
        if (_outputBufferIndex + 4 > _outputBuffer.Length)
        {
            _outputStream.Write(_outputBuffer, 0, _outputBufferIndex);
            _outputBufferIndex = 0;
        }

        int bufferValue = (_inputBuffer[0] << 16) & 0xFFFFFF;
        bufferValue |= (_inputBuffer[1] << 8);
        bufferValue |= _inputBuffer[2];

        // Encode 3 bytes into 4 Base64 bytes
        _outputBuffer[_outputBufferIndex++] = Base64Chars[(bufferValue >> 18) & 0x3F];
        _outputBuffer[_outputBufferIndex++] = Base64Chars[(bufferValue >> 12) & 0x3F];
        _outputBuffer[_outputBufferIndex++] = Base64Chars[(bufferValue >> 6) & 0x3F];
        _outputBuffer[_outputBufferIndex++] = Base64Chars[bufferValue & 0x3F];        
    }

    private void WriteRemainingBufferedBytesToBase64()
    {
        // If the output buffer can't take another quartet, write it to the underlying stream
        if (_outputBufferIndex + 4 > _outputBuffer.Length)
        {
            _outputStream.Write(_outputBuffer, 0, _outputBufferIndex);
            _outputBufferIndex = 0;
        }

        int bufferValue = (_inputBuffer[0] << 16) & 0xFFFFFF;
        if (_inputBufferIndex > 1) bufferValue |= (_inputBuffer[1] << 8);
        if (_inputBufferIndex > 2) bufferValue |= _inputBuffer[2];

        // Encode 3 bytes into 4 Base64 bytes
        _outputBuffer[_outputBufferIndex++] = Base64Chars[(bufferValue >> 18) & 0x3F];
        _outputBuffer[_outputBufferIndex++] = Base64Chars[(bufferValue >> 12) & 0x3F];
        _outputBuffer[_outputBufferIndex++] = _inputBufferIndex > 1 ? Base64Chars[(bufferValue >> 6) & 0x3F] : (byte)'=';
        _outputBuffer[_outputBufferIndex++] = _inputBufferIndex > 2 ? Base64Chars[bufferValue & 0x3F] : (byte)'=';
    }

    /// <summary>
    /// Writes all complete quartets to the underlying stream. Up to two pending input bytes stay buffered,
    /// because padding them now would corrupt the output if more data follows. Use <see cref="FlushFinalBlock"/> to finish the output.
    /// </summary>
    public override void Flush()
    {
        if (_outputBufferIndex > 0)
        {
            _outputStream.Write(_outputBuffer, 0, _outputBufferIndex);
            _outputBufferIndex = 0;
        }

        if (_propagateFlush) _outputStream.Flush();
    }

    /// <summary>
    /// Encodes the pending input bytes including padding and flushes. Call it after the last write;
    /// further writes would start a new Base64 block. Disposing the stream calls it automatically.
    /// </summary>
    public void FlushFinalBlock()
    {
        if (_inputBufferIndex > 0)
        {
            // Encode any remaining bytes in the input buffer
            WriteRemainingBufferedBytesToBase64();
            _inputBufferIndex = 0;
        }

        Flush();
    }

    // This stream only supports writing, not reading
    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// On the first dispose, calls <see cref="FlushFinalBlock"/> and disposes the underlying stream
    /// if <c>propagateDispose</c> was set in the constructor.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            FlushFinalBlock(); // Ensure any remaining data is written including padding
            if (_propagateDispose) _outputStream.Dispose();
        }
        base.Dispose(disposing);
    }
}


using System;
using System.IO;

namespace FeatureLoom.Serialization;

/// <summary>
/// A read-only stream that decodes Base64 text read from an underlying stream.
/// Whitespace is ignored, other invalid characters cause a <see cref="FormatException"/>.
/// Unpadded input is accepted. Decoding stops after the first padded quartet; any data after it is ignored (not validated).
/// </summary>
public class Base64DecodingStream : Stream
{
    private const byte PADDING = 64;
    private const byte INVALID = 0xFF;
    private const byte WHITESPACE = 0xFE;

    private readonly Stream _inputStream;
    private readonly byte[] _inputBuffer; // Buffer for Base64 input, after validation it holds the 6-bit values
    private readonly byte[] _outputBuffer;
    private int _outputBufferCount = 0;
    private int _outputBufferIndex = 0;
    private int _inputBufferIndex = 0;
    private int _inputBufferCount = 0;
    private bool _finished = false;
    private bool _propagateDispose;

    // Mapping of Base64 characters to their corresponding 6-bit values
    private static readonly byte[] Base64Lookup = new byte[256];

    static Base64DecodingStream()
    {
        // Initialize the Base64 character lookup table
        for (int i = 0; i < Base64Lookup.Length; i++)
        {
            Base64Lookup[i] = INVALID;
        }

        const string base64Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/="; //incl. '=' for padding (value 64)

        for (int i = 0; i < base64Chars.Length; i++)
        {
            Base64Lookup[base64Chars[i]] = (byte)i;
        }

        Base64Lookup[' '] = WHITESPACE;
        Base64Lookup['\t'] = WHITESPACE;
        Base64Lookup['\r'] = WHITESPACE;
        Base64Lookup['\n'] = WHITESPACE;
    }

    /// <summary>
    /// Creates a decoding stream.
    /// </summary>
    /// <param name="inputStream">The stream providing the Base64 text.</param>
    /// <param name="bufferSize">The size of the internal buffers (minimum 4).</param>
    /// <param name="propagateDispose">If true, disposing this stream also disposes <paramref name="inputStream"/>.</param>
    public Base64DecodingStream(Stream inputStream, int bufferSize = 4096, bool propagateDispose = true)
    {
        _inputStream = inputStream ?? throw new ArgumentNullException(nameof(inputStream));
        if (bufferSize < 4) bufferSize = 4;
        _outputBuffer = new byte[bufferSize];
        _inputBuffer = new byte[bufferSize];
        _propagateDispose = propagateDispose;
    }

    /// <inheritdoc/>
    /// <remarks>Always true.</remarks>
    public override bool CanRead => true;
    /// <inheritdoc/>
    /// <remarks>Always false.</remarks>
    public override bool CanSeek => false;
    /// <inheritdoc/>
    /// <remarks>Always false.</remarks>
    public override bool CanWrite => false;
    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public override long Length => throw new NotSupportedException();
    /// <inheritdoc/>
    /// <remarks>Not supported: getting or setting always throws <see cref="NotSupportedException"/>.</remarks>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns decoded bytes. Fewer than <paramref name="count"/> bytes are only returned when the end of the Base64 data is reached;
    /// 0 indicates the end. Throws <see cref="FormatException"/> on invalid characters or padding.
    /// </remarks>
    public override int Read(byte[] buffer, int offset, int count)
    {
        int totalRead = 0;

        while (totalRead < count)
        {
            int bytesLeft = _outputBufferCount - _outputBufferIndex;

            // Fill the output buffer if it's empty
            if (bytesLeft == 0)
            {
                _outputBufferCount = 0;
                _outputBufferIndex = 0;

                if (!FillOutputBuffer()) break; // No more data to read
                bytesLeft = _outputBufferCount - _outputBufferIndex;
            }

            // Calculate how much we can read from the output buffer
            int bytesToCopy = Math.Min(count - totalRead, bytesLeft);
            Array.Copy(_outputBuffer, _outputBufferIndex, buffer, offset + totalRead, bytesToCopy);
            totalRead += bytesToCopy;
            _outputBufferIndex += bytesToCopy;
        }

        return totalRead;
    }

    /// <inheritdoc/>
    /// <remarks>Returns the next decoded byte or -1 at the end of the Base64 data.</remarks>
    public override int ReadByte()
    {
        int bytesLeft = _outputBufferCount - _outputBufferIndex;

        // Fill the output buffer if it's empty
        if (bytesLeft == 0)
        {
            _outputBufferCount = 0;
            _outputBufferIndex = 0;

            if (!FillOutputBuffer()) return -1; // No data to read
            bytesLeft = _outputBufferCount - _outputBufferIndex;
        }

        // Read a byte from the output buffer
        return _outputBuffer[_outputBufferIndex++];
    }

    private bool FillOutputBuffer()
    {
        while (!_finished)
        {
            // Leftover values (less than a quartet) from the previous read are kept at the start of the input buffer.
            int leftover = _inputBufferCount;
            int bytesRead = _inputStream.Read(_inputBuffer, leftover, _inputBuffer.Length - leftover);
            if (bytesRead == 0)
            {
                _finished = true;
                DecodeUnpaddedRest();
                break;
            }

            // Convert to 6-bit values in place (the write index never overtakes the read index).
            // An invalid character only fails if it is reached before the padding ends the data,
            // so data after the padding is ignored independent of how the source delivers it.
            int validCharCount = leftover;
            int end = leftover + bytesRead;
            int invalidChar = -1;
            for (int i = leftover; i < end; i++)
            {
                byte value = Base64Lookup[_inputBuffer[i]];
                if (value == WHITESPACE) continue;
                if (value == INVALID)
                {
                    invalidChar = _inputBuffer[i];
                    break;
                }
                _inputBuffer[validCharCount++] = value;
            }

            _inputBufferCount = validCharCount;
            _inputBufferIndex = 0;

            // Decode full sets of 4 valid Base64 characters
            while (!_finished && _inputBufferIndex + 4 <= _inputBufferCount)
            {
                DecodeInputBuffer();
            }

            if (invalidChar >= 0 && !_finished) throw new FormatException($"Invalid Base64 character (code {invalidChar}).");

            // Move remaining values to the beginning of the buffer
            int remaining = _finished ? 0 : _inputBufferCount - _inputBufferIndex;
            if (remaining > 0) Array.Copy(_inputBuffer, _inputBufferIndex, _inputBuffer, 0, remaining);
            _inputBufferCount = remaining;
            _inputBufferIndex = 0;

            if (_outputBufferCount > 0) return true;
        }

        return _outputBufferCount > 0;
    }

    private void DecodeUnpaddedRest()
    {
        int rest = _inputBufferCount;
        _inputBufferCount = 0;
        if (rest == 0) return;
        if (rest == 1) throw new FormatException("Incomplete Base64 input.");

        int value = (_inputBuffer[0] << 18) | (_inputBuffer[1] << 12);
        if (rest == 3 && _inputBuffer[2] != PADDING) value |= _inputBuffer[2] << 6;
        if (_inputBuffer[0] == PADDING || _inputBuffer[1] == PADDING) throw new FormatException("Invalid Base64 padding.");
        _outputBuffer[_outputBufferCount++] = (byte)(value >> 16);
        if (rest == 3 && _inputBuffer[2] != PADDING) _outputBuffer[_outputBufferCount++] = (byte)(value >> 8);
    }

    private void DecodeInputBuffer()
    {
        byte byte0 = _inputBuffer[_inputBufferIndex++];
        byte byte1 = _inputBuffer[_inputBufferIndex++];
        byte byte2 = _inputBuffer[_inputBufferIndex++];
        byte byte3 = _inputBuffer[_inputBufferIndex++];

        if (byte0 == PADDING || byte1 == PADDING || (byte2 == PADDING && byte3 != PADDING))
        {
            throw new FormatException("Invalid Base64 padding.");
        }

        // Calculate the number of output bytes to write
        int byteCount = 3;
        if (byte3 == PADDING)
        {
            byteCount = byte2 == PADDING ? 1 : 2;
            if (byte2 == PADDING) byte2 = 0;
            byte3 = 0;
            // Padding marks the end of the encoded data
            _finished = true;
        }

        int bufferValue = (byte0 << 18) |
                          (byte1 << 12) |
                          (byte2 << 6) |
                          (byte3);

        _outputBuffer[_outputBufferCount++] = (byte)((bufferValue >> 16) & 0xFF);
        if (byteCount > 1) _outputBuffer[_outputBufferCount++] = (byte)((bufferValue >> 8) & 0xFF);
        if (byteCount > 2) _outputBuffer[_outputBufferCount++] = (byte)(bufferValue & 0xFF);
    }

    /// <inheritdoc/>
    /// <remarks>Does nothing, as this stream is read-only.</remarks>
    public override void Flush()
    {
        // No implementation needed for a decoding stream
    }

    /// <inheritdoc/>
    /// <remarks>Disposes the underlying input stream if <c>propagateDispose</c> was set in the constructor.</remarks>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_propagateDispose) _inputStream.Dispose();
        }
        base.Dispose(disposing);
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
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }
}


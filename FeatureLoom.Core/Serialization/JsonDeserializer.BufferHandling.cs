using FeatureLoom.Synchronization;
using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Text;

namespace FeatureLoom.Serialization;

public sealed partial class JsonDeserializer
{
    /// <summary>
    /// Returns a diagnostic snippet of the buffered data around the current read position (e.g. to inspect a parsing error).
    /// </summary>
    /// <param name="before">Maximum number of bytes before the current position.</param>
    /// <param name="after">Maximum number of bytes after the current position.</param>
    /// <remarks>Only already buffered data is shown. Does not take the deserializer lock.</remarks>
    public string ShowBufferAroundCurrentPosition(int before = 100, int after = 50) => buffer.ShowBufferAroundCurrentPosition(before, after);

    /// <summary>
    /// Advances the data source to the next occurrence of <paramref name="delimiter"/> (UTF-8 encoded),
    /// reading further stream data as needed; delimiters split across chunk boundaries are found, too.
    /// </summary>
    /// <param name="delimiter">The delimiter to search. If null or empty, nothing is skipped.</param>
    /// <param name="alsoSkipDelimiter">True to position behind the delimiter, false to position on its first byte.</param>
    /// <param name="found">True if the delimiter was found; false if the data ended before (the data is consumed) or an error occurred (it is logged).</param>
    public void SkipBufferUntil(string delimiter, bool alsoSkipDelimiter, out bool found)
    {
        found = false;
        if (delimiter.EmptyOrNull()) return;

        serializerLock.Enter();
        try
        {
            buffer.ValueBuffered = false;
            SkipBufferUntilUnlocked(Encoding.UTF8.GetBytes(delimiter), alsoSkipDelimiter, out found);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// JSON Lines recovery after a failed deserialization (caller must hold the lock).
    /// Rewinds to the start of the failed value before searching the line feed: a parser that
    /// already read into the next line must not cause that line to be skipped, too.
    /// Leading whitespace is skipped first, because it usually is the previous line's terminator.
    /// Stops at the line feed instead of behind it: if it is the last buffered byte, moving on would wait for the next line.
    /// </summary>
    private void SkipFailedJsonLineUnlocked()
    {
        buffer.RewindToValueStart();
        if (!buffer.TrySkipBufferedWhiteSpaces()) return;
        while (!buffer.TryMoveToLineFeed())
        {
            if (!buffer.TryReadFromStream()) return;
        }
    }

    private void SkipBufferUntilUnlocked(ByteSegment delimiterBytes, bool alsoSkipDelimiter, out bool found)
    {
        found = false;
        try
        {
            if (buffer.CountRemainingBytes < delimiterBytes.Count)
            {
                if (buffer.CountSizeLeft == 0) buffer.ResetBuffer(true, false);
                buffer.TryReadFromStream();
            }
            do
            {
                if (!buffer.TryEnsureBuffered(1)) break; // ensure GetRemainingBytes has data
                ByteSegment bufferBytes = buffer.GetRemainingBytes();
                if (bufferBytes.TryFindIndex(delimiterBytes, out int index))
                {
                    found = true;
                    int bytesToSkip = index + (alsoSkipDelimiter ? delimiterBytes.Count : 0);
                    if (buffer.CountRemainingBytes == bytesToSkip)
                    {
                        //If the delimiter ends exactly at the end of the buffer, the last char will remain in the buffer

                        buffer.TrySkipBytes(1);
                        bytesToSkip--;
                        buffer.ResetBufferAfterFullSkip();
                        buffer.TryReadFromStream();
                    }
                    buffer.TrySkipBytes(bytesToSkip);
                    buffer.ResetAfterReading();
                    return;
                }
                buffer.TrySkipBytes(bufferBytes.Count - delimiterBytes.Count); //Ensure to keep the last chars for the case that the delimiter was split
                buffer.ResetBufferAfterFullSkip();
            }
            while (buffer.TryReadFromStream());
        }
        catch (Exception ex)
        {
            OptLog.ERROR()?.Build("Error occurred on skipping buffer.", ex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private UndoReadHandle CreateUndoReadHandle(bool initUndo = true) => new UndoReadHandle(this, initUndo);

    /// <summary>
    /// Checks whether any non-whitespace data is left in the buffer or the stream.
    /// Blocks while waiting for stream data.
    /// </summary>
    /// <param name="ensureFullValue">
    /// If true, additionally reads until the complete next value (or JSON Lines record) is buffered
    /// or the stream has ended. Reaching the stream end still returns true, because data is left:
    /// either a valid value that can only be recognized as complete by the stream end (e.g. a trailing
    /// root number), or a truncated value, which the following <c>TryDeserialize</c> call reports as failure.
    /// Mainly for symmetry with <see cref="IsAnyDataLeftAsync(bool)"/>; the benefit is lower here,
    /// because the synchronous parser reads on demand anyway.
    /// </param>
    /// <returns>True if non-whitespace data is left, regardless of whether it forms a valid value.</returns>
    public bool IsAnyDataLeft(bool ensureFullValue = false)
    {
        serializerLock.Enter();
        try
        {
            if (!IsAnyDataLeftUnlocked()) return false;
            if (ensureFullValue)
            {
                while (!IsFullValueBufferedUnlocked())
                {
                    // The value is too large: the following deserialization reports it.
                    if (!buffer.EnsureFreeSpaceForLine()) break;
                    // Stream ended: data is still left (trailing root primitive or truncated value),
                    // so return true and let the parser either read it or report the error.
                    if (!buffer.TryReadFromStream()) break;
                }
            }
            return true;
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    static readonly Task<bool> trueResultTask = Task.FromResult(true);

    /// <summary>
    /// Asynchronously checks whether any non-whitespace data is left in the buffer or the stream.
    /// Waits for stream data without blocking a thread.
    /// </summary>
    /// <param name="ensureFullValue">
    /// If true, additionally waits until the complete next value (or JSON Lines record) is buffered
    /// or the stream has ended, so a following synchronous <c>TryDeserialize</c> call does not block on stream I/O.
    /// Reaching the stream end still returns true, because data is left: either a valid value that can only be
    /// recognized as complete by the stream end (e.g. a trailing root number), or a truncated value,
    /// which the following <c>TryDeserialize</c> call reports as failure.
    /// The same applies to a value that is larger than <see cref="Settings.maxBufferSize"/>.
    /// Recommended pattern: <c>while (await IsAnyDataLeftAsync(true)) TryDeserialize(out item);</c>.
    /// </param>
    /// <returns>True if non-whitespace data is left, regardless of whether it forms a valid value.</returns>
    public Task<bool> IsAnyDataLeftAsync(bool ensureFullValue = false)
    {
        // Fast path: value start (and optionally the full value) is already buffered, so complete synchronously.
        // Otherwise the held lock is handed over to the slow path, so it is only acquired once.
        serializerLock.Enter();
        try
        {
            if (ensureFullValue ? IsFullValueBufferedUnlocked() : buffer.TrySkipBufferedWhiteSpaces())
            {
                serializerLock.Exit();
                return trueResultTask;
            }
        }
        catch
        {
            serializerLock.Exit();
            throw;
        }
        return IsAnyDataLeftSlowAsync(ensureFullValue);
    }

    /// <summary>
    /// Checks without any I/O whether the complete next value is buffered.
    /// Skips buffered whitespace first, so the scan starts at the actual value start.
    /// Must only be called between root values.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsFullValueBufferedUnlocked()
    {
        if (!buffer.TrySkipBufferedWhiteSpaces()) return false;
        bool complete;
        if (settings.jsonLines) complete = buffer.IsLineFeedBuffered();
        else
        {
            buffer.BeginValueScan();
            complete = buffer.IsValueComplete();
        }
        buffer.ValueBuffered = complete;
        return complete;
    }

    // Expects the serializer lock to be held by the caller (see IsAnyDataLeftAsync) and releases it.
    private async Task<bool> IsAnyDataLeftSlowAsync(bool ensureFullValue)
    {
        // The lock must be held until the await completes, so this needs its own async method.
        try
        {
            buffer.ReadAheadEnabled = true;
            return await WaitForValueStartUnlockedAsync(ensureFullValue).ConfiguredAwait();
        }
        finally
        {
            buffer.ReadAheadEnabled = false;
            buffer.ScanLineFeeds = false;
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Asynchronously waits until the start of the next value is buffered, so that parsing does not
    /// block at the beginning of a value (e.g. waiting for the next JSON Lines record).
    /// For JSON Lines it additionally waits until the terminating line feed is buffered, so the
    /// complete record is available and the parser never blocks (the buffer grows up front if needed).
    /// Starts a background read-ahead afterwards. Returns false if the source has no further data.
    /// </summary>
    private async Task<bool> WaitForValueStartUnlockedAsync(bool ensureFullValue)
    {
        while (!buffer.TrySkipBufferedWhiteSpaces())
        {
            if (!await buffer.TryReadFromStreamAsync().ConfiguredAwait()) return false;
        }

        if (!ensureFullValue) { }
        else if (settings.jsonLines)
        {
            buffer.ScanLineFeeds = true;
            bool complete;
            while (!(complete = buffer.IsLineFeedBuffered()))
            {
                // The record is too large: the following deserialization reports it.
                if (!buffer.EnsureFreeSpaceForLine()) break;
                // End of stream: the last record has no terminator, the parser handles the rest.
                if (!await buffer.TryReadFromStreamAsync().ConfiguredAwait()) break;
            }
            buffer.ValueBuffered = complete;
        }
        else
        {
            // Same idea for any other input: a structural scan detects the end of the root value.
            buffer.BeginValueScan();
            bool complete;
            while (!(complete = buffer.IsValueComplete()))
            {
                if (!buffer.EnsureFreeSpaceForLine()) break;
                if (!await buffer.TryReadFromStreamAsync().ConfiguredAwait()) break;
            }
            buffer.ValueBuffered = complete;
        }

        buffer.StartReadAhead();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsAnyDataLeftUnlocked()
    {
        while (!buffer.TrySkipBufferedWhiteSpaces())
        {
            if (!buffer.TryReadFromStream()) return false;
        }
        return true;
    }



    /// <summary>
    /// Sets a stream as data source for subsequent source-less <c>TryDeserialize</c>/<c>TryPopulate</c> calls.
    /// Setting the same stream again keeps already buffered data (unless the stream was repositioned), so values can be read continuously.
    /// </summary>
    /// <param name="stream">The stream providing UTF-8 encoded JSON. It is not disposed by the deserializer.</param>
    public void SetDataSource(Stream stream)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(stream);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Like <see cref="SetDataSource(Stream)"/>, but asynchronous reads can be cancelled. After the cancellation, the stream
    /// appears to have ended.
    /// </summary>
    internal void SetDataSource(Stream stream, CancellationToken cancellationToken)
    {
        serializerLock.Enter();
        try
        {
            buffer.SetSource(stream, cancellationToken);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// The reason why the last read from the stream failed, or null. A failed read is treated like the end of the stream,
    /// so this allows to distinguish both. Also set if the last value was larger than <see cref="MaxBufferSize"/>, until more
    /// data is read.
    /// </summary>
    internal Exception StreamReadException => buffer.ReadException;

    /// <summary>
    /// Changes <see cref="Settings.maxBufferSize"/>. Must only be called between two values.
    /// </summary>
    internal int MaxBufferSize
    {
        get => buffer.MaxSize;
        set => buffer.MaxSize = value;
    }

    /// <summary>
    /// Sets a JSON string as data source for subsequent source-less <c>TryDeserialize</c>/<c>TryPopulate</c> calls.
    /// The string is encoded into the internal buffer, replacing any previously buffered data.
    /// </summary>
    /// <param name="json">The JSON text.</param>
    public void SetDataSource(string json)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(json);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets UTF-8 encoded JSON as data source for subsequent source-less <c>TryDeserialize</c>/<c>TryPopulate</c> calls.
    /// The bytes are copied into the internal buffer, replacing any previously buffered data.
    /// </summary>
    /// <param name="uft8Bytes">The UTF-8 encoded JSON.</param>
    public void SetDataSource(ByteSegment uft8Bytes)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(uft8Bytes);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets a range of a UTF-8 byte array as data source for subsequent source-less <c>TryDeserialize</c>/<c>TryPopulate</c> calls.
    /// The bytes are copied into the internal buffer.
    /// </summary>
    /// <param name="utf8Bytes">The array containing UTF-8 encoded JSON.</param>
    /// <param name="offset">Start index of the JSON within <paramref name="utf8Bytes"/>.</param>
    /// <param name="count">Number of bytes to use.</param>
    public void SetDataSource(byte[] utf8Bytes, int offset, int count) => SetDataSource(new ByteSegment(utf8Bytes, offset, count));
    /// <summary>
    /// Sets a UTF-8 byte array as data source for subsequent source-less <c>TryDeserialize</c>/<c>TryPopulate</c> calls.
    /// The bytes are copied into the internal buffer.
    /// </summary>
    /// <param name="utf8Bytes">The UTF-8 encoded JSON.</param>
    public void SetDataSource(byte[] utf8Bytes) => SetDataSource(new ByteSegment(utf8Bytes));

    /// <summary>
    /// Sets a <see cref="JsonFragment"/> as data source for subsequent source-less <c>TryDeserialize</c>/<c>TryPopulate</c> calls.
    /// An empty fragment only discards the buffered data (a previously set stream remains the source).
    /// </summary>
    /// <param name="json">The JSON fragment (string or UTF-8 based).</param>
    public void SetDataSource(JsonFragment json)
    {
        serializerLock.Enter();
        try
        {
            if (json.IsString) SetDataSourceUnlocked(json.JsonString);
            else if (json.IsUtf8) SetDataSourceUnlocked(json.JsonUtf8);
            else buffer.ResetBuffer(false, false);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    private void SetDataSourceUnlocked(Stream stream) => buffer.SetSource(stream);
    private void SetDataSourceUnlocked(string json) => buffer.SetSource(json);
    private void SetDataSourceUnlocked(ByteSegment jsonBytes) => buffer.SetSource(jsonBytes);
}

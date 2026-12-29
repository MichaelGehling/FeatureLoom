using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Helpers for reading streams and creating streams from strings.
    /// </summary>
    public static class StreamExtensions
    {
        /// <summary>
        /// Reads all remaining characters of the stream. The stream is not closed.
        /// </summary>
        /// <remarks>A byte order mark at the current position overrides <paramref name="encoding"/>.</remarks>
        /// <param name="stream">The stream to read from its current position.</param>
        /// <param name="encoding">The encoding; UTF-8 if null.</param>
        /// <returns>The decoded text.</returns>
        public static string ReadToString(this Stream stream, Encoding encoding = null)
        {
            StreamReader reader = new StreamReader(stream, encoding ?? Encoding.UTF8);
            return reader.ReadToEnd();
        }

        /// <summary>
        /// Asynchronously reads all remaining characters of the stream. The stream is not closed.
        /// </summary>
        /// <remarks>A byte order mark at the current position overrides <paramref name="encoding"/>.</remarks>
        /// <param name="stream">The stream to read from its current position.</param>
        /// <param name="encoding">The encoding; UTF-8 if null.</param>
        /// <returns>The decoded text.</returns>
        public static Task<string> ReadToStringAsync(this Stream stream, Encoding encoding = null)
        {
            StreamReader reader = new StreamReader(stream, encoding ?? Encoding.UTF8);
            return reader.ReadToEndAsync();
        }

        /// <summary>
        /// Encodes the string into a new <see cref="MemoryStream"/> positioned at its start.
        /// </summary>
        /// <param name="str">The string to encode.</param>
        /// <param name="encoding">The encoding; UTF-8 (without byte order mark) if null.</param>
        /// <returns>A memory stream containing the encoded bytes.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is null.</exception>
        public static Stream ToStream(this string str, Encoding encoding = null)
        {
            if (encoding == null) encoding = Encoding.UTF8;
            return new MemoryStream(encoding.GetBytes(str));
        }

        /// <summary>
        /// Asynchronously reads the stream from its current position until its end. The stream is not closed.
        /// </summary>
        /// <param name="stream">The stream to read.</param>
        /// <param name="bufferSize">The size of the chunks used for reading.</param>
        /// <returns>All read bytes; an empty array if the stream was already at its end.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
        public static async Task<byte[]> ReadToByteArrayAsync(this Stream stream, int bufferSize)
        {
            if (bufferSize <= 0) throw new ArgumentOutOfRangeException(nameof(bufferSize));

            // Reads until the stream reports its end (0 bytes); a short read does not indicate the end, e.g. for network streams.
            var memoryStream = new MemoryStream();
            await stream.CopyToAsync(memoryStream, bufferSize).ConfiguredAwait();
            return memoryStream.Length == 0 ? Array.Empty<byte>() : memoryStream.ToArray();
        }

        /// <summary>
        /// Gets the number of bytes between the current position and the end of the stream's data.
        /// </summary>
        /// <param name="memoryStream">The memory stream.</param>
        /// <returns>The number of unread bytes; negative if the position was set beyond the end.</returns>
        public static int GetSizeOfLeftData(this MemoryStream memoryStream)
        {
            return (int)(memoryStream.Length - memoryStream.Position);
        }

        /// <summary>
        /// Gets the number of bytes that can be appended to the stream's data without reallocating its buffer.
        /// </summary>
        /// <param name="memoryStream">The memory stream.</param>
        /// <returns>The capacity minus the length.</returns>
        public static int GetLeftCapacity(this MemoryStream memoryStream)
        {
            return (int)(memoryStream.Capacity - memoryStream.Length);
        }
    }
}
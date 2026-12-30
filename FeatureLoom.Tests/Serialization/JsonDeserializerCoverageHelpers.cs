using System;
using System.IO;
using System.Text;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Shared helpers for the deserializer coverage tests.
    /// </summary>
    internal static class JsonDeserializerCoverageHelpers
    {
        public static JsonDeserializer Create(bool strict = false, Action<JsonDeserializer.Settings> configure = null)
        {
            var settings = new JsonDeserializer.Settings
            {
                strict = strict,
                logCatchedExceptions = false
            };
            configure?.Invoke(settings);
            return new JsonDeserializer(settings);
        }

        public static MemoryStream Utf8Stream(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

        /// <summary>
        /// Stream that returns at most <c>chunkSize</c> bytes per read, so the deserializer buffer
        /// windows end at arbitrary positions inside tokens.
        /// </summary>
        public sealed class ChunkedStream : Stream
        {
            private readonly byte[] data;
            private readonly int chunkSize;
            private int position;

            public ChunkedStream(string text, int chunkSize) : this(Encoding.UTF8.GetBytes(text), chunkSize) { }

            public ChunkedStream(byte[] data, int chunkSize)
            {
                this.data = data;
                this.chunkSize = chunkSize;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => data.Length;
            public override long Position { get => position; set => throw new NotSupportedException(); }
            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Math.Min(Math.Min(count, chunkSize), data.Length - position);
                if (n <= 0) return 0;
                Array.Copy(data, position, buffer, offset, n);
                position += n;
                return n;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow.Transport;
using Xunit;

namespace FeatureLoom.MessageFlow
{
    public class VariantStreamReaderTests
    {
        [Fact]
        public async Task ReadsMultipleMessagesFromOneBufferedChunk()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var stream = new MemoryStream();
            using (var writer = new VariantStreamWriter(null, new TypedJsonMessageStreamWriter()))
            {
                await writer.WriteMessage("first", stream, CancellationToken.None);
                await writer.WriteMessage("second message", stream, CancellationToken.None);
                await writer.WriteMessage("third", stream, CancellationToken.None);
            }
            stream.Position = 0;

            using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
            Assert.Equal("first", await reader.ReadMessage(stream, CancellationToken.None));
            Assert.Equal("second message", await reader.ReadMessage(stream, CancellationToken.None));
            Assert.Equal("third", await reader.ReadMessage(stream, CancellationToken.None));
        }

        [Theory]
        [InlineData(1, 8)]
        [InlineData(3, 8)]
        [InlineData(7, 16)]
        [InlineData(1000, 32)]
        public async Task ReadsFragmentedMessagesWithSmallBuffer(int bytesPerRead, int bufferSize)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var messages = new List<string>();
            for (int i = 0; i < 30; i++) messages.Add(new string((char)('a' + i % 26), i * 3));

            var stream = new MemoryStream();
            using (var writer = new VariantStreamWriter(null, new TypedJsonMessageStreamWriter()))
            {
                foreach (var message in messages) await writer.WriteMessage(message, stream, CancellationToken.None);
            }
            var chunkedStream = new ChunkedReadStream(stream.ToArray(), bytesPerRead);

            var settings = new VariantStreamReader.Settings() { initialBufferSize = bufferSize };
            using var reader = new VariantStreamReader(settings, new TypedJsonMessageStreamReader());
            foreach (var expected in messages)
            {
                Assert.Equal(expected, await reader.ReadMessage(chunkedStream, CancellationToken.None));
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        public async Task ReturnsRawBytesIfNoReaderMatches(int bytesPerRead)
        {
            using var testContext = TestHelper.PrepareTestContext();

            byte[] payload1 = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            byte[] payload2 = { 42 };
            var frames = new MemoryStream();
            WriteRawFrame(frames, payload1);
            WriteRawFrame(frames, payload2);
            var chunkedStream = new ChunkedReadStream(frames.ToArray(), bytesPerRead);

            var settings = new VariantStreamReader.Settings() { initialBufferSize = 4 };
            using var reader = new VariantStreamReader(settings);
            Assert.Equal(payload1, await reader.ReadMessage(chunkedStream, CancellationToken.None));
            Assert.Equal(payload2, await reader.ReadMessage(chunkedStream, CancellationToken.None));
        }

        [Fact]
        public async Task ThrowsEndOfStreamIfStreamEndsWithinFrame()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var frames = new MemoryStream();
            WriteRawFrame(frames, new byte[] { 1, 2, 3, 4 });
            byte[] truncated = new byte[frames.Length - 2];
            Array.Copy(frames.ToArray(), truncated, truncated.Length);

            // Timeout prevents a hanging test if end of stream would not be detected.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var reader = new VariantStreamReader();
            await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadMessage(new MemoryStream(truncated), cts.Token));
        }

        [Fact]
        public async Task ThrowsEndOfStreamOnEmptyStream()
        {
            using var testContext = TestHelper.PrepareTestContext();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var reader = new VariantStreamReader();
            await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadMessage(new MemoryStream(), cts.Token));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(101)]
        public async Task RejectsInvalidMessageLength(int announcedLength)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var frame = new MemoryStream();
            var binaryWriter = new BinaryWriter(frame);
            binaryWriter.Write(new byte[] { 0xFE, 1 });
            binaryWriter.Write((byte)0);
            binaryWriter.Write(announcedLength);
            binaryWriter.Flush();
            frame.Position = 0;

            var settings = new VariantStreamReader.Settings() { maxMessageLength = 100 };
            using var reader = new VariantStreamReader(settings);
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadMessage(frame, CancellationToken.None));
        }

        [Fact]
        public async Task FindsStartMarkerAcrossChunkBorders()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var frames = new MemoryStream();
            frames.Write(new byte[] { (byte)'x', (byte)'^', (byte)'v', (byte)'x' }, 0, 4); // garbage incl. partial marker
            frames.Write(new byte[] { (byte)'^', (byte)'v', (byte)'^' }, 0, 3);
            WriteRawFrame(frames, new byte[] { 7, 8 });
            var chunkedStream = new ChunkedReadStream(frames.ToArray(), 1);

            var settings = new VariantStreamReader.Settings() { headerStartMarker = "^v^" };
            using var reader = new VariantStreamReader(settings);
            Assert.Equal(new byte[] { 7, 8 }, await reader.ReadMessage(chunkedStream, CancellationToken.None));
        }

        [Fact]
        public async Task SkipsFrameIfSpecificReaderFails()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var stream = new MemoryStream();
            using (var writer = new VariantStreamWriter(null, new TypedJsonMessageStreamWriter()))
            {
                await writer.WriteMessage("first", stream, CancellationToken.None);
                await writer.WriteMessage("second", stream, CancellationToken.None);
            }
            stream.Position = 0;

            var failingReader = new FailOnceReader(new TypedJsonMessageStreamReader());
            using var reader = new VariantStreamReader(null, failingReader);
            var exception = await Assert.ThrowsAsync<MessageFormatException>(() => reader.ReadMessage(stream, CancellationToken.None));
            Assert.IsType<InvalidOperationException>(exception.InnerException);
            Assert.Equal("second", await reader.ReadMessage(stream, CancellationToken.None));
        }

        static void WriteRawFrame(Stream stream, byte[] payload)
        {
            var binaryWriter = new BinaryWriter(stream);
            binaryWriter.Write(new byte[] { 0xFE, 1 });
            binaryWriter.Write((byte)0); // no type info
            binaryWriter.Write(payload.Length);
            binaryWriter.Write(payload);
            binaryWriter.Flush();
        }

        sealed class FailOnceReader : ISpecificMessageStreamReader
        {
            readonly ISpecificMessageStreamReader inner;
            bool failed;

            public FailOnceReader(ISpecificMessageStreamReader inner) => this.inner = inner;

            public bool CanRead(byte[] typeInfoBuffer, int typeInfoStartIndex, int typeInfoLength) => inner.CanRead(typeInfoBuffer, typeInfoStartIndex, typeInfoLength);

            public Task<object> ReadMessage(Stream stream, int messageLength, CancellationToken cancellationToken)
            {
                if (!failed)
                {
                    failed = true;
                    throw new InvalidOperationException("Simulated reader failure");
                }
                return inner.ReadMessage(stream, messageLength, cancellationToken);
            }

            public void Dispose() => inner.Dispose();
        }

        /// <summary> Returns at most a fixed number of bytes per read, like a network stream delivering fragments. </summary>
        sealed class ChunkedReadStream : Stream
        {
            readonly byte[] data;
            readonly int bytesPerRead;
            int position;

            public ChunkedReadStream(byte[] data, int bytesPerRead)
            {
                this.data = data;
                this.bytesPerRead = bytesPerRead;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Math.Min(Math.Min(count, bytesPerRead), data.Length - position);
                Array.Copy(data, position, buffer, offset, n);
                position += n;
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

#if !CORE_NETSTANDARD2_0
using FeatureLoom.Helpers;
using System;
using System.IO;
using Xunit;

namespace FeatureLoom.Helpers
{
    public class ReadOnlyMemoryStreamTests
    {
        [Fact]
        public void CanReadFromStream()
        {
            var data = new byte[] { 1, 2, 3, 4, 5 };
            var stream = new ReadOnlyMemoryStream(data);

            var buffer = new byte[3];
            int bytesRead = stream.Read(buffer, 0, buffer.Length);

            Assert.Equal(3, bytesRead);
            Assert.Equal(new byte[] { 1, 2, 3 }, buffer);
        }

        [Fact]
        public void CanSeekWithinStream()
        {
            var data = new byte[] { 1, 2, 3, 4, 5 };
            var stream = new ReadOnlyMemoryStream(data);

            stream.Seek(2, SeekOrigin.Begin);
            Assert.Equal(2, stream.Position);

            var buffer = new byte[2];
            int bytesRead = stream.Read(buffer, 0, buffer.Length);

            Assert.Equal(2, bytesRead);
            Assert.Equal(new byte[] { 3, 4 }, buffer);
        }

        [Fact]
        public void ThrowsExceptionWhenSeekingOutOfBounds()
        {
            var data = new byte[] { 1, 2, 3, 4, 5 };
            var stream = new ReadOnlyMemoryStream(data);

            Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
            Assert.Throws<IOException>(() => stream.Seek(10, SeekOrigin.Begin));
        }

        [Fact]
        public void ThrowsExceptionWhenWritingToStream()
        {
            var data = new byte[] { 1, 2, 3, 4, 5 };
            var stream = new ReadOnlyMemoryStream(data);

            Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1], 0, 1));
        }

        [Fact]
        public void CanReadSpanDirectly()
        {
            var data = new byte[] { 1, 2, 3, 4, 5 };
            var stream = new ReadOnlyMemoryStream(data);

            var buffer = new byte[3];
            int bytesRead = stream.Read(buffer.AsSpan());

            Assert.Equal(3, bytesRead);
            Assert.Equal(new byte[] { 1, 2, 3 }, buffer);
        }

        [Fact]
        public void Seek_WithOffsetBeyondIntRange_Throws()
        {
            var stream = new ReadOnlyMemoryStream(new byte[] { 1, 2, 3, 4, 5 });

            // Before the fix, the offset was cast to int first and (1L << 32) + 2 wrapped to position 2.
            Assert.Throws<IOException>(() => stream.Seek((1L << 32) + 2, SeekOrigin.Begin));
            Assert.Throws<IOException>(() => stream.Seek((1L << 32) + 2, SeekOrigin.Current));
            Assert.Throws<IOException>(() => stream.Seek(-(1L << 32), SeekOrigin.End));
            Assert.Equal(0, stream.Position);
        }

        [Fact]
        public void Read_WithOverflowingOffsetAndCount_ThrowsArgumentOutOfRange()
        {
            var stream = new ReadOnlyMemoryStream(new byte[] { 1, 2, 3, 4, 5 });
            var buffer = new byte[3];

            Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(buffer, 2, int.MaxValue));
            Assert.Throws<ArgumentNullException>(() => stream.Read(null, 0, 0));
        }

        [Fact]
        public void PropertiesAndPositionSetter_Work()
        {
            var stream = new ReadOnlyMemoryStream(new byte[] { 1, 2, 3, 4, 5 });

            Assert.True(stream.CanRead);
            Assert.True(stream.CanSeek);
            Assert.False(stream.CanWrite);
            Assert.Equal(5, stream.Length);

            stream.Position = 3;
            Assert.Equal(4, stream.ReadByte());
            stream.Position = 5;
            Assert.Equal(-1, stream.ReadByte());
            Assert.Throws<ArgumentOutOfRangeException>(() => stream.Position = 6);
            Assert.Throws<ArgumentOutOfRangeException>(() => stream.Position = -1);

            Assert.Equal(1, stream.Seek(-4, SeekOrigin.End));
            Assert.Equal(3, stream.Seek(2, SeekOrigin.Current));
            Assert.Throws<ArgumentOutOfRangeException>(() => stream.Seek(0, (SeekOrigin)42));

            stream.Flush();
            Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
        }
    }
}
#endif
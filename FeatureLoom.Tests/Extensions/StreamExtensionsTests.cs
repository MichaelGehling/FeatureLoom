using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Extensions;

public class StreamExtensionsTests
{
    [Fact]
    public void ReadToString_ReadsRemainingTextAndKeepsStreamOpen()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Grüße"));

        Assert.Equal("Grüße", stream.ReadToString());
        Assert.True(stream.CanRead);

        using var asciiStream = new MemoryStream(new byte[] { 65, 66 });
        Assert.Equal("AB", asciiStream.ReadToString(Encoding.ASCII));
    }

    [Fact]
    public async Task ReadToStringAsync_ReadsRemainingText()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Grüße"));

        Assert.Equal("Grüße", await stream.ReadToStringAsync());

        using var asciiStream = new MemoryStream(new byte[] { 65, 66 });
        Assert.Equal("AB", await asciiStream.ReadToStringAsync(Encoding.ASCII));
    }

    [Fact]
    public void ToStream_EncodesString()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var utf8 = "Grüße".ToStream();
        Assert.Equal(Encoding.UTF8.GetBytes("Grüße"), ((MemoryStream)utf8).ToArray());

        using var unicode = "AB".ToStream(Encoding.Unicode);
        Assert.Equal(Encoding.Unicode.GetBytes("AB"), ((MemoryStream)unicode).ToArray());
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(3, 2)]
    [InlineData(3, 3)]
    [InlineData(3, 100)]
    [InlineData(10, 4)]
    public async Task ReadToByteArrayAsync_ReadsAllData(int length, int bufferSize)
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: the first chunk was prefixed with zeros of the same length.
        var data = CreateData(length);
        using var stream = new MemoryStream(data);

        Assert.Equal(data, await stream.ReadToByteArrayAsync(bufferSize));
    }

    [Fact]
    public async Task ReadToByteArrayAsync_ContinuesAfterPartialReads()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Regression: a read returning less than the buffer size was treated as end of stream.
        var data = CreateData(10);
        using var stream = new TrickleStream(data, 3);

        Assert.Equal(data, await stream.ReadToByteArrayAsync(8));
    }

    [Fact]
    public async Task ReadToByteArrayAsync_ReadsFromCurrentPosition()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        stream.Position = 1;

        Assert.Equal(new byte[] { 2, 3 }, await stream.ReadToByteArrayAsync(16));
        Assert.Empty(await stream.ReadToByteArrayAsync(16));
    }

    [Fact]
    public async Task ReadToByteArrayAsync_RejectsInvalidBufferSize()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var stream = new MemoryStream(new byte[] { 1 });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => stream.ReadToByteArrayAsync(0));
    }

    [Fact]
    public void GetSizeOfLeftDataAndGetLeftCapacity_ReportRemainingSpace()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var stream = new MemoryStream(16);
        stream.Write(new byte[10], 0, 10);
        stream.Position = 4;

        Assert.Equal(6, stream.GetSizeOfLeftData());
        Assert.Equal(6, stream.GetLeftCapacity());
    }

    private static byte[] CreateData(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i + 1);
        return data;
    }

    /// <summary>Returns at most <c>chunkSize</c> bytes per read to simulate network streams.</summary>
    private sealed class TrickleStream : Stream
    {
        private readonly byte[] data;
        private readonly int chunkSize;
        private int position;

        public TrickleStream(byte[] data, int chunkSize)
        {
            this.data = data;
            this.chunkSize = chunkSize;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(Math.Min(count, chunkSize), data.Length - position);
            Array.Copy(data, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }
    }
}

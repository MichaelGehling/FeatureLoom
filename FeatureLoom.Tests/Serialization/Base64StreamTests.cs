using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace FeatureLoom.Serialization;

public class Base64StreamTests
{
    private static byte[] CreateData(int length) => Enumerable.Range(0, length).Select(i => (byte)(i * 37 + 57)).ToArray();

    private static string Encode(byte[] data, int bufferSize = 4096, int writeChunkSize = int.MaxValue)
    {
        var output = new MemoryStream();
        using (var encoder = new Base64EncodingStream(output, bufferSize, propagateDispose: false))
        {
            for (int i = 0; i < data.Length; i += writeChunkSize)
            {
                encoder.Write(data, i, Math.Min(writeChunkSize, data.Length - i));
            }
        }
        return Encoding.ASCII.GetString(output.ToArray());
    }

    private static byte[] Decode(Stream input, int bufferSize = 4096, int readChunkSize = 4096)
    {
        using var decoder = new Base64DecodingStream(input, bufferSize);
        var result = new MemoryStream();
        var buffer = new byte[readChunkSize];
        int read;
        while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0) result.Write(buffer, 0, read);
        return result.ToArray();
    }

    private static byte[] Decode(string base64, int bufferSize = 4096, int readChunkSize = 4096, int sourceChunkSize = int.MaxValue)
    {
        return Decode(new ChunkedReadStream(Encoding.ASCII.GetBytes(base64), sourceChunkSize), bufferSize, readChunkSize);
    }

    [Fact]
    public void Encoder_MatchesConvert_ForAllSmallLengths()
    {
        using var testContext = TestHelper.PrepareTestContext();

        for (int length = 0; length <= 20; length++)
        {
            var data = CreateData(length);
            Assert.Equal(Convert.ToBase64String(data), Encode(data));
            Assert.Equal(Convert.ToBase64String(data), Encode(data, bufferSize: 1, writeChunkSize: 1));
            Assert.Equal(Convert.ToBase64String(data), Encode(data, bufferSize: 5, writeChunkSize: 2));
        }
    }

    [Fact]
    public void Encoder_FlushMidStream_DoesNotCorruptOutput()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = CreateData(10);
        var output = new MemoryStream();
        using (var encoder = new Base64EncodingStream(output, propagateDispose: false))
        {
            encoder.Write(data, 0, 4);
            encoder.Flush();
            encoder.Write(data, 4, 6);
        }

        Assert.Equal(Convert.ToBase64String(data), Encoding.ASCII.GetString(output.ToArray()));
    }

    [Fact]
    public void Encoder_FlushFinalBlock_WritesPadding()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var output = new MemoryStream();
        var encoder = new Base64EncodingStream(output, propagateDispose: false);
        encoder.Write(new byte[] { 77 }, 0, 1);
        encoder.Flush();
        Assert.Equal(0, output.Length);

        encoder.FlushFinalBlock();
        Assert.Equal("TQ==", Encoding.ASCII.GetString(output.ToArray()));

        encoder.Dispose();
        encoder.Dispose();
        Assert.Equal("TQ==", Encoding.ASCII.GetString(output.ToArray()));
    }

    [Fact]
    public void Decoder_RoundTripsConvert_ForAllSmallLengths()
    {
        using var testContext = TestHelper.PrepareTestContext();

        for (int length = 0; length <= 20; length++)
        {
            var data = CreateData(length);
            string base64 = Convert.ToBase64String(data);
            Assert.Equal(data, Decode(base64));
            Assert.Equal(data, Decode(base64, bufferSize: 4, readChunkSize: 1, sourceChunkSize: 1));
            Assert.Equal(data, Decode(base64, bufferSize: 7, readChunkSize: 2, sourceChunkSize: 3));
        }
    }

    [Fact]
    public void Decoder_HandlesDigitNine()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = Convert.FromBase64String("9999");
        Assert.Equal(data, Decode("9999"));
    }

    [Fact]
    public void Decoder_HandlesPaddingSplitAcrossReads()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new byte[] { 77 }, Decode("TQ==", sourceChunkSize: 2));
        Assert.Equal(new byte[] { 77, 97 }, Decode("TWE=", sourceChunkSize: 3));
    }

    [Fact]
    public void Decoder_IgnoresWhitespace()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = CreateData(30);
        string base64 = Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks).Insert(5, " \t");
        Assert.Equal(data, Decode(base64, bufferSize: 5, sourceChunkSize: 3));
    }

    [Fact]
    public void Decoder_AcceptsUnpaddedInput()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new byte[] { 77 }, Decode("TQ"));
        Assert.Equal(new byte[] { 77, 97 }, Decode("TWE"));
    }

    [Fact]
    public void Decoder_ThrowsOnInvalidInput()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<FormatException>(() => Decode("TW!u"));
        Assert.Throws<FormatException>(() => Decode("TWFuT"));
        Assert.Throws<FormatException>(() => Decode("=QAA"));
    }

    [Fact]
    public void Decoder_StopsAfterPadding()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new byte[] { 77 }, Decode("TQ==TWFu"));
    }

    [Fact]
    public void Decoder_ReadByte_ReturnsAllBytes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = CreateData(7);
        using var decoder = new Base64DecodingStream(new MemoryStream(Encoding.ASCII.GetBytes(Convert.ToBase64String(data))), 4);
        var result = new MemoryStream();
        int b;
        while ((b = decoder.ReadByte()) >= 0) result.WriteByte((byte)b);
        Assert.Equal(data, result.ToArray());
    }

    [Fact]
    public void Decoder_Write_Throws()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var decoder = new Base64DecodingStream(new MemoryStream());
        Assert.False(decoder.CanWrite);
        Assert.Throws<NotSupportedException>(() => decoder.Write(new byte[1], 0, 1));
    }

    [Fact]
    public void EncoderAndDecoder_RoundTripLargeData()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = CreateData(100_000);
        var base64 = Encode(data, bufferSize: 1000, writeChunkSize: 777);
        Assert.Equal(Convert.ToBase64String(data), base64);
        Assert.Equal(data, Decode(base64, bufferSize: 333, readChunkSize: 999, sourceChunkSize: 555));
    }

    [Fact]
    public void Encoder_StreamCapabilities_AndUnsupportedMembers()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var encoder = new Base64EncodingStream(new MemoryStream());
        Assert.False(encoder.CanRead);
        Assert.False(encoder.CanSeek);
        Assert.True(encoder.CanWrite);
        Assert.Throws<NotSupportedException>(() => encoder.Length);
        Assert.Throws<NotSupportedException>(() => encoder.Position);
        Assert.Throws<NotSupportedException>(() => encoder.Position = 0);
        Assert.Throws<NotSupportedException>(() => encoder.Read(new byte[4], 0, 4));
        Assert.Throws<NotSupportedException>(() => encoder.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => encoder.SetLength(0));
    }

    [Fact]
    public void Decoder_StreamCapabilities_AndUnsupportedMembers()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var decoder = new Base64DecodingStream(new MemoryStream(Encoding.ASCII.GetBytes("TQ==")));
        Assert.True(decoder.CanRead);
        Assert.False(decoder.CanSeek);
        Assert.False(decoder.CanWrite);
        Assert.Throws<NotSupportedException>(() => decoder.Length);
        Assert.Throws<NotSupportedException>(() => decoder.Position);
        Assert.Throws<NotSupportedException>(() => decoder.Position = 0);
        Assert.Throws<NotSupportedException>(() => decoder.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => decoder.SetLength(0));
        decoder.Flush(); // no-op
        Assert.Equal(77, decoder.ReadByte());
        Assert.Equal(-1, decoder.ReadByte());
        Assert.Equal(0, decoder.Read(new byte[4], 0, 4));
    }

    [Fact]
    public void Constructors_RejectNullStreams()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<ArgumentNullException>(() => new Base64EncodingStream(null));
        Assert.Throws<ArgumentNullException>(() => new Base64DecodingStream(null));
    }

    [Fact]
    public void BufferSizesBelowFour_AreClampedAndStillWork()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = CreateData(11);
        Assert.Equal(Convert.ToBase64String(data), Encode(data, bufferSize: 0, writeChunkSize: 5));
        Assert.Equal(data, Decode(Convert.ToBase64String(data), bufferSize: -1, readChunkSize: 3));
    }

    [Fact]
    public void Encoder_PropagatesFlushAndDispose_OnlyWhenConfigured()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var silentTarget = new TrackingStream();
        var silent = new Base64EncodingStream(silentTarget, propagateFlush: false, propagateDispose: false);
        silent.Write(new byte[] { 77, 97, 110 }, 0, 3);
        silent.Flush();
        Assert.Equal("TWFu", Encoding.ASCII.GetString(silentTarget.ToArray()));
        Assert.Equal(0, silentTarget.FlushCount);
        silent.Dispose();
        Assert.False(silentTarget.IsDisposed);

        var propagatingTarget = new TrackingStream();
        var propagating = new Base64EncodingStream(propagatingTarget, propagateFlush: true, propagateDispose: true);
        propagating.Write(new byte[] { 77 }, 0, 1);
        propagating.Flush();
        Assert.Equal(1, propagatingTarget.FlushCount);
        Assert.Equal(0, propagatingTarget.Length); // the pending byte is only written with the final block
        propagating.Dispose();
        Assert.True(propagatingTarget.IsDisposed);
        Assert.Equal("TQ==", Encoding.ASCII.GetString(propagatingTarget.ToArray()));
    }

    [Fact]
    public void Decoder_PropagatesDispose_OnlyWhenConfigured()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var keptSource = new TrackingStream();
        new Base64DecodingStream(keptSource, propagateDispose: false).Dispose();
        Assert.False(keptSource.IsDisposed);

        var disposedSource = new TrackingStream();
        new Base64DecodingStream(disposedSource).Dispose();
        Assert.True(disposedSource.IsDisposed);
    }

    [Fact]
    public void Encoder_WritesAfterFlushFinalBlock_StartANewBlock()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var output = new MemoryStream();
        using (var encoder = new Base64EncodingStream(output, propagateDispose: false))
        {
            encoder.Write(new byte[] { 77 }, 0, 1);
            encoder.FlushFinalBlock();
            encoder.Write(new byte[] { 77 }, 0, 1);
        }
        string base64 = Encoding.ASCII.GetString(output.ToArray());
        Assert.Equal("TQ==TQ==", base64);
        // The decoder stops at the first padded quartet, so only the first block is read back.
        Assert.Equal(new byte[] { 77 }, Decode(base64));
    }

    [Fact]
    public void Encoder_WritesWithOffset_AndZeroCount()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var output = new MemoryStream();
        using (var encoder = new Base64EncodingStream(output, propagateDispose: false))
        {
            encoder.Write(new byte[] { 0, 77, 97, 110, 0 }, 1, 3);
            encoder.Write(new byte[] { 1, 2 }, 1, 0);
        }
        Assert.Equal("TWFu", Encoding.ASCII.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData("TQ=A")]
    [InlineData("T===")]
    [InlineData("====")]
    [InlineData("T")]
    [InlineData("TWFuT")]
    [InlineData("T=")]
    [InlineData("==")]
    [InlineData("=QA")]
    [InlineData("TQ\u00e4=")]
    public void Decoder_ThrowsOnInvalidPaddingOrLength(string base64)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<FormatException>(() => Decode(base64));
        Assert.Throws<FormatException>(() => Decode(base64, bufferSize: 4, readChunkSize: 1, sourceChunkSize: 1));
    }

    [Fact]
    public void Decoder_AcceptsSinglePaddingCharacterWithoutTheSecond()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(new byte[] { 77 }, Decode("TQ="));
        Assert.Equal(new byte[] { 77 }, Decode("TQ=", sourceChunkSize: 1));
    }

    [Fact]
    public void Decoder_EmptyOrWhitespaceOnlyInput_ReturnsNoBytes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Empty(Decode(""));
        Assert.Empty(Decode(" \r\n\t "));
    }

    [Fact]
    public void Decoder_ReadWithOffset_FillsTheRequestedRange()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var decoder = new Base64DecodingStream(new MemoryStream(Encoding.ASCII.GetBytes("TWFu")));
        var buffer = new byte[] { 1, 1, 1, 1, 1 };
        Assert.Equal(3, decoder.Read(buffer, 1, 4));
        Assert.Equal(new byte[] { 1, 77, 97, 110, 1 }, buffer);
    }

    [Fact]
    public void Decoder_IgnoresDataAfterPadding_IndependentOfSourceChunking()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Chunked: the padded quartet ends decoding before '!' is read.
        Assert.Equal(new byte[] { 77 }, Decode("TQ==!", sourceChunkSize: 4));
        // Single read: '!' arrives together with the quartet, but is behind the padding, too.
        Assert.Equal(new byte[] { 77 }, Decode("TQ==!"));
    }

    private sealed class TrackingStream : MemoryStream
    {
        public int FlushCount { get; private set; }
        public bool IsDisposed { get; private set; }

        public override void Flush()
        {
            FlushCount++;
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ChunkedReadStream : MemoryStream
    {
        private readonly int chunkSize;

        public ChunkedReadStream(byte[] data, int chunkSize) : base(data)
        {
            this.chunkSize = chunkSize;
        }

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunkSize));
    }
}

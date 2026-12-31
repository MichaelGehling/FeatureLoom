using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow.Transport;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

public class MessageFramingTests
{
    public class ForeignMessage
    {
        public static int instances = 0;
        public string text;
        public ForeignMessage() => Interlocked.Increment(ref instances);
    }

    private static async Task<byte[]> Write(VariantStreamWriter writer, params object[] messages)
    {
        var stream = new MemoryStream();
        foreach (var message in messages) await writer.WriteMessage(message, stream, CancellationToken.None);
        return stream.ToArray();
    }

    private static Task<object> Read(VariantStreamReader reader, Stream stream) => reader.ReadMessage(stream, CancellationToken.None);

    private static byte[] CreateFrame(string typeInfo, string content)
    {
        var frame = new List<byte>() { 0xFE, 1, (byte)typeInfo.Length };
        frame.AddRange(Encoding.UTF8.GetBytes(typeInfo));
        byte[] contentBytes = Encoding.UTF8.GetBytes(content);
        frame.AddRange(new[] { (byte)contentBytes.Length, (byte)(contentBytes.Length >> 8), (byte)(contentBytes.Length >> 16), (byte)(contentBytes.Length >> 24) });
        frame.AddRange(contentBytes);
        return frame.ToArray();
    }

    [Fact]
    public async Task FrameHasDocumentedLayout()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var writer = new VariantStreamWriter(new VariantStreamWriter.Settings() { headerStartMarker = "#" }, new TypedJsonMessageStreamWriter());

        byte[] frame = await Write(writer, true);

        byte[] expectedHead = { (byte)'#', 0xFE, 1, 9 };
        Assert.Equal(expectedHead, frame.Take(4).ToArray());
        Assert.Equal("TypedJSON", Encoding.UTF8.GetString(frame, 4, 9));
        int length = frame[13] | frame[14] << 8 | frame[15] << 16 | frame[16] << 24;
        Assert.Equal(frame.Length - 17, length);
    }

    [Theory]
    [InlineData(0xFF, 1)]
    [InlineData(0xFE, 2)]
    [InlineData(0x00, 0)]
    public async Task RejectsForeignProtocol(int magic, int version)
    {
        using var testContext = TestHelper.PrepareTestContext();
        byte[] frame = CreateFrame("", "abc");
        frame[0] = (byte)magic;
        frame[1] = (byte)version;

        using var reader = new VariantStreamReader();
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(reader, new MemoryStream(frame)));
    }

    [Theory]
    [InlineData("aab", "aaab")]
    [InlineData("aab", "aaaaab")]
    [InlineData("abac", "ababac")]
    [InlineData("abac", "xabaabac")]
    public async Task FindsStartMarkerWithRepeatingPrefix(string marker, string received)
    {
        using var testContext = TestHelper.PrepareTestContext();
        byte[] data = Encoding.UTF8.GetBytes(received).Concat(CreateFrame("", "content")).ToArray();

        using var reader = new VariantStreamReader(new VariantStreamReader.Settings() { headerStartMarker = marker });
        Assert.Equal(Encoding.UTF8.GetBytes("content"), await Read(reader, new MemoryStream(data)));
    }

    [Theory]
    [InlineData("T")]
    [InlineData("Typed")]
    [InlineData("TypedJSON2")]
    [InlineData("Other")]
    public async Task TypeInfoMustMatchCompletely(string typeInfo)
    {
        using var testContext = TestHelper.PrepareTestContext();
        byte[] data = CreateFrame(typeInfo, "1").Concat(CreateFrame("TypedJSON", "true")).ToArray();
        var stream = new MemoryStream(data);

        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        await Assert.ThrowsAsync<MessageFormatException>(() => Read(reader, stream));
        Assert.Equal(true, await Read(reader, stream));
    }

    [Fact]
    public async Task FrameWithoutTypeInfoIsReturnedAsBytes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        Assert.Equal(new byte[] { (byte)'1' }, await Read(reader, new MemoryStream(CreateFrame("", "1"))));
    }

    [Theory]
    [InlineData("1 2 3")]
    [InlineData("[1")]
    [InlineData("{")]
    [InlineData("")]
    [InlineData("\"abc")]
    public async Task ContentCantAffectFollowingFrame(string content)
    {
        using var testContext = TestHelper.PrepareTestContext();
        byte[] data = CreateFrame("TypedJSON", content).Concat(CreateFrame("TypedJSON", "true")).ToArray();
        var stream = new MemoryStream(data);

        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        try
        {
            await Read(reader, stream);
        }
        catch (MessageFormatException)
        {
        }
        Assert.Equal(true, await Read(reader, stream));
        await Assert.ThrowsAsync<EndOfStreamException>(() => Read(reader, stream));
    }

    private sealed class FailingWriter : ISpecificMessageStreamWriter
    {
        public bool CanWrite<T>(T message, out byte[] typeInfo)
        {
            typeInfo = new byte[] { 1 };
            return message is int;
        }

        public Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken)
        {
            stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
            throw new InvalidOperationException("Simulated");
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task FailedMessageIsNotWritten()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var stream = new MemoryStream();

        using var writer = new VariantStreamWriter(null, new FailingWriter(), new TypedJsonMessageStreamWriter());
        var exception = await Assert.ThrowsAsync<MessageFormatException>(() => writer.WriteMessage(42, stream, CancellationToken.None));
        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Equal(0, stream.Length);
        await writer.WriteMessage("next", stream, CancellationToken.None);
        stream.Position = 0;

        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        Assert.Equal("next", await Read(reader, stream));
    }

    [Fact]
    public async Task UnsupportedAndTooLongMessagesAreNotWritten()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var stream = new MemoryStream();

        using var writerWithoutFormat = new VariantStreamWriter(null, new FailingWriter());
        await Assert.ThrowsAsync<MessageFormatException>(() => writerWithoutFormat.WriteMessage("text", stream, CancellationToken.None));

        using var limitedWriter = new VariantStreamWriter(new VariantStreamWriter.Settings() { maxMessageLength = 100 }, new TypedJsonMessageStreamWriter());
        await Assert.ThrowsAsync<MessageFormatException>(() => limitedWriter.WriteMessage(new string('x', 101), stream, CancellationToken.None));
        Assert.Equal(0, stream.Length);
        await limitedWriter.WriteMessage("ok", stream, CancellationToken.None);
        Assert.NotEqual(0, stream.Length);
    }

    [Fact]
    public async Task LargeAndSmallMessagesCanAlternate()
    {
        using var testContext = TestHelper.PrepareTestContext();
        object[] messages = { "a", new string('b', 3_000_000), "c", new string('d', 50_000), new string('e', 1_200_000), "f" };
        using var writer = new VariantStreamWriter(null, new TypedJsonMessageStreamWriter());
        var stream = new MemoryStream(await Write(writer, messages));

        using var reader = new VariantStreamReader(new VariantStreamReader.Settings() { initialBufferSize = 64 }, new TypedJsonMessageStreamReader());
        foreach (var message in messages) Assert.Equal(message, await Read(reader, stream));
    }

    [Fact]
    public async Task CancellationIsReported()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        using var reader = new VariantStreamReader();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadMessage(new MemoryStream(new byte[10]), cts.Token));
    }

    [Fact]
    public async Task MessagesOfFeatureLoomAreAcceptedByDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();
        object[] messages =
        {
            42, 1.5, "text", true, DayOfWeek.Friday, Guid.NewGuid(), new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            new List<int>() { 1, 2 }, new Dictionary<string, int>() { ["a"] = 1 }, new[] { "a", "b" }, new byte[] { 1, 2 },
            (1, "two"), new RequestMessage<string>("request", 5), new ResponseMessage<int?>(7, 5),
        };
        using var writer = new VariantStreamWriter(null, new TypedJsonMessageStreamWriter());
        var stream = new MemoryStream(await Write(writer, messages));

        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        foreach (var message in messages)
        {
            object received = await Read(reader, stream);
            Assert.Equal(message.GetType(), received.GetType());
            if (message.GetType().Namespace != typeof(RequestMessage<>).Namespace) Assert.Equal(message, received);
        }
    }

    [Theory]
    [InlineData("System.Int32", "[]", "")]
    [InlineData("System.Collections.Generic.List<", "System.Collections.Generic.List<", "System.Int32>")]
    [InlineData("System.ValueTuple<", "System.ValueTuple<", "System.Int32>")]
    public async Task ExcessivelyNestedTypesAreRejected(string start, string repeated, string end)
    {
        using var testContext = TestHelper.PrepareTestContext();
        string GetMessage(int depth, string value)
        {
            string name = start + string.Concat(Enumerable.Repeat(repeated, depth)) + end;
            if (repeated.EndsWith("<")) name += new string('>', depth);
            return $"{{\"$type\":\"{name}\",\"$value\":{value}}}";
        }
        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        var stream = new MemoryStream();
        // Before the fix, this message ended the process with a stack overflow.
        byte[] frame = CreateFrame("TypedJSON", GetMessage(20_000, "null"));
        stream.Write(frame, 0, frame.Length);
        frame = CreateFrame("TypedJSON", GetMessage(98, "null"));
        stream.Write(frame, 0, frame.Length);
        frame = CreateFrame("TypedJSON", "42");
        stream.Write(frame, 0, frame.Length);
        stream.Position = 0;

        await Assert.ThrowsAsync<MessageFormatException>(() => Read(reader, stream));
        // The deepest supported nesting must not be dangerous either.
        try
        {
            await Read(reader, stream);
        }
        catch (MessageFormatException)
        {
        }
        Assert.Equal(42, Convert.ToInt32(await Read(reader, stream)));
    }

    [Fact]
    public async Task ForeignTypesAreRejectedByDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var foreign = new ForeignMessage() { text = "x" };
        object[] messages =
        {
            foreign, new List<ForeignMessage>() { foreign }, new[] { foreign }, new List<object>() { foreign },
            new RequestMessage<ForeignMessage>(foreign, 1), new Dictionary<string, object>() { ["a"] = foreign }, (1, foreign),
        };
        using var writer = new VariantStreamWriter(null, new TypedJsonMessageStreamWriter());
        var stream = new MemoryStream(await Write(writer, messages));
        int instances = ForeignMessage.instances;

        using var reader = new VariantStreamReader(null, new TypedJsonMessageStreamReader());
        foreach (var message in messages) await Assert.ThrowsAsync<MessageFormatException>(() => Read(reader, stream));
        Assert.Equal(instances, ForeignMessage.instances);
    }
}

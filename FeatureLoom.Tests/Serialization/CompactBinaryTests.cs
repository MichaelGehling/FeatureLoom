using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FeatureLoom.Collections;
using Xunit;

namespace FeatureLoom.Serialization;

/// <summary>
/// Tests the basic binary layout written and read by <see cref="SelectiveSerializer{T}"/>: header, variable-length numbers,
/// length-prefixed data, buffer growth and reuse, and the handling of truncated, corrupt and version-skewed data.
/// The format is persisted by LogStorage, so the exact bytes must never change.
/// </summary>
public class CompactBinaryTests
{
    private sealed class Box<V>
    {
        public V Value;
    }

    private sealed class Record
    {
        public int Id = -1;
        public string Name = "factory";
        public List<int> Items;
        public double Score = -1;
    }

    private struct Pair
    {
        public int A;
        public string B;
    }

    private static SelectiveSerializer<Box<V>> Create<V>() =>
        new SelectiveSerializer<Box<V>>(() => new Box<V>()).Member(1, b => b.Value, (b, v) => b.Value = v);

    private static string Hex(byte[] data) => BitConverter.ToString(data);

    private static byte[] Parse(string hex) => hex.Split('-').Select(h => Convert.ToByte(h, 16)).ToArray();

    private static SelectiveSerializer<int[]> CreateArraySerializer(int count)
    {
        var serializer = new SelectiveSerializer<int[]>(() => new int[count]);
        for (int i = 0; i < count; i++)
        {
            int index = i;
            serializer.Member(i + 1, a => a[index], (a, v) => a[index] = v);
        }
        return serializer;
    }

    [Fact]
    public void Header_HasOneBitPerMemberAndAMarkerBit()
    {
        Assert.Equal("00", Hex(Create<int>().Serialize(null)));
        Assert.Equal("02", Hex(Create<int>().Serialize(new Box<int>())));
        Assert.Equal("03-0A", Hex(Create<int>().Serialize(new Box<int> { Value = 5 })));

        // Bit 0 and 2 set, marker at bit 3.
        Assert.Equal("0D-02-06", Hex(CreateArraySerializer(3).Serialize(new[] { 1, 0, 3 })));
        // 7 members need a second header byte.
        Assert.Equal("80-01", Hex(CreateArraySerializer(7).Serialize(new int[7])));
        Assert.Equal("C0-01-0E", Hex(CreateArraySerializer(7).Serialize(new[] { 0, 0, 0, 0, 0, 0, 7 })));
        // 62 members: the ninth header byte holds 8 bits.
        Assert.Equal("80-80-80-80-80-80-80-80-40", Hex(CreateArraySerializer(62).Serialize(new int[62])));
        byte[] all = CreateArraySerializer(62).Serialize(Enumerable.Repeat(-1, 62).ToArray());
        Assert.Equal("FF-FF-FF-FF-FF-FF-FF-FF-7F", Hex(all.Take(9).ToArray()));
        Assert.Equal(Enumerable.Repeat((byte)1, 62), all.Skip(9));
    }

    [Fact]
    public void Header_InvalidOrTruncated_IsRejected()
    {
        var serializer = Create<int>();
        Assert.False(serializer.TryDeserialize(new byte[0], out _));
        Assert.False(serializer.TryDeserialize(Parse("80"), out _));
        Assert.False(serializer.TryDeserialize(Parse("FF-FF-FF-FF-FF-FF-FF-FF"), out _));
        // Null with trailing data.
        Assert.False(serializer.TryDeserialize(Parse("00-00"), out _));
        // Value announced but missing.
        Assert.False(serializer.TryDeserialize(Parse("03"), out _));
        // Default value with trailing data.
        Assert.False(serializer.TryDeserialize(Parse("02-00"), out _));
    }

    [Fact]
    public void DataOfANewerDeclaration_IsReadUpToTheOwnMembers()
    {
        var newer = CreateArraySerializer(3);
        var older = CreateArraySerializer(2);
        byte[] data = newer.Serialize(new[] { 1, 2, 3 });
        Assert.Equal("0F-02-04-06", Hex(data));
        Assert.True(older.TryDeserialize(data, out var restored));
        Assert.Equal(new[] { 1, 2 }, restored);

        // Unknown trailing members that are default don't need data.
        Assert.True(older.TryDeserialize(newer.Serialize(new[] { 1, 0, 0 }), out restored));
        Assert.Equal(new[] { 1, 0 }, restored);
    }

    [Fact]
    public void DataOfAnOlderDeclaration_LeavesNewMembersAtTheFactoryValue()
    {
        var older = new SelectiveSerializer<Record>(() => new Record()).Member(1, r => r.Id, (r, v) => r.Id = v);
        var newer = new SelectiveSerializer<Record>(() => new Record())
            .Member(1, r => r.Id, (r, v) => r.Id = v)
            .Member(2, r => r.Name, (r, v) => r.Name = v);
        Assert.True(newer.TryDeserialize(older.Serialize(new Record { Id = 0, Name = "x" }), out var restored));
        Assert.Equal(0, restored.Id);
        Assert.Equal("factory", restored.Name);
    }

    [Fact]
    public void RemovedMembers_SkipTheirDataOfEveryForm()
    {
        var original = new SelectiveSerializer<Record>(() => new Record())
            .Member(1, r => r.Id, (r, v) => r.Id = v)
            .Member(2, r => r.Name, (r, v) => r.Name = v)
            .Member(3, r => r.Items, (r, v) => r.Items = v)
            .Member(4, r => r.Score, (r, v) => r.Score = v);
        var reduced = new SelectiveSerializer<Record>(() => new Record())
            .Removed<int>(1)
            .Removed<string>(2)
            .Removed<List<int>>(3)
            .Member(4, r => r.Score, (r, v) => r.Score = v);

        byte[] data = original.Serialize(new Record { Id = 300, Name = "name", Items = new List<int> { 1, 2 }, Score = 1.5 });
        Assert.True(reduced.TryDeserialize(data, out var restored));
        Assert.Equal(-1, restored.Id);
        Assert.Equal("factory", restored.Name);
        Assert.Null(restored.Items);
        Assert.Equal(1.5, restored.Score);

        // Removed members are never written.
        Assert.Equal("18-91-03", Hex(reduced.Serialize(new Record { Id = 300, Name = "name", Items = new List<int> { 1 }, Score = 2.5 })));
    }

    [Fact]
    public void RemovedMember_StillValidatesItsData()
    {
        var reduced = new SelectiveSerializer<Record>(() => new Record()).Removed<List<int>>(1);
        Assert.True(reduced.TryDeserialize(Parse("03-05-5B-31-2C-32-5D"), out _));
        // Truncated length and invalid JSON ("[x]").
        Assert.False(reduced.TryDeserialize(Parse("03-05-5B-31-2C-32"), out _));
        Assert.False(reduced.TryDeserialize(Parse("03-03-5B-78-5D"), out _));
    }

    [Fact]
    public void JsonMembers_AreLengthPrefixedUtf8()
    {
        var serializer = Create<List<int>>();
        Assert.Equal("03-05-5B-31-2C-32-5D", Hex(serializer.Serialize(new Box<List<int>> { Value = new List<int> { 1, 2 } })));
        Assert.True(serializer.TryDeserialize(Parse("03-05-5B-31-2C-32-5D"), out var restored));
        Assert.Equal(new[] { 1, 2 }, restored.Value);
        Assert.Equal("02", Hex(serializer.Serialize(new Box<List<int>>())));
        // The length must cover the data.
        Assert.False(serializer.TryDeserialize(Parse("03-06-5B-31-2C-32-5D"), out _));
    }

    [Fact]
    public void JsonMember_OfAStructType_IsAlwaysWritten()
    {
        var serializer = Create<Pair>();
        byte[] data = serializer.Serialize(new Box<Pair>());
        Assert.Equal(0x03, data[0]);
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(default, restored.Value);
    }

    [Theory]
    [InlineData(42, "2A")]
    [InlineData(43, "2B")]
    [InlineData(127, "7F")]
    [InlineData(128, "80-01")]
    [InlineData(5000, "88-27")]
    public void String_LengthPrefix_IsAVarInt(int length, string prefix)
    {
        var serializer = Create<string>();
        string value = new string('x', length);
        byte[] data = serializer.Serialize(new Box<string> { Value = value });
        Assert.Equal("03-" + prefix, Hex(data.Take(1 + Parse(prefix).Length).ToArray()));
        Assert.Equal(Encoding.UTF8.GetBytes(value), data.Skip(1 + Parse(prefix).Length));
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(value, restored.Value);
    }

    [Theory]
    [InlineData(42, "7E")]      // 126 bytes: the short path
    [InlineData(43, "81-01")]   // 129 bytes: the length is counted first
    public void String_MultiByteCharacters_AroundTheShortPathLimit(int length, string prefix)
    {
        var serializer = Create<string>();
        string value = new string('€', length);
        byte[] data = serializer.Serialize(new Box<string> { Value = value });
        Assert.Equal("03-" + prefix, Hex(data.Take(1 + Parse(prefix).Length).ToArray()));
        Assert.Equal(1 + Parse(prefix).Length + 3 * length, data.Length);
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(value, restored.Value);
    }

    [Fact]
    public void Buffer_GrowsAcrossAllWriteOperations_AndIsReusedWithoutStaleData()
    {
        var serializer = new SelectiveSerializer<object[]>(() => new object[6])
            .Member(1, a => (string)a[0], (a, v) => a[0] = v)
            .Member(2, a => (byte[])a[1], (a, v) => a[1] = v)
            .Member(3, a => (Guid)a[2], (a, v) => a[2] = v)
            .Member(4, a => (double)a[3], (a, v) => a[3] = v)
            .Member(5, a => (DateTime)a[4], (a, v) => a[4] = v)
            .Member(6, a => (List<string>)a[5], (a, v) => a[5] = v);
        var guid = Guid.NewGuid();
        for (int size = 1; size < 2000; size = size * 3 + 1)
        {
            var item = new object[] { new string('s', size), new byte[size], guid, Math.PI, DateTime.MaxValue, Enumerable.Repeat("j", size).ToList() };
            byte[] data = serializer.Serialize(item);
            Assert.True(serializer.TryDeserialize(data, out var restored));
            Assert.Equal(item, restored);

            // The pooled buffer is now larger; a small item must produce exactly the same bytes as before.
            Assert.Equal("48-10", Hex(serializer.Serialize(new object[] { null, null, Guid.Empty, 1.0, default(DateTime), null })));
        }
    }

    [Fact]
    public void LargeJsonMember_RoundTripsRepeatedly()
    {
        var serializer = Create<List<string>>();
        var value = Enumerable.Range(0, 200_000).Select(i => "item" + i).ToList();
        for (int i = 0; i < 2; i++)
        {
            byte[] data = serializer.Serialize(new Box<List<string>> { Value = value });
            Assert.True(data.Length > 1024 * 1024);
            Assert.True(serializer.TryDeserialize(data, out var restored));
            Assert.Equal(value, restored.Value);
        }
        Assert.Equal("03-04-5B-22-22-5D", Hex(serializer.Serialize(new Box<List<string>> { Value = new List<string> { "" } })));
    }

    [Fact]
    public void ExceptionInGetter_IsPassedOn_AndTheNextCallWorks()
    {
        var serializer = new SelectiveSerializer<Box<int>>(() => new Box<int>())
            .Member(1, b => b.Value, (b, v) => b.Value = v)
            .Member(2, b => b.Value < 0 ? throw new InvalidOperationException("getter") : "x", (b, v) => { });
        Assert.Throws<InvalidOperationException>(() => serializer.Serialize(new Box<int> { Value = -1000 }));
        Assert.Equal("07-02-01-78", Hex(serializer.Serialize(new Box<int> { Value = 1 })));
    }

    [Fact]
    public void ExceptionInSetter_IsPassedOn()
    {
        var serializer = new SelectiveSerializer<Box<int>>(() => new Box<int>())
            .Member(1, b => b.Value, (b, v) => throw new ArgumentException("setter"));
        Assert.Throws<ArgumentException>(() => serializer.TryDeserialize(Parse("03-02"), out _));
    }

    [Fact]
    public void Struct_WithoutFactory_UsesDefaultAndRefSetters()
    {
        var serializer = new SelectiveSerializer<Pair>()
            .Member(1, p => p.A, (ref Pair p, int v) => p.A = v)
            .Member(2, p => p.B, (ref Pair p, string v) => p.B = v);
        byte[] data = serializer.Serialize(new Pair { A = -2, B = "b" });
        Assert.Equal("07-03-01-62", Hex(data));
        Assert.True(serializer.TryDeserialize(data, out var restored));
        Assert.Equal(-2, restored.A);
        Assert.Equal("b", restored.B);

        Assert.True(serializer.TryDeserialize(Parse("04"), out restored));
        Assert.Equal(default, restored);
        // A struct can't be null.
        Assert.False(serializer.TryDeserialize(Parse("00"), out _));
    }

    [Fact]
    public void Stream_ReceivesExactlyTheSerializedBytes()
    {
        var serializer = Create<string>();
        var stream = new MemoryStream();
        serializer.Serialize(stream, new Box<string> { Value = "ab" });
        serializer.Serialize(stream, null);
        Assert.Equal("03-02-61-62-00", Hex(stream.ToArray()));
    }

    [Fact]
    public void Segment_IsReadWithinItsBounds()
    {
        var serializer = Create<string>();
        byte[] buffer = Parse("FF-03-02-61-62-FF");
        Assert.True(serializer.TryDeserialize(new ByteSegment(buffer, 1, 4), out var restored));
        Assert.Equal("ab", restored.Value);
        // The length would reach into the bytes after the segment.
        Assert.False(serializer.TryDeserialize(new ByteSegment(buffer, 1, 3), out _));
    }
}

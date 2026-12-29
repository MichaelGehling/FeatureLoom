using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>
/// Text record framing: the record layout and logs that use it. Secure delete, index rebuild and crash recovery with text records are
/// covered by the tests of these features (parameter <c>framing</c>).
/// </summary>
public class LogTextFramingTests : LogStorageTestBase
{
    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static LogIndexSchema CreateSchema(LogHeaderMode mode = LogHeaderMode.Full, int typeIdSize = 1, string[] flags = null, string fieldName = "level")
    {
        var fields = new List<LogFieldDefinition> { new LogFieldDefinition(fieldName, LogFieldKind.Raw, 8) };
        if (mode == LogHeaderMode.Full || mode == LogHeaderMode.FullReadable)
        {
            fields.Add(new LogFieldDefinition("path", LogFieldKind.Hash, 4));
            fields.Add(new LogFieldDefinition("user", LogFieldKind.Handle, 2));
        }
        return new LogIndexSchema(flags ?? new[] { "error", "err", "audit" }, fields, headerMode: mode, framing: LogRecordFraming.Text, typeIdSize: typeIdSize);
    }

    private static LogEntryMetadata CreateMetadata(LogIndexSchema schema, ulong flags = 1UL << LogReservedFlags.Count, string path = "/a/b", string user = "Jörg")
    {
        var metadata = new LogEntryMetadata(schema) { Flags = flags, Timestamp = T0, TypeId = 7 };
        metadata.SetValue(0, 5);
        if (schema.HasFullHeader)
        {
            metadata.SetSource(1, path);
            metadata.SetSource(2, user);
        }
        return metadata;
    }

    private static byte[] ToArray(ByteSegment segment) => segment.AsArraySegment.ToArray();

    private static byte[] Write(LogIndexSchema schema, LogEntryMetadata metadata, byte[] payload)
    {
        long length = LogTextRecordFraming.GetRecordLength(schema, metadata, payload.Length);
        var buffer = new byte[length + 3];
        Assert.Equal(length, LogTextRecordFraming.Write(schema, buffer, 3, metadata, payload));
        return buffer.Skip(3).ToArray();
    }

    private static LogRecord Read(LogIndexSchema schema, byte[] data)
    {
        var record = new LogRecord { FieldValues = new ulong[3], FieldSources = new string[3] };
        Assert.Equal(LogRecordReadStatus.Ok, LogTextRecordFraming.TryRead(schema, data, 0, data.Length, ref record));
        Assert.Equal(data.Length, record.RecordLength);
        return record;
    }

    private static LogRecordReadStatus TryRead(LogIndexSchema schema, byte[] data, int count = -1)
    {
        var record = new LogRecord { FieldValues = new ulong[3], FieldSources = new string[3] };
        return LogTextRecordFraming.TryRead(schema, data, 0, count < 0 ? data.Length : count, ref record);
    }

    // The format is persisted, so it must not change.
    [Theory]
    [InlineData(LogHeaderMode.None, "{\"msg\":\"hi\"}\n")]
    [InlineData(LogHeaderMode.Minimal, "12 <crc> {\"msg\":\"hi\"}\n")]
    [InlineData(LogHeaderMode.Full, "2024-01-01T00:00:00.0000000Z 60 <crc> [error] type=7 level=5 path=\"/a/b\" user=\"Jörg\"\t{\"msg\":\"hi\"}\n")]
    [InlineData(LogHeaderMode.FullReadable, "2024-01-01T00:00:00.0000000Z 60 <crc> [error] type=7 level=5 path=\"/a/b\" user=\"Jörg\"\t{\"msg\":\"hi\"}\n")]
    public void Format_IsStable(LogHeaderMode mode, string expected)
    {
        var schema = CreateSchema(mode);
        var payload = Encoding.UTF8.GetBytes("{\"msg\":\"hi\"}");
        var data = Write(schema, CreateMetadata(schema), payload);

        if (mode != LogHeaderMode.None)
        {
            string content = expected.Substring(expected.IndexOf("<crc> ") + 6).TrimEnd('\n');
            string timestamp = schema.HasFullHeader ? expected.Substring(0, 28) : "";
            expected = expected.Replace("<crc>", Crc32C.Compute(Encoding.UTF8.GetBytes(timestamp + content)).ToString("x8"));
            Assert.Equal(LogRecordReadStatus.Ok, LogTextRecordFraming.TryGetRecordLength(mode, data, 0, Math.Min(data.Length, LogTextRecordFraming.MaxLengthPrefixSize), out long length));
            Assert.Equal(data.Length, length);
        }
        Assert.Equal(expected, Encoding.UTF8.GetString(data));

        var record = Read(schema, data);
        Assert.Equal(payload, ToArray(record.Payload));
        if (!schema.HasFullHeader) return;
        Assert.Equal(T0, record.Timestamp);
        Assert.Equal(1UL << LogReservedFlags.Count, record.Flags);
        Assert.Equal(7, record.TypeId);
        Assert.Equal(5UL, record.FieldValues[0]);
        Assert.Equal("/a/b", record.FieldSources[1]);
        Assert.Equal("Jörg", record.FieldSources[2]);
    }

    [Theory]
    [InlineData(0ul, "[]")]
    [InlineData(1ul, "[*deleted]")]
    [InlineData(2ul, "[*dropped]")]
    [InlineData(4ul, "[error]")]
    [InlineData(8ul, "[err]")]
    [InlineData(28ul, "[error|err|audit]")]
    [InlineData(0x8000000000000020ul, "[*bit5|*bit63]")]
    public void Flags_AreWrittenByName(ulong flags, string expected)
    {
        var schema = CreateSchema();
        var data = Write(schema, CreateMetadata(schema, flags), new byte[0]);
        Assert.Contains(" " + expected + " type=7 ", Encoding.UTF8.GetString(data));
        Assert.Equal(flags, Read(schema, data).Flags);
        // Without requested fields, the reader skips them.
        var record = new LogRecord();
        Assert.Equal(LogRecordReadStatus.Ok, LogTextRecordFraming.TryRead(schema, data, 0, data.Length, ref record));
        Assert.Equal(flags, record.Flags);
        Assert.Equal(7, record.TypeId);
        Assert.Equal(0, record.Payload.Count);
    }

    [Fact]
    public void AllFlags_RoundTrip()
    {
        var schema = CreateSchema(flags: Enumerable.Range(0, LogIndexSchema.MaxUserFlags).Select(i => "f" + i).ToArray());
        Assert.Equal(ulong.MaxValue, Read(schema, Write(schema, CreateMetadata(schema, ulong.MaxValue), new byte[] { 1 })).Flags);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("\"")]
    [InlineData("\\")]
    [InlineData("C:\\dir\\new\\table")]
    [InlineData("tab\tnew\nline\rnull\0bell\u0007end")]
    [InlineData("\u0001\u0002\u0003\u001f")]
    [InlineData("ends with backslash\\")]
    [InlineData("\\u0041 \\n \" user=\"x\"")]
    [InlineData("Grüße 漢字 😀 \u007f\u0085\u2028")]
    public void Sources_AreEscaped(string source)
    {
        var schema = CreateSchema();
        var payload = Encoding.UTF8.GetBytes("a\tb");
        var data = Write(schema, CreateMetadata(schema, path: source, user: source), payload);
        var record = Read(schema, data);
        Assert.Equal(source ?? "", record.FieldSources[1]);
        Assert.Equal(source ?? "", record.FieldSources[2]);
        Assert.Equal(payload, ToArray(record.Payload));
        Assert.Equal(data.Length - 1, Array.IndexOf(data, (byte)'\n'));
        record = new LogRecord();
        Assert.Equal(LogRecordReadStatus.Ok, LogTextRecordFraming.TryRead(schema, data, 0, data.Length, ref record));
        Assert.Equal(payload, ToArray(record.Payload));
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("*deleted")]
    [InlineData("a|b]c[=\"\\")]
    [InlineData("tab\tline\n")]
    [InlineData("größe")]
    public void NamesWithSpecialCharacters_RoundTrip(string name)
    {
        var schema = CreateSchema(flags: new[] { name, "x" }, fieldName: name);
        var data = Write(schema, CreateMetadata(schema, 0xC), new byte[] { 1 });
        var record = Read(schema, data);
        Assert.Equal(0xCul, record.Flags);
        Assert.Equal(5ul, record.FieldValues[0]);
        Assert.Equal(1, record.Payload.Count);
        string text = Encoding.UTF8.GetString(data);
        Assert.Equal(7, text.Substring(0, text.IndexOf('\t')).Split(' ').Length - 1);
    }

    // The number of digits of the length changes the size of the header.
    [Fact]
    public void AllPayloadSizes_RoundTrip()
    {
        foreach (var mode in new[] { LogHeaderMode.None, LogHeaderMode.Minimal, LogHeaderMode.Full })
        {
            var schema = CreateSchema(mode);
            var metadata = CreateMetadata(schema);
            var random = new Random(1);
            foreach (int size in Enumerable.Range(0, 120).Concat(Enumerable.Range(930, 80)).Concat(Enumerable.Range(9930, 80)))
            {
                var payload = new byte[size];
                random.NextBytes(payload);
                Assert.Equal(payload, ToArray(Read(schema, Write(schema, metadata, payload)).Payload));
            }
        }
    }

    [Theory]
    [InlineData(LogHeaderMode.Full, 0)]
    [InlineData(LogHeaderMode.Full, 60)]
    [InlineData(LogHeaderMode.Full, 150)]
    [InlineData(LogHeaderMode.Minimal, 0)]
    [InlineData(LogHeaderMode.Minimal, 12)]
    [InlineData(LogHeaderMode.Minimal, 20)]
    [InlineData(LogHeaderMode.None, 0)]
    [InlineData(LogHeaderMode.None, 5)]
    public void PayloadInsideTargetBuffer(LogHeaderMode mode, int payloadOffset)
    {
        var schema = CreateSchema(mode);
        var payload = Encoding.UTF8.GetBytes("{\"msg\":\"payload overlapping the record header\"}");
        var buffer = new byte[300];
        Buffer.BlockCopy(payload, 0, buffer, payloadOffset, payload.Length);
        int written = LogTextRecordFraming.Write(schema, buffer, 0, CreateMetadata(schema), new ByteSegment(buffer, payloadOffset, payload.Length));
        Assert.Equal(payload, ToArray(Read(schema, buffer.Take(written).ToArray()).Payload));
    }

    [Theory]
    [InlineData(LogHeaderMode.Minimal)]
    [InlineData(LogHeaderMode.Full)]
    public void TruncationAndCorruption_AreDetected(LogHeaderMode mode)
    {
        var schema = CreateSchema(mode);
        var data = Write(schema, CreateMetadata(schema), Encoding.UTF8.GetBytes("payload"));
        for (int count = 0; count < data.Length; count++) Assert.Equal(LogRecordReadStatus.Truncated, TryRead(schema, data, count));
        for (int i = 0; i < data.Length; i++)
        {
            foreach (int mask in new[] { 1, 0x10, 0x80 })
            {
                var damaged = (byte[])data.Clone();
                damaged[i] ^= (byte)mask;
                Assert.True(TryRead(schema, damaged) != LogRecordReadStatus.Ok, $"Byte {i}, mask {mask}");
            }
        }
        Assert.Equal(LogRecordReadStatus.Corrupt, TryRead(schema, new byte[data.Length]));
    }

    [Fact]
    public void NoneWithoutNewline_IsCorrupt()
    {
        var schema = CreateSchema(LogHeaderMode.None);
        Assert.Equal(LogRecordReadStatus.Corrupt, TryRead(schema, Encoding.UTF8.GetBytes("payload")));
        Assert.Equal(LogRecordReadStatus.Truncated, TryRead(schema, new byte[0]));
        Assert.Throws<NotSupportedException>(() => LogTextRecordFraming.TryGetRecordLength(LogHeaderMode.None, new byte[60], 0, 60, out _));
    }

    [Theory]
    [InlineData("99999999999 00000000 ")]
    [InlineData("2147483648 00000000 ")]
    [InlineData("01 00000000 x\n")]
    [InlineData("x 00000000 x\n")]
    [InlineData("-1 00000000 x\n")]
    [InlineData("1x00000000 x\n")]
    public void InvalidLengths_AreRejected(string text)
    {
        var data = Encoding.ASCII.GetBytes(text);
        Assert.Equal(LogRecordReadStatus.Corrupt, LogTextRecordFraming.TryGetRecordLength(LogHeaderMode.Minimal, data, 0, data.Length, out _));
    }

    // Valid checksum, but the metadata belongs to another schema.
    [Fact]
    public void MetadataOfOtherSchema_IsCorrupt()
    {
        var schema = CreateSchema();
        var payload = new byte[] { 1 };
        foreach (var other in new[] { CreateSchema(typeIdSize: 0), CreateSchema(flags: new[] { "other" }), CreateSchema(fieldName: "levels") })
        {
            Assert.Equal(LogRecordReadStatus.Corrupt, TryRead(schema, Write(other, CreateMetadata(other), payload)));
        }
    }

    [Fact]
    public void UnknownFraming_IsRejected() => Assert.Throws<ArgumentOutOfRangeException>(() => new LogIndexSchema(framing: (LogRecordFraming)2));

    public class Item
    {
        public int Number { get; set; }
        public string User { get; set; }
        public string Text { get; set; }
    }

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema, ILogEntryCodec<Item> codec = null)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = codec == null ? new LogPayloadType<Item>(name: "item") : new LogPayloadType<Item>(codec, name: "item");
        type.Timestamp(i => T0.AddSeconds(i.Number)).Flag("error", i => i.Number % 5 == 0).Field("level", i => (ulong)i.Number);
        if (schema.HasFullHeader) type.Field("path", i => "/items/" + i.Number % 3).Field("user", i => i.User);
        registry.Register(type);
        return registry;
    }

    private LogWriter CreateWriter(LogIndexSchema schema, Action<LogStorageOptions> configure = null, ILogEntryCodec<Item> codec = null)
    {
        var options = new LogStorageOptions { Directory = directory, Schema = schema, Maintenance = { AutoRun = false } };
        configure?.Invoke(options);
        return new LogWriter(options, CreateRegistry(schema, codec));
    }

    private static Item CreateItem(int number) => new Item { Number = number, User = number % 4 == 0 ? null : "user\t" + number % 7, Text = "line 1\nline 2 of " + number };

    private async Task<int[]> Query(LogIndexSchema schema, LogQuery query = null, ILogEntryCodec<Item> codec = null)
    {
        using var reader = new LogReader(directory, CreateRegistry(schema, codec));
        var entries = await reader.QueryAsync<Item>(query ?? new LogQuery());
        Assert.All(entries, e => Assert.Equal(CreateItem(e.Payload.Number).Text, e.Payload.Text));
        return entries.Select(e => e.Payload.Number).ToArray();
    }

    [Fact]
    public async Task Segment_IsReadableLineByLine()
    {
        var schema = CreateSchema();
        using (var writer = CreateWriter(schema)) for (int i = 0; i < 30; i++) writer.Append(CreateItem(i));

        var lines = File.ReadAllLines(SegmentFile(1));
        Assert.Equal(30, lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            Assert.StartsWith(T0.AddSeconds(i).ToString("O") + " ", lines[i]);
            var parts = lines[i].Split('\t');
            Assert.Equal(2, parts.Length);
            Assert.EndsWith($" [{(i % 5 == 0 ? "error" : "")}] type=0 level={i} path=\"/items/{i % 3}\" user=\"{(i % 4 == 0 ? "" : "user\\t" + i % 7)}\"", parts[0]);
            Assert.Contains($"\"Number\":{i}", parts[1]);
        }

        Assert.Equal(Enumerable.Range(0, 30), await Query(schema));
        Assert.Equal(new[] { 0, 5, 10, 15, 20, 25 }, await Query(schema, new LogQuery { RequiredFlags = 1UL << LogReservedFlags.Count }));
        Assert.Equal(new[] { 1, 15, 22, 29 }, await Query(schema, new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(2, "user\t1") } }));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => i * 3), await Query(schema, new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(1, "/items/0") } }));
    }

    [Fact]
    public async Task HeaderModeNone_WritesNdjson()
    {
        var schema = CreateSchema(LogHeaderMode.None);
        using (var writer = CreateWriter(schema)) for (int i = 0; i < 10; i++) writer.Append(CreateItem(i));
        var lines = File.ReadAllLines(SegmentFile(1));
        Assert.Equal(10, lines.Length);
        Assert.All(lines, line => Assert.True(line.StartsWith("{") && line.EndsWith("}")));
        Assert.Equal(Enumerable.Range(0, 10), await Query(schema));
    }

    [Theory]
    [InlineData(LogHeaderMode.None)]
    [InlineData(LogHeaderMode.Minimal)]
    [InlineData(LogHeaderMode.Full)]
    public async Task PayloadsWithNewlines_AreReadByLength(LogHeaderMode mode)
    {
        var schema = CreateSchema(mode);
        var codec = new DelegateLogEntryCodec<Item>(
            (item, stream) => { var bytes = Encoding.UTF8.GetBytes(item.Number + "\n" + item.Text + "\n"); stream.Write(bytes, 0, bytes.Length); },
            data =>
            {
                string text = Encoding.UTF8.GetString(ToArray(data));
                int end = text.IndexOf('\n');
                return new Item { Number = int.Parse(text.Substring(0, end)), Text = text.Substring(end + 1, text.Length - end - 2) };
            });
        using (var writer = CreateWriter(schema, codec: codec)) for (int i = 0; i < 10; i++) writer.Append(CreateItem(i));
        using (var writer = CreateWriter(schema, codec: codec)) writer.Append(CreateItem(10));
        Assert.Equal(Enumerable.Range(0, 11), await Query(schema, codec: codec));
    }

    // Every length of the torn segment file; the index still contains all entries.
    [Theory]
    [InlineData(LogHeaderMode.None)]
    [InlineData(LogHeaderMode.Minimal)]
    [InlineData(LogHeaderMode.Full)]
    public async Task TornTail_IsRemoved(LogHeaderMode mode)
    {
        var schema = CreateSchema(mode);
        var ends = new List<long>();
        using (var writer = CreateWriter(schema))
        {
            for (int i = 0; i < 3; i++)
            {
                writer.Append(CreateItem(i));
                await writer.FlushAsync();
                ends.Add(ReadShared(SegmentFile(1)).Length);
            }
        }
        var files = Directory.GetFiles(directory).ToDictionary(f => f, File.ReadAllBytes);
        string segmentFile = SegmentFile(1);
        for (long length = ends[2]; length >= 0; length -= length > ends[0] ? 1 : 17)
        {
            foreach (bool zeros in new[] { false, true })
            {
                if (zeros && length == ends[2]) continue;
                foreach (var file in files) File.WriteAllBytes(file.Key, file.Value);
                var data = files[segmentFile].Take((int)length);
                if (zeros) data = data.Concat(new byte[ends[2] - length]);
                File.WriteAllBytes(segmentFile, data.ToArray());
                int complete = ends.Count(e => e <= length);
                using (var writer = CreateWriter(schema)) Assert.Equal(new LogEntryId(1, (uint)complete), writer.Append(CreateItem(9)));
                Assert.Equal(Enumerable.Range(0, complete).Append(9), await Query(schema));
            }
        }
    }

    // A power loss can leave zeros at the end of the index file.
    [Theory]
    [InlineData(LogHeaderMode.None)]
    [InlineData(LogHeaderMode.Minimal)]
    [InlineData(LogHeaderMode.Full)]
    public async Task ZeroedIndexTail_IsRemoved(LogHeaderMode mode)
    {
        var schema = CreateSchema(mode);
        using (var writer = CreateWriter(schema)) for (int i = 0; i < 5; i++) writer.Append(CreateItem(i));
        using (var stream = new FileStream(IndexFile(1), FileMode.Append)) stream.Write(new byte[2 * schema.RecordSize], 0, 2 * schema.RecordSize);
        using (var writer = CreateWriter(schema)) Assert.Equal(new LogEntryId(1, 5), writer.Append(CreateItem(5)));
        Assert.Equal(Enumerable.Range(0, 6), await Query(schema));
    }

    [Theory]
    [InlineData(LogHeaderMode.None, false)]
    [InlineData(LogHeaderMode.Minimal, true)]
    [InlineData(LogHeaderMode.Full, false)]
    [InlineData(LogHeaderMode.Full, true)]
    public async Task CompactedSegments_KeepTheOtherEntries(LogHeaderMode mode, bool secureDelete)
    {
        var schema = CreateSchema(mode);
        void Configure(LogStorageOptions options)
        {
            options.Maintenance.CompressAfter = TimeSpan.Zero;
            options.Maintenance.SecureDelete = secureDelete;
            options.Maintenance.RecompactThreshold = 0;
        }
        var expected = Enumerable.Range(0, 60).ToList();
        using (var writer = CreateWriter(schema, Configure))
        {
            var ids = writer.AppendMany(Enumerable.Range(0, 50).Select(CreateItem).ToList());
            async Task Delete(Func<int, bool> selection)
            {
                var deleted = expected.Where(n => n < 50 && selection(n)).ToList();
                Assert.Equal(deleted.Count, await writer.TryDeleteManyAsync(deleted.Select(n => ids[n])));
                expected.RemoveAll(deleted.Contains);
            }
            await Delete(n => n % 3 == 0);
            await writer.RolloverAsync();
            for (int i = 50; i < 60; i++) writer.Append(CreateItem(i));
            await writer.RunMaintenanceAsync();
            Assert.False(File.Exists(SegmentFile(1)));
            // Zeroed at once with secure delete, otherwise by the recompaction.
            await Delete(n => n % 5 == 1);
            await writer.RunMaintenanceAsync();
        }
        Assert.Equal(expected, await Query(schema));

        using var segment = LogCompressedSegmentReader.Open(new MemoryStream(ReadShared(SegmentFile(1) + LogSegmentCompressions.Default.FileExtension)));
        var data = new byte[segment.Length];
        Assert.Equal(data.Length, segment.Read(0, data, 0, data.Length));
        string text = Encoding.UTF8.GetString(data);
        for (int i = 0; i < 50; i++) Assert.Equal(expected.Contains(i), text.Contains($"\"Number\":{i},"));
        // Cleared records are still lines.
        Assert.Equal(50, text.Count(c => c == '\n'));
        Assert.DoesNotContain('\0', text);
    }

    [Fact]
    public async Task FramingChange_StartsNewSegment()
    {
        var text = CreateSchema();
        var binary = new LogIndexSchema(text.FlagNames, text.Fields, typeIdSize: 1);
        void Update(LogStorageOptions options) => options.UpdateExistingLog = true;
        using (var writer = CreateWriter(binary)) writer.Append(CreateItem(1));
        using (var writer = CreateWriter(text, Update)) Assert.Equal(new LogEntryId(2, 0), writer.Append(CreateItem(2)));
        using (var writer = CreateWriter(binary, Update)) Assert.Equal(new LogEntryId(3, 0), writer.Append(CreateItem(3)));
        Assert.Equal(new[] { 1, 2, 3 }, await Query(text));

        // The schema of a segment with a lost index is found by trying the known ones.
        File.Delete(IndexFile(2));
        CreateWriter(text, Update).Dispose();
        File.Delete(IndexFile(1));
        CreateWriter(text).Dispose();
        Assert.Equal(new[] { 1, 2, 3 }, await Query(text));
    }

    [Fact]
    public async Task KeyState_FindsLatestValues()
    {
        var schema = CreateSchema();
        void Configure(LogStorageOptions options)
        {
            options.KeyState = new LogKeyStatePolicy { KeyFields = new[] { "user" } };
            options.Retention.MaxSegmentCount = 2;
        }
        Item CreateKeyed(int number, int key) => new Item { Number = number, User = "key \"" + key + "\"\n", Text = "x" };
        using (var writer = CreateWriter(schema, Configure))
        {
            for (int i = 0; i < 12; i++) writer.Append(CreateKeyed(i, i % 3));
            await writer.RolloverAsync();
            // Only one of the three keys gets new values, the others are only left as retired values.
            for (int segment = 0; segment < 3; segment++)
            {
                writer.Append(CreateKeyed(20 + segment, 0));
                await writer.RolloverAsync();
            }
            await writer.RunMaintenanceAsync();
        }
        Assert.Empty(SegmentFilesOf(1));
        using (CreateWriter(schema, Configure)) { }
        using var reader = new LogReader(directory, CreateRegistry(schema));
        var latest = await reader.QueryLatestAsync<Item>(new LogQuery());
        Assert.Equal(new[] { 10, 11, 22 }, latest.Select(e => e.Payload.Number).OrderBy(n => n));
        latest = await reader.QueryLatestAsync<Item>(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(2, "key \"1\"\n") } });
        Assert.Equal(10, Assert.Single(latest).Payload.Number);
    }
}

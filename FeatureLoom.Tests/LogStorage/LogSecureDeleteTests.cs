using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogSecureDeleteTests : LogStorageTestBase
{
    public class Secret
    {
        public int Level { get; set; }
        public string User { get; set; }
        public string Text { get; set; }
    }


    // Hash fields require a full header; their sources are stored in the record header and must be zeroed as well.
    private LogIndexSchema CreateSchema(LogHeaderMode headerMode) => new LogIndexSchema(
        flagNames: new[] { "error" },
        fields: HasFullHeader(headerMode)
            ? new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1), new LogFieldDefinition("user", LogFieldKind.Hash, 4) }
            : new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
        typeIdSize: 1,
        headerMode: headerMode,
        framing: framing);

    private LogRecordFraming framing;

    private static bool HasFullHeader(LogHeaderMode mode) => mode == LogHeaderMode.Full || mode == LogHeaderMode.FullReadable;

    // The codec decodes any bytes (also zeros), so skipping zeroed records must be done by the reader, not by a failing decode.
    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = new LogPayloadType<Secret>(
            (s, stream) => { var bytes = Encoding.UTF8.GetBytes(s.Text); stream.Write(bytes, 0, bytes.Length); },
            segment => { var a = segment.AsArraySegment; return new Secret { Text = Encoding.UTF8.GetString(a.Array, a.Offset, a.Count) }; },
            name: "secret")
            .Field("level", s => (ulong)s.Level);
        if (schema.TryGetFieldIndex("user", out _)) type.Field("user", s => s.User);
        registry.Register(type);
        return registry;
    }

    private LogWriter CreateWriter(LogIndexSchema schema, bool secureDelete) =>
        new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema, Maintenance = { SecureDelete = secureDelete } }, CreateRegistry(schema));

    private LogReader CreateReader(LogIndexSchema schema) => new LogReader(directory, CreateRegistry(schema));

    private string JournalFile => Path.Combine(directory, LogWriter.ZeroingJournalFileName);

    private (LogIndexFileHeader header, long[] positions) ReadIndex(uint sequence)
    {
        var bytes = ReadShared(IndexFile(sequence));
        using var stream = new MemoryStream(bytes);
        var header = LogIndexFileHeader.Read(stream);
        int headerSize = (int)stream.Position;
        int recordSize = header.Schema.RecordSize;
        var positions = new long[(bytes.Length - headerSize) / recordSize];
        for (int i = 0; i < positions.Length; i++) positions[i] = (long)LogIndexRecordCodec.ReadPosition(header.Schema, bytes, headerSize + i * recordSize);
        return (header, positions);
    }

    // Simulates a crash after the deleted flag was persisted but before the record was zeroed.
    private void SetDeletedFlag(uint sequence, uint entryIndex)
    {
        using var stream = new FileStream(IndexFile(sequence), FileMode.Open, FileAccess.ReadWrite);
        var header = LogIndexFileHeader.Read(stream);
        long offset = stream.Position + (long)entryIndex * header.Schema.RecordSize;
        var record = new byte[header.Schema.RecordSize];
        stream.Position = offset;
        Assert.Equal(record.Length, stream.Read(record, 0, record.Length));
        LogIndexRecordCodec.WriteFlags(header.Schema, record, 0, LogIndexRecordCodec.ReadFlags(header.Schema, record, 0) | LogReservedFlags.Deleted);
        stream.Position = offset;
        stream.Write(record, 0, record.Length);
    }

    private void WriteJournal(params LogEntryId[] ids)
    {
        using var stream = new FileStream(JournalFile, FileMode.Create);
        foreach (var id in ids) stream.Write(BitConverter.GetBytes(id.Value), 0, 8);
        // Torn tail of a further id.
        stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
    }

    // Bytes of the record that keep the length information: payload length (0-3) and, in Full modes, the meta length behind the CRC.
    private static bool IsKept(LogHeaderMode mode, long offsetInRecord)
    {
        switch (mode)
        {
            case LogHeaderMode.None: return false;
            case LogHeaderMode.Minimal: return offsetInRecord < 4;
            // Small metadata: the varint meta length takes one byte.
            case LogHeaderMode.Full: return offsetInRecord < 4 || offsetInRecord == 8;
            default: return offsetInRecord < 4 || offsetInRecord == 8 || offsetInRecord == 9;
        }
    }

    // Text records are overwritten with spaces, except the length, the separators and the newline.
    private static string ClearText(string record, LogHeaderMode mode)
    {
        int length = mode == LogHeaderMode.None ? 0 : HasFullHeader(mode) ? 29 : 0;
        string kept = mode == LogHeaderMode.None ? "" : record.Substring(length, record.IndexOf(' ', length) - length);
        return new string(' ', length) + kept + new string(' ', record.Length - length - kept.Length - 1) + "\n";
    }

    private void AssertZeroed(byte[] before, byte[] after, long start, long end, LogHeaderMode mode)
    {
        Assert.Equal(before.Length, after.Length);
        if (framing == LogRecordFraming.Text)
        {
            var latin1 = Encoding.GetEncoding(28591);
            string text = latin1.GetString(before);
            Assert.Equal(text.Substring(0, (int)start) + ClearText(text.Substring((int)start, (int)(end - start)), mode) + text.Substring((int)end), latin1.GetString(after));
            return;
        }
        for (long i = 0; i < before.Length; i++)
        {
            bool inRecord = i >= start && i < end;
            if (!inRecord || IsKept(mode, i - start)) Assert.True(before[i] == after[i], $"Byte {i} changed.");
            else Assert.True(after[i] == 0, $"Byte {i} (record offset {i - start}) is not zeroed.");
        }
    }

    [Theory]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.FullReadable, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Text)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Text)]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Text)]
    public async Task Delete_InActiveSegment_ZeroesRecordExceptLengths(LogHeaderMode mode, LogRecordFraming framing)
    {
        this.framing = framing;
        var schema = CreateSchema(mode);
        using (var writer = CreateWriter(schema, secureDelete: true))
        {
            writer.Append(new Secret { Level = 1, User = "u-alpha", Text = "visible-1" });
            var id = writer.Append(new Secret { Level = 2, User = "u-hidden", Text = "SECRET-PAYLOAD" });
            writer.Append(new Secret { Level = 3, User = "u-gamma", Text = "visible-3" });
            await writer.FlushAsync();
            var before = ReadShared(SegmentFile(1));
            Assert.True(Contains(before, "SECRET-PAYLOAD"));

            Assert.True(await writer.TryDeleteAsync(id));
            Assert.False(await writer.TryDeleteAsync(id));

            var after = ReadShared(SegmentFile(1));
            var (header, positions) = ReadIndex(1);
            Assert.True(header.SecureDelete);
            AssertZeroed(before, after, positions[1], positions[2], mode);
            Assert.False(Contains(after, "SECRET-PAYLOAD"));
            Assert.False(Contains(after, "u-hidden"));
            Assert.False(File.Exists(JournalFile));
        }

        using var reader = CreateReader(schema);
        Assert.Equal(new[] { "visible-1", "visible-3" }, (await reader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));
        // Explicitly including deleted entries still never decodes a zeroed record; index-only counts include it.
        Assert.Equal(new[] { "visible-1", "visible-3" }, (await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0 })).Select(e => e.Payload.Text));
        Assert.Equal(3, await reader.CountAsync(new LogQuery { ExcludedFlags = 0 }));
        if (HasFullHeader(mode))
        {
            Assert.Empty(await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0, FieldFilters = new[] { LogFieldFilter.SourceEquals(1, "u-hidden") } }));
        }
    }

    [Theory]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.FullReadable, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Text)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Text)]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Text)]
    public async Task ZeroedLastRecord_SurvivesTailRecovery(LogHeaderMode mode, LogRecordFraming framing)
    {
        this.framing = framing;
        var schema = CreateSchema(mode);
        using (var writer = CreateWriter(schema, secureDelete: true))
        {
            writer.Append(new Secret { Level = 1, User = "a", Text = "first" });
            var last = writer.Append(new Secret { Level = 2, User = "b", Text = "SECRET-LAST" });
            Assert.True(await writer.TryDeleteAsync(last));
        }

        using (var writer = CreateWriter(schema, secureDelete: true))
        {
            // The zeroed record keeps its length, so recovery doesn't truncate it and ids don't shift.
            var next = writer.Append(new Secret { Level = 3, User = "c", Text = "third" });
            Assert.Equal(new LogEntryId(1, 2), next);
        }

        Assert.False(Contains(ReadShared(SegmentFile(1)), "SECRET-LAST"));
        using var reader = CreateReader(schema);
        Assert.Equal(new[] { "first", "third" }, (await reader.QueryAsync<Secret>(new LogQuery())).Select(e => e.Payload.Text));
    }

    [Theory]
    [InlineData(LogRecordFraming.Binary)]
    [InlineData(LogRecordFraming.Text)]
    public async Task Delete_InClosedSegment_ZeroesRecord(LogRecordFraming framing)
    {
        this.framing = framing;
        var schema = CreateSchema(LogHeaderMode.Full);
        using var writer = CreateWriter(schema, secureDelete: true);
        writer.Append(new Secret { Level = 1, User = "a", Text = "visible-1" });
        var id = writer.Append(new Secret { Level = 2, User = "u-hidden", Text = "SECRET-PAYLOAD" });
        writer.Append(new Secret { Level = 3, User = "c", Text = "visible-3" });
        await writer.RolloverAsync();
        writer.Append(new Secret { Level = 4, User = "d", Text = "visible-4" });
        var before = ReadShared(SegmentFile(1));

        Assert.True(await writer.TryDeleteAsync(id));
        Assert.False(await writer.TryDeleteAsync(id));

        var (_, positions) = ReadIndex(1);
        AssertZeroed(before, ReadShared(SegmentFile(1)), positions[1], positions[2], LogHeaderMode.Full);
        Assert.False(File.Exists(JournalFile));
        using var reader = CreateReader(schema);
        Assert.Equal(new[] { "visible-1", "visible-3", "visible-4" }, (await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0 })).Select(e => e.Payload.Text));
    }

    [Fact]
    public async Task Delete_WithoutSecureDelete_KeepsRecord()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        using var writer = CreateWriter(schema, secureDelete: false);
        var closed = writer.Append(new Secret { Level = 1, User = "a", Text = "SECRET-CLOSED" });
        await writer.RolloverAsync();
        var active = writer.Append(new Secret { Level = 2, User = "b", Text = "SECRET-ACTIVE" });
        await writer.FlushAsync();
        var closedBefore = ReadShared(SegmentFile(1));
        var activeBefore = ReadShared(SegmentFile(2));

        Assert.True(await writer.TryDeleteAsync(closed));
        Assert.True(await writer.TryDeleteAsync(active));

        Assert.Equal(closedBefore, ReadShared(SegmentFile(1)));
        Assert.Equal(activeBefore, ReadShared(SegmentFile(2)));
        Assert.False(ReadIndex(1).header.SecureDelete);
        Assert.False(File.Exists(JournalFile));
        // Without secure delete, explicitly included deleted entries are still readable.
        using var reader = CreateReader(schema);
        Assert.Equal(new[] { "SECRET-CLOSED", "SECRET-ACTIVE" }, (await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0 })).Select(e => e.Payload.Text));
    }

    [Fact]
    public async Task EnablingSecureDelete_FirstDeleteInClosedSegment_ZeroesEarlierDeletedEntries()
    {
        var schema = CreateSchema(LogHeaderMode.Minimal);
        LogEntryId second;
        using (var writer = CreateWriter(schema, secureDelete: false))
        {
            second = writer.Append(new Secret { Level = 1, Text = "SECRET-LATER" });
            writer.Append(new Secret { Level = 2, Text = "visible-2" });
            // The last record of a segment ends at the segment end, not at a following index position.
            var first = writer.Append(new Secret { Level = 3, Text = "SECRET-EARLIER" });
            Assert.True(await writer.TryDeleteAsync(first));
        }

        using (var writer = CreateWriter(schema, secureDelete: true))
        {
            // The setting differs from the active segment's header, so segment 1 was closed without the setting.
            Assert.Equal(2u, writer.ActiveSegmentSequence);
            Assert.False(ReadIndex(1).header.SecureDelete);
            Assert.True(Contains(ReadShared(SegmentFile(1)), "SECRET-EARLIER"));

            Assert.True(await writer.TryDeleteAsync(second));
        }

        var segment = ReadShared(SegmentFile(1));
        Assert.False(Contains(segment, "SECRET-EARLIER"));
        Assert.False(Contains(segment, "SECRET-LATER"));
        Assert.True(Contains(segment, "visible-2"));
        Assert.True(ReadIndex(1).header.SecureDelete);
        using var reader = CreateReader(schema);
        Assert.Equal(new[] { "visible-2" }, (await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0 })).Select(e => e.Payload.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedZeroing_IsCompletedOnOpen(bool closedSegment)
    {
        var schema = CreateSchema(LogHeaderMode.FullReadable);
        LogEntryId deleted, neighbor;
        using (var writer = CreateWriter(schema, secureDelete: true))
        {
            deleted = writer.Append(new Secret { Level = 1, User = "u-hidden", Text = "SECRET-PAYLOAD" });
            neighbor = writer.Append(new Secret { Level = 2, User = "b", Text = "visible-2" });
            if (closedSegment) await writer.RolloverAsync();
            writer.Append(new Secret { Level = 3, User = "c", Text = "visible-3" });
        }
        SetDeletedFlag(deleted.SegmentSequence, deleted.EntryIndex);
        // The journal also names an entry that is not flagged deleted (crash before the flag was written): it stays intact.
        WriteJournal(deleted, neighbor);
        var before = ReadShared(SegmentFile(deleted.SegmentSequence));
        Assert.True(Contains(before, "SECRET-PAYLOAD"));

        using (CreateWriter(schema, secureDelete: true))
        {
            Assert.False(File.Exists(JournalFile));
        }

        var (_, positions) = ReadIndex(deleted.SegmentSequence);
        AssertZeroed(before, ReadShared(SegmentFile(deleted.SegmentSequence)), positions[0], positions[1], LogHeaderMode.FullReadable);
        using var reader = CreateReader(schema);
        Assert.Equal(new[] { "visible-2", "visible-3" }, (await reader.QueryAsync<Secret>(new LogQuery { ExcludedFlags = 0 })).Select(e => e.Payload.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Journal_ForSegmentWithoutSecureDelete_IsIgnored(bool closedSegment)
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        LogEntryId id;
        using (var writer = CreateWriter(schema, secureDelete: false))
        {
            id = writer.Append(new Secret { Level = 1, User = "a", Text = "SECRET-PAYLOAD" });
            if (closedSegment) await writer.RolloverAsync();
        }
        SetDeletedFlag(id.SegmentSequence, id.EntryIndex);
        WriteJournal(id);
        var before = ReadShared(SegmentFile(1));

        using (CreateWriter(schema, secureDelete: false))
        {
            Assert.False(File.Exists(JournalFile));
        }

        Assert.Equal(before, ReadShared(SegmentFile(1)));
    }
}

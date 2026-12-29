using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Segment summaries (segments.sum) must never change query results: they only let the reader skip closed segments without opening them.
// Results are compared to a reference evaluation; tampered summaries prove that segments are actually skipped.
public partial class LogReaderTests
{
    private const int SummarySegmentSize = 150;

    private string SummaryFile => Path.Combine(directory, LogSegmentSummaryFile.FileName);

    // Level offsets in AppendZoneRecord change every 150 records, so every segment holds exactly one level (plus interleaved events).
    private async Task<List<ZoneRecord>> WriteSummarySample(LogIndexSchema schema, int segments, int blockSize = 64)
    {
        var records = new List<ZoneRecord>();
        using var writer = CreateZoneMapWriter(schema, blockSize);
        for (int i = 0; i < segments * SummarySegmentSize; i++)
        {
            if (i > 0 && i % SummarySegmentSize == 0) await writer.RolloverAsync();
            records.Add(AppendZoneRecord(writer, i));
        }
        for (int i = 0; i < records.Count; i += 17)
        {
            Assert.True(await writer.TryDeleteAsync(records[i].Id));
            records[i].Deleted = true;
        }
        return records;
    }

    /// <summary>Returns (sequence, offset, length) of all valid summary entries.</summary>
    private static List<(uint sequence, int offset, int length)> ReadSummaryEntries(byte[] bytes)
    {
        var entries = new List<(uint, int, int)>();
        Assert.True(LogSegmentSummaryFile.TryParseHeader(bytes, bytes.Length, out _));
        int pos = LogSegmentSummaryFile.HeaderSize;
        int length;
        while ((length = LogSegmentSummaryFile.GetValidEntryLength(bytes, pos, bytes.Length - pos)) > 0)
        {
            entries.Add((LittleEndian.ReadUInt32(bytes, pos + 4), pos, length));
            pos += length;
        }
        return entries;
    }

    /// <summary>Changes the last summary entry of <paramref name="sequence"/> and recomputes its checksums.</summary>
    private void TamperSummary(LogIndexSchema schema, uint sequence, Action<byte[], int, int> change)
    {
        var bytes = File.ReadAllBytes(SummaryFile);
        var (_, offset, length) = ReadSummaryEntries(bytes).Last(e => e.sequence == sequence);
        int zoneOffset = offset + 42 + LittleEndian.ReadUInt16(bytes, offset + 40);
        change(bytes, offset, zoneOffset);
        int entrySize = LogZoneMap.GetEntrySize(schema);
        LittleEndian.WriteUInt32(bytes, zoneOffset + entrySize - 4, Crc32C.Compute(bytes, zoneOffset, entrySize - 4));
        LittleEndian.WriteUInt32(bytes, offset + length - 4, Crc32C.Compute(bytes, offset, length - 4));
        File.WriteAllBytes(SummaryFile, bytes);
    }

    /// <summary>Makes the summary of <paramref name="sequence"/> claim that the segment only holds level 200.</summary>
    private void TamperSummaryLevel(LogIndexSchema schema, uint sequence) => TamperSummary(schema, sequence, (bytes, entry, zone) =>
    {
        bytes[zone + LevelFieldOffset(schema)] = 200;
        bytes[zone + LevelFieldOffset(schema) + 1] = 200;
    });

    // Events have no level field, so their stored value is 0.
    private static Func<ZoneRecord, bool> Level(int level) => r => NotDeleted(r) && (r.IsMsg ? r.Level == level : level == 0);

    [Fact]
    public async Task SegmentSummary_WrittenForEveryClosedSegment()
    {
        var schema = CreateSchema();
        await WriteSummarySample(schema, segments: 5);

        var entries = ReadSummaryEntries(File.ReadAllBytes(SummaryFile));
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, entries.Select(e => e.sequence));
        Assert.Equal(File.ReadAllBytes(SummaryFile).Length, LogSegmentSummaryFile.HeaderSize + entries.Sum(e => e.length));
    }

    [Fact]
    public async Task SegmentSummary_QueriesMatchReferenceAcrossManySegments()
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 12);
        using var reader = CreateZoneMapReader(schema);
        await AssertAllFilterShapes(reader, schema, records);

        // Time bounds at, before and after segment boundaries (the summary holds the first and last entry time).
        foreach (int fromIndex in new[] { 0, 149, 150, 151, 450, 1799 })
        {
            foreach (int toIndex in new[] { 150, 300, 301, 1050, 1800 })
            {
                if (toIndex <= fromIndex) continue;
                var from = T0.AddMilliseconds(fromIndex);
                var to = T0.AddMilliseconds(toIndex);
                await AssertQueryMatches(reader, schema, records, new LogQuery { From = from, To = to }, r => NotDeleted(r) && r.Time >= from && r.Time < to);
                await AssertQueryMatches(reader, schema, records, new LogQuery { From = from, To = to, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 2) } },
                    r => Level(2)(r) && r.Time >= from && r.Time < to);
            }
        }
    }

    [Fact]
    public async Task SegmentSummary_NewSegmentsOfConcurrentWriterAreUsed()
    {
        var schema = CreateSchema();
        var records = new List<ZoneRecord>();
        using var writer = CreateZoneMapWriter(schema, 64);
        using var reader = CreateZoneMapReader(schema);
        for (int i = 0; i < 6 * SummarySegmentSize; i++)
        {
            if (i > 0 && i % SummarySegmentSize == 0)
            {
                await writer.RolloverAsync();
                await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }, Level(1));
            }
            records.Add(AppendZoneRecord(writer, i));
        }
        await AssertAllFilterShapes(reader, schema, records);
    }

    [Fact]
    public async Task SegmentSummary_SummariesAreUsedToSkipSegments()
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 4);
        // Segment 2 only holds level 1; the tampered summary claims level 200, so a level-1 query must skip it.
        TamperSummaryLevel(schema, 2);
        // Segment 3 (times 300..449) claims to end before its real first entry, so a query from time 300 must skip it.
        TamperSummary(schema, 3, (bytes, entry, zone) => LittleEndian.WriteUInt64(bytes, entry + 32, (ulong)T0.AddMilliseconds(299).Ticks));

        using var reader = CreateZoneMapReader(schema);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }, r => Level(1)(r) && r.Id.SegmentSequence != 2);
        var from = T0.AddMilliseconds(300);
        await AssertQueryMatches(reader, schema, records, new LogQuery { From = from }, r => NotDeleted(r) && r.Time >= from && r.Id.SegmentSequence != 3);
        // The last (active) segment is never skipped by summary, and point reads don't use summaries.
        Assert.True((await reader.TryReadAsync<Msg>(records.First(r => r.IsMsg && r.Id.SegmentSequence == 2).Id)).found);
    }

    [Theory]
    [InlineData("startTime")]
    [InlineData("indexLength")]
    public async Task SegmentSummary_NotMatchingIndexFile_IsIgnored(string mismatch)
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 3);
        TamperSummaryLevel(schema, 1);
        TamperSummary(schema, 1, (bytes, entry, zone) =>
        {
            int offset = entry + (mismatch == "startTime" ? 8 : 16);
            LittleEndian.WriteUInt64(bytes, offset, LittleEndian.ReadUInt64(bytes, offset) + (mismatch == "startTime" ? (ulong)TimeSpan.TicksPerSecond : 1UL));
        });

        using var reader = CreateZoneMapReader(schema);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } }, Level(0));
    }

    [Fact]
    public async Task SegmentSummary_SegmentAppendedAfterItsSummary_IsNotSkipped()
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 3);
        // Segment 2 only holds level 1; the tampered summary claims level 200.
        TamperSummaryLevel(schema, 2);
        // Simulates a crash after the summary of segment 2 was written but before segment 3 was created.
        foreach (var file in Directory.GetFiles(directory, "segment.0000000003.*")) File.Delete(file);
        records.RemoveAll(r => r.Id.SegmentSequence == 3);

        using (var reader = CreateZoneMapReader(schema))
        {
            // Segment 2 is the last segment now, which is never skipped by summary.
            await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }, Level(1));
        }

        // Reopened without zone maps: segment 2 gets more entries (level 1), and the rollover writes no new summary.
        using (var writer = CreateZoneMapWriter(schema, 0))
        {
            Assert.Equal(2u, writer.ActiveSegmentSequence);
            for (int i = 0; i < 10; i++) records.Add(AppendZoneRecord(writer, 2 * SummarySegmentSize + i, levelOffset: 9));
            await writer.RolloverAsync();
            records.Add(AppendZoneRecord(writer, 3 * SummarySegmentSize));
        }
        Assert.Equal(new uint[] { 1, 2 }, ReadSummaryEntries(File.ReadAllBytes(SummaryFile)).Select(e => e.sequence));

        using (var reader = CreateZoneMapReader(schema))
        {
            // The stale summary of segment 2 claims level 200, but its index length no longer matches.
            await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }, Level(1));
            await AssertAllFilterShapes(reader, schema, records);
        }
    }

    [Fact]
    public async Task SegmentSummary_TornTail_UsesValidPrefixAndIsTruncatedByWriter()
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 3);
        TamperSummaryLevel(schema, 1);
        var bytes = File.ReadAllBytes(SummaryFile);
        File.WriteAllBytes(SummaryFile, bytes.Take(bytes.Length - 5).ToArray());

        using (var reader = CreateZoneMapReader(schema))
        {
            // The (tampered) summary of segment 1 is still valid and used; the torn one of segment 2 is ignored.
            await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } }, r => Level(0)(r) && r.Id.SegmentSequence != 1);
            await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }, Level(1));
        }

        using (var writer = CreateZoneMapWriter(schema, 64))
        {
            records.Add(AppendZoneRecord(writer, 3 * SummarySegmentSize));
            await writer.RolloverAsync();
        }
        bytes = File.ReadAllBytes(SummaryFile);
        var entries = ReadSummaryEntries(bytes);
        Assert.Equal(new uint[] { 1, 3 }, entries.Select(e => e.sequence));
        Assert.Equal(bytes.Length, LogSegmentSummaryFile.HeaderSize + entries.Sum(e => e.length));
    }

    [Theory]
    [InlineData("corruptHeader")]
    [InlineData("foreignLog")]
    [InlineData("corruptEntry")]
    public async Task SegmentSummary_InvalidFile_IsIgnoredAndRecreatedByWriter(string damage)
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 3);
        TamperSummaryLevel(schema, 1);
        var bytes = File.ReadAllBytes(SummaryFile);
        if (damage == "corruptHeader") bytes[10] ^= 0xFF;
        else if (damage == "foreignLog") Array.Copy(LogSegmentSummaryFile.CreateHeader(Guid.NewGuid()), bytes, LogSegmentSummaryFile.HeaderSize);
        else bytes[LogSegmentSummaryFile.HeaderSize + 20] ^= 0xFF;
        File.WriteAllBytes(SummaryFile, bytes);

        using (var reader = CreateZoneMapReader(schema))
        {
            // A foreign header is only detected by the writer; the reader still validates entries against the index files.
            Func<ZoneRecord, bool> expected = damage == "foreignLog" ? r => Level(0)(r) && r.Id.SegmentSequence != 1 : Level(0);
            await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } }, expected);
        }

        Guid logId;
        using (var writer = CreateZoneMapWriter(schema, 64))
        {
            logId = writer.LogId;
            records.Add(AppendZoneRecord(writer, 3 * SummarySegmentSize));
            await writer.RolloverAsync();
        }
        bytes = File.ReadAllBytes(SummaryFile);
        Assert.True(LogSegmentSummaryFile.TryParseHeader(bytes, bytes.Length, out var fileLogId));
        Assert.Equal(logId, fileLogId);
        Assert.Equal(new uint[] { 3 }, ReadSummaryEntries(bytes).Select(e => e.sequence));

        using (var reader = CreateZoneMapReader(schema))
        {
            await AssertAllFilterShapes(reader, schema, records);
        }
    }

    [Fact]
    public async Task SegmentSummary_MissingFile_QueriesMatchReference()
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 4);
        using var reader = CreateZoneMapReader(schema);
        await AssertAllFilterShapes(reader, schema, records);
        File.Delete(SummaryFile);
        await AssertAllFilterShapes(reader, schema, records);
    }

    [Fact]
    public async Task SegmentSummary_DisabledZoneMaps_WritesNoSummaries()
    {
        var schema = CreateSchema();
        var records = await WriteSummarySample(schema, segments: 3, blockSize: 0);
        Assert.False(File.Exists(SummaryFile));
        using var reader = CreateZoneMapReader(schema);
        await AssertAllFilterShapes(reader, schema, records);
    }

    [Fact]
    public async Task SegmentSummary_EmptiedFolder_DeletesSummaries()
    {
        var schema = CreateSchema();
        await WriteSummarySample(schema, segments: 3);
        Assert.True(File.Exists(SummaryFile));
        foreach (var file in Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*")) File.Delete(file);

        using (var writer = CreateZoneMapWriter(schema, 64))
        {
            Assert.Equal(1u, writer.ActiveSegmentSequence);
            Assert.False(File.Exists(SummaryFile));
        }
    }

    [Fact]
    public async Task SegmentSummary_SchemaChange_QueriesMatchReference()
    {
        var oldSchema = CreateSchema();
        var newSchema = CreateSchema(withAudit: true);
        var records = await WriteSummarySample(oldSchema, segments: 3);
        using (var writer = CreateZoneMapWriter(newSchema, 64, true))
        {
            for (int i = 3 * SummarySegmentSize; i < 6 * SummarySegmentSize; i++)
            {
                if (i % SummarySegmentSize == 0 && i > 3 * SummarySegmentSize) await writer.RolloverAsync();
                records.Add(AppendZoneRecord(writer, i));
            }
        }
        // Segment 3 (old schema) is closed by the schema change, so it gets a summary too.
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5 }, ReadSummaryEntries(File.ReadAllBytes(SummaryFile)).Select(e => e.sequence));

        using var reader = CreateZoneMapReader(newSchema);
        Assert.True(newSchema.TryGetFlagMask("audit", out ulong audit));
        await AssertQueryMatches(reader, newSchema, records, new LogQuery { RequiredFlags = audit }, r => false);
        await AssertAllFilterShapes(reader, newSchema, records);
    }

    // The reader reuses the filter of the previous segment while the schema stays the same, so it must notice every change.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlternatingSchemas_QueriesMatchReference(bool withSummaries)
    {
        var plain = CreateSchema();
        var audited = CreateSchema(withAudit: true);
        var records = new List<ZoneRecord>();
        int next = 0;
        foreach (var schema in new[] { plain, audited, plain, plain, audited })
        {
            using var writer = CreateZoneMapWriter(schema, 64, true);
            for (int segment = 0; segment < 2; segment++)
            {
                await writer.RolloverAsync();
                for (int i = 0; i < SummarySegmentSize; i++) records.Add(AppendZoneRecord(writer, next++));
            }
        }
        if (!withSummaries) File.Delete(SummaryFile);

        using var reader = CreateZoneMapReader(audited);
        Assert.True(audited.TryGetFlagMask("audit", out ulong audit));
        await AssertQueryMatches(reader, audited, records, new LogQuery { RequiredFlags = audit }, r => false);
        await AssertQueryMatches(reader, audited, records, new LogQuery { ExcludedFlags = audit | LogReservedFlags.Deleted }, NotDeleted);
        await AssertAllFilterShapes(reader, audited, records);
    }
}

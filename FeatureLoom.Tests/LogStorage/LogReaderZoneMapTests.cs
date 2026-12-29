using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Zone maps (block summaries in .zmp files) must never change query results: they only let the reader skip blocks.
// Results are compared to a reference evaluation; tampered summaries prove that blocks are actually skipped.
public partial class LogReaderTests
{
    public class Event
    {
        public DateTime Time { get; set; }
        public int Code { get; set; }
    }

    private sealed class ZoneRecord
    {
        public LogEntryId Id;
        public DateTime Time;
        public bool IsMsg;
        public int Level;
        public string User;
        public bool Error;
        public bool Deleted;
    }

    private LogPayloadTypeRegistry CreateZoneMapRegistry(LogIndexSchema schema)
    {
        var registry = CreateRegistry(schema);
        if (!registry.TryGet<Event>(out _)) registry.Register(new LogPayloadType<Event>(name: "event").Timestamp(e => e.Time));
        return registry;
    }

    private LogWriter CreateZoneMapWriter(LogIndexSchema schema, int blockSize, bool updateLog = false) =>
        new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema, UpdateExistingLog = updateLog, ZoneMapBlockSize = blockSize, Flush = new LogFlushPolicy { FlushToDisk = false } }, CreateZoneMapRegistry(schema));

    private LogReader CreateZoneMapReader(LogIndexSchema schema) => new LogReader(directory, CreateZoneMapRegistry(schema));

    // Levels are clustered (runs of 150 records), so level filters can skip blocks; events are interleaved for type filters.
    private static ZoneRecord AppendZoneRecord(LogWriter writer, int i, int levelOffset = 0)
    {
        var time = T0.AddMilliseconds(i);
        if (i % 97 == 5)
        {
            return new ZoneRecord { Id = writer.Append(new Event { Time = time, Code = i }), Time = time, Level = -1 };
        }
        int level = (i / 150 + levelOffset) % 10;
        var msg = new Msg { Time = time, Level = level, User = "u" + (i % 7) };
        return new ZoneRecord { Id = writer.Append(msg), Time = time, IsMsg = true, Level = level, User = msg.User, Error = level > 3 };
    }

    /// <summary>Three segments (two closed, one active with a partial block) with some deleted entries.</summary>
    private async Task<List<ZoneRecord>> WriteZoneMapSample(LogIndexSchema schema, int blockSize)
    {
        var records = new List<ZoneRecord>();
        using var writer = CreateZoneMapWriter(schema, blockSize);
        for (int i = 0; i < 4000; i++)
        {
            if (i == 1500 || i == 3000) await writer.RolloverAsync();
            records.Add(AppendZoneRecord(writer, i));
        }
        for (int i = 0; i < records.Count; i += 13) records[i].Deleted = true;
        var deleted = records.Where(r => r.Deleted).Select(r => r.Id).ToList();
        Assert.Equal(deleted.Count, await writer.TryDeleteManyAsync(deleted));
        return records;
    }

    private static readonly Func<ZoneRecord, bool> NotDeleted = r => !r.Deleted;

    private static async Task AssertQueryMatches(LogReader reader, LogIndexSchema schema, List<ZoneRecord> records, LogQuery query, Func<ZoneRecord, bool> predicate)
    {
        foreach (bool reverse in new[] { false, true })
        {
            foreach (int? limit in new int?[] { null, 1, 7, 500 })
            {
                query.Reverse = reverse;
                query.Limit = limit;
                IEnumerable<ZoneRecord> expected = records.Where(predicate);
                if (reverse) expected = expected.Reverse();
                if (limit.HasValue) expected = expected.Take(limit.Value);
                var expectedIds = expected.Select(r => r.Id.Value).ToList();

                var infos = await reader.QueryInfoAsync(query);
                Assert.Equal(expectedIds, infos.Select(e => e.Id.Value).ToList());
                Assert.Equal(records.Where(predicate).Count(), await reader.CountAsync(new LogQuery
                {
                    From = query.From, To = query.To, RequiredFlags = query.RequiredFlags, ExcludedFlags = query.ExcludedFlags,
                    FieldFilters = query.FieldFilters, TypeIds = query.TypeIds
                }));
            }
        }
    }

    private static ushort TypeIdOf<T>(LogReader reader)
    {
        Assert.True(reader.PayloadTypes.TryGet<T>(out var type));
        return type.TypeId;
    }

    private async Task AssertAllFilterShapes(LogReader reader, LogIndexSchema schema, List<ZoneRecord> records)
    {
        Assert.True(schema.TryGetFlagMask("error", out ulong errorFlag));
        ushort msgType = TypeIdOf<Msg>(reader), eventType = TypeIdOf<Event>(reader);
        var userHash = (Func<string, bool>)(u => u == "u3");

        await AssertQueryMatches(reader, schema, records, new LogQuery(), NotDeleted);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) } }, r => NotDeleted(r) && r.IsMsg && r.Level == 3);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } }, r => NotDeleted(r) && (r.Level == 0 || !r.IsMsg));
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(0, 2, 4) } }, r => NotDeleted(r) && r.IsMsg && r.Level >= 2 && r.Level <= 4);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(0, 9, 100_000) } }, r => NotDeleted(r) && r.IsMsg && r.Level == 9);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(0, 256, 300) } }, r => false);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(1, "u3") } }, r => NotDeleted(r) && r.IsMsg && userHash(r.User));
        await AssertQueryMatches(reader, schema, records, new LogQuery { RequiredFlags = errorFlag }, r => NotDeleted(r) && r.Error);
        await AssertQueryMatches(reader, schema, records, new LogQuery { ExcludedFlags = errorFlag | LogReservedFlags.Deleted }, r => NotDeleted(r) && !r.Error);
        await AssertQueryMatches(reader, schema, records, new LogQuery { RequiredFlags = LogReservedFlags.Deleted, ExcludedFlags = 0 }, r => r.Deleted);
        await AssertQueryMatches(reader, schema, records, new LogQuery { RequiredFlags = errorFlag | LogReservedFlags.Deleted, ExcludedFlags = 0 }, r => r.Deleted && r.Error);
        await AssertQueryMatches(reader, schema, records, new LogQuery { TypeIds = new[] { eventType } }, r => NotDeleted(r) && !r.IsMsg);
        await AssertQueryMatches(reader, schema, records, new LogQuery { TypeIds = new[] { msgType }, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 6) } }, r => NotDeleted(r) && r.IsMsg && r.Level == 6);
        var from = T0.AddMilliseconds(1200);
        var to = T0.AddMilliseconds(3300);
        await AssertQueryMatches(reader, schema, records, new LogQuery { From = from, To = to, FieldFilters = new[] { LogFieldFilter.ValueRange(0, 1, 2) } },
            r => NotDeleted(r) && r.IsMsg && r.Level >= 1 && r.Level <= 2 && r.Time >= from && r.Time < to);

        // Typed queries filter by type id, which also uses the zone map.
        var errors = await reader.QueryAsync<Msg>(new LogQuery { Reverse = true, RequiredFlags = errorFlag, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 7) } });
        Assert.Equal(records.Where(r => NotDeleted(r) && r.IsMsg && r.Level == 7).Reverse().Select(r => r.Id.Value), errors.Select(e => e.Info.Id.Value));
        Assert.All(errors, e => Assert.Equal(7, e.Payload.Level));
    }

    private string GetZoneMapFile(uint sequence) => Assert.Single(Directory.GetFiles(directory, $"segment.{sequence:D10}.*{LogSegmentFiles.ZoneMapExtension}"));

    private static int LevelFieldOffset(LogIndexSchema schema) => 4 + 2 * schema.FlagSize + 2 * schema.TypeIdSize;

    /// <summary>Rewrites the level min/max of a zone map entry (with a valid checksum), so the block claims to hold only that level.</summary>
    private static void TamperLevel(string file, LogIndexSchema schema, int entry, byte level)
    {
        var bytes = File.ReadAllBytes(file);
        int entrySize = LogZoneMap.GetEntrySize(schema);
        int offset = LogZoneMap.HeaderSize + entry * entrySize;
        bytes[offset + LevelFieldOffset(schema)] = level;
        bytes[offset + LevelFieldOffset(schema) + 1] = level;
        LittleEndian.WriteUInt32(bytes, offset + entrySize - 4, Crc32C.Compute(bytes, offset, entrySize - 4));
        File.WriteAllBytes(file, bytes);
    }

    [Fact]
    public async Task ZoneMap_QueriesMatchReferenceForAllFilterShapes()
    {
        var schema = CreateSchema();
        var records = await WriteZoneMapSample(schema, blockSize: 64);
        Assert.Equal(3, Directory.GetFiles(directory, "*" + LogSegmentFiles.ZoneMapExtension).Length);
        using var reader = CreateZoneMapReader(schema);
        await AssertAllFilterShapes(reader, schema, records);
    }

    [Fact]
    public async Task ZoneMap_Disabled_WritesNoFilesAndQueriesMatchReference()
    {
        var schema = CreateSchema();
        var records = await WriteZoneMapSample(schema, blockSize: 0);
        Assert.Empty(Directory.GetFiles(directory, "*" + LogSegmentFiles.ZoneMapExtension));
        using var reader = CreateZoneMapReader(schema);
        await AssertAllFilterShapes(reader, schema, records);
    }

    [Fact]
    public async Task ZoneMap_SummariesAreUsedToSkipBlocks()
    {
        var schema = CreateSchema();
        var records = await WriteZoneMapSample(schema, blockSize: 64);
        // Block 0 of segment 1 only holds level 0; the tampered summary claims level 200, so a level-0 query must skip it.
        TamperLevel(GetZoneMapFile(1), schema, 0, 200);
        using var reader = CreateZoneMapReader(schema);
        var query = new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } };
        await AssertQueryMatches(reader, schema, records, query,
            r => NotDeleted(r) && (r.Level == 0 || !r.IsMsg) && !(r.Id.SegmentSequence == 1 && r.Id.EntryIndex < 64));
    }

    [Fact]
    public async Task ZoneMap_LoadingStopsAtCorruptEntry()
    {
        var schema = CreateSchema();
        var records = await WriteZoneMapSample(schema, blockSize: 64);
        string file = GetZoneMapFile(1);
        // Entry 3 claims a wrong level, but entry 2 is corrupt, so entries from 2 on must not be used.
        TamperLevel(file, schema, 3, 200);
        var bytes = File.ReadAllBytes(file);
        // Corrupts the level min (not the count, whose range check would also reject the entry), so only the checksum detects it.
        bytes[LogZoneMap.HeaderSize + 2 * LogZoneMap.GetEntrySize(schema) + LevelFieldOffset(schema)] ^= 0xFF;
        File.WriteAllBytes(file, bytes);

        using var reader = CreateZoneMapReader(schema);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }, r => NotDeleted(r) && r.IsMsg && r.Level == 1);
    }

    [Fact]
    public async Task ZoneMap_CorruptHeaderOrMissingFile_IsIgnored()
    {
        var schema = CreateSchema();
        var records = await WriteZoneMapSample(schema, blockSize: 64);
        string file = GetZoneMapFile(1);
        TamperLevel(file, schema, 0, 200);
        var bytes = File.ReadAllBytes(file);
        bytes[10] ^= 0xFF;
        File.WriteAllBytes(file, bytes);
        File.Delete(GetZoneMapFile(2));

        using var reader = CreateZoneMapReader(schema);
        await AssertAllFilterShapes(reader, schema, records);
    }

    [Fact]
    public async Task ZoneMap_Rollover_SummarizesPartialLastBlock()
    {
        var schema = CreateSchema();
        using (var writer = CreateZoneMapWriter(schema, 16))
        {
            for (int i = 0; i < 100; i++) AppendZoneRecord(writer, i);
            await writer.RolloverAsync();
            for (int i = 100; i < 110; i++) AppendZoneRecord(writer, i);
        }

        int entrySize = LogZoneMap.GetEntrySize(schema);
        var closed = File.ReadAllBytes(GetZoneMapFile(1));
        Assert.Equal(LogZoneMap.HeaderSize + 7 * entrySize, closed.Length);
        for (int e = 0; e < 7; e++) Assert.True(LogZoneMap.IsValidEntry(closed, LogZoneMap.HeaderSize + e * entrySize, entrySize));
        Assert.Equal(4u, LittleEndian.ReadUInt32(closed, LogZoneMap.HeaderSize + 6 * entrySize));
        // The active segment only has complete blocks; dispose writes no partial entry.
        Assert.Equal(LogZoneMap.HeaderSize, new FileInfo(GetZoneMapFile(2)).Length);
    }

    [Fact]
    public async Task ZoneMap_Recovery_DropsEntriesBeyondRecoveredIndexAndRebuilds()
    {
        var schema = CreateSchema();
        var records = new List<ZoneRecord>();
        using (var writer = CreateZoneMapWriter(schema, 16))
        {
            for (int i = 0; i < 100; i++) records.Add(AppendZoneRecord(writer, i));
        }
        int entrySize = LogZoneMap.GetEntrySize(schema);
        Assert.Equal(LogZoneMap.HeaderSize + 6 * entrySize, new FileInfo(GetZoneMapFile(1)).Length);

        // Simulates a power loss that lost the tail of index and segment: only 40 records survive, but the zone map still summarizes 96.
        string indexFile = Assert.Single(Directory.GetFiles(directory, "*" + LogSegmentFiles.IndexExtension));
        long indexHeaderSize;
        var lostRecord = new byte[schema.RecordSize];
        using (var stream = new FileStream(indexFile, FileMode.Open, FileAccess.ReadWrite))
        {
            LogIndexFileHeader.Read(stream);
            indexHeaderSize = stream.Position;
            stream.Position += 40L * schema.RecordSize;
            Assert.Equal(lostRecord.Length, stream.Read(lostRecord, 0, lostRecord.Length));
            stream.SetLength(indexHeaderSize + 40L * schema.RecordSize);
        }
        using (var stream = new FileStream(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension), FileMode.Open, FileAccess.Write))
        {
            stream.SetLength((long)LogIndexRecordCodec.ReadPosition(schema, lostRecord, 0));
        }
        records.RemoveRange(40, 60);

        // New records with other levels reuse the entry indexes of the lost ones; stale summaries would hide them.
        using (var writer = CreateZoneMapWriter(schema, 16))
        {
            for (int i = 100; i < 160; i++) records.Add(AppendZoneRecord(writer, i, levelOffset: 5));
        }

        var bytes = File.ReadAllBytes(GetZoneMapFile(1));
        Assert.Equal(LogZoneMap.HeaderSize + 6 * entrySize, bytes.Length);
        for (int e = 0; e < 6; e++) Assert.True(LogZoneMap.IsValidEntry(bytes, LogZoneMap.HeaderSize + e * entrySize, entrySize));

        using var reader = CreateZoneMapReader(schema);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 5) } }, r => r.IsMsg && r.Level == 5);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } }, r => r.Level == 0 || !r.IsMsg);
    }

    [Fact]
    public async Task ZoneMap_Recovery_RecreatesMissingFile()
    {
        var schema = CreateSchema();
        var records = new List<ZoneRecord>();
        using (var writer = CreateZoneMapWriter(schema, 16))
        {
            for (int i = 0; i < 100; i++) records.Add(AppendZoneRecord(writer, i));
        }
        File.Delete(GetZoneMapFile(1));
        using (var writer = CreateZoneMapWriter(schema, 16))
        {
            for (int i = 100; i < 150; i++) records.Add(AppendZoneRecord(writer, i, levelOffset: 3));
        }

        int entrySize = LogZoneMap.GetEntrySize(schema);
        var bytes = File.ReadAllBytes(GetZoneMapFile(1));
        Assert.Equal(LogZoneMap.HeaderSize + 150 / 16 * entrySize, bytes.Length);
        for (int e = 0; e < 150 / 16; e++) Assert.True(LogZoneMap.IsValidEntry(bytes, LogZoneMap.HeaderSize + e * entrySize, entrySize));

        using var reader = CreateZoneMapReader(schema);
        await AssertQueryMatches(reader, schema, records, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) } }, r => r.IsMsg && r.Level == 3);
    }

    [Fact]
    public async Task ZoneMap_ActiveSegment_NewBlocksBecomeVisibleToOpenReader()
    {
        var schema = CreateSchema();
        var records = new List<ZoneRecord>();
        using var writer = CreateZoneMapWriter(schema, 16);
        using var reader = CreateZoneMapReader(schema);
        var query = new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(0, 1, 1) } };
        for (int round = 0; round < 4; round++)
        {
            for (int i = round * 200; i < (round + 1) * 200; i++) records.Add(AppendZoneRecord(writer, i));
            await AssertQueryMatches(reader, schema, records, query, r => r.IsMsg && r.Level == 1);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(LogZoneMap.MinBlockSize - 1)]
    [InlineData(LogZoneMap.MaxBlockSize + 1)]
    public void ZoneMap_InvalidBlockSize_Throws(int blockSize)
    {
        var schema = CreateSchema();
        Assert.Throws<ArgumentException>(() => CreateZoneMapWriter(schema, blockSize));
    }

    [Fact]
    public void ValueRange_RejectsInvertedBounds()
    {
        Assert.Throws<ArgumentException>(() => LogFieldFilter.ValueRange(0, 5, 4));
        var filter = LogFieldFilter.ValueRange(0, 4, 5);
        Assert.Equal(4ul, filter.Value);
        Assert.Equal(5ul, filter.MaxValue);
        Assert.Equal(3ul, LogFieldFilter.ValueEquals(0, 3).MaxValue);
    }
}

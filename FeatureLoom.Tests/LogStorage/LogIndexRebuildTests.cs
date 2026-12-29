using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>
/// Lost and damaged index files are rebuilt from the segment files when a log is opened. Most tests compare the rebuilt files byte by byte
/// with the original ones, because every index record and zone map entry can be derived from the segment records (except deleted flags).
/// </summary>
public class LogIndexRebuildTests : LogStorageTestBase
{
    private const int EntriesPerSegment = 40;
    private const int ZoneMapBlockSize = 16;
    private static readonly DateTime T0 = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);

    public class Item
    {
        public DateTime Time { get; set; }
        public int Number { get; set; }
        public string Tag { get; set; }
        public string Sensor { get; set; }
        public ulong Counter { get; set; }
        public ulong Rest { get; set; }
    }

    public class Note
    {
        public DateTime Time { get; set; }
    }

    public enum Damage
    {
        Missing,
        HeaderCorrupt,
        HeaderTruncated,
        HeaderZeroed,
        /// <summary> The header with the creation time as base time, which the first append replaces. </summary>
        HeaderReverted,
        NoRecords,
        TailTruncated,
        TailTorn,
        TailZeroed,
        /// <summary> Only time and position of the last record are left. </summary>
        LastRecordZeroed,
        AllRecordsZeroed
    }

    public static IEnumerable<object[]> Damages() =>
        from format in new[] { (Mode: LogHeaderMode.Full, Framing: LogRecordFraming.Binary), (Mode: LogHeaderMode.FullReadable, Framing: LogRecordFraming.Binary), (Mode: LogHeaderMode.Full, Framing: LogRecordFraming.Text) }
        from damage in (Damage[])Enum.GetValues(typeof(Damage))
        from sequence in new uint[] { 2, 3 }
        select new object[] { format.Mode, format.Framing, damage, sequence };

    private LogRecordFraming framing;

    private LogIndexSchema CreateSchema(LogHeaderMode mode, bool extraField = false)
    {
        var fields = new List<LogFieldDefinition>
        {
            new LogFieldDefinition("number", LogFieldKind.Raw, 4),
            new LogFieldDefinition("counter", LogFieldKind.Ascending, 8),
            new LogFieldDefinition("rest", LogFieldKind.Descending, 4),
        };
        if (mode != LogHeaderMode.Minimal && mode != LogHeaderMode.None)
        {
            fields.Add(new LogFieldDefinition("tag", LogFieldKind.Hash, 4));
            fields.Add(new LogFieldDefinition("sensor", LogFieldKind.Handle, 2));
        }
        if (extraField) fields.Insert(0, new LogFieldDefinition("extra", LogFieldKind.Raw, 2));
        return new LogIndexSchema(new[] { "even" }, fields, headerMode: mode, framing: framing, typeIdSize: 1);
    }

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        var type = new LogPayloadType<Item>(name: "item").Timestamp(i => i.Time).Flag("even", i => i.Number % 2 == 0)
            .Field("number", i => (ulong)i.Number).Field("counter", i => i.Counter).Field("rest", i => i.Rest);
        if (schema.TryGetFieldIndex("tag", out _)) type.Field("tag", i => i.Tag).Field("sensor", i => i.Sensor);
        if (schema.TryGetFieldIndex("extra", out _)) type.Field("extra", i => (ulong)i.Number % 7);
        registry.Register(type);
        registry.Register(new LogPayloadType<Note>(name: "note").Timestamp(n => n.Time));
        return registry;
    }

    private LogWriter CreateWriter(LogHeaderMode mode = LogHeaderMode.Full, Action<LogStorageOptions> configure = null, LogIndexSchema schema = null)
    {
        schema ??= CreateSchema(mode);
        var options = new LogStorageOptions
        {
            Directory = directory,
            Schema = schema,
            ZoneMapBlockSize = ZoneMapBlockSize,
            Rotation = { MaxSegmentAge = null },
            Maintenance = { AutoRun = false }
        };
        configure?.Invoke(options);
        return new LogWriter(options, CreateRegistry(schema));
    }

    private LogReader CreateReader(LogHeaderMode mode = LogHeaderMode.Full, LogIndexSchema schema = null) => new LogReader(directory, CreateRegistry(schema ?? CreateSchema(mode)));

    // Timestamps, counters and rests violate their order sometimes; tags and sensors are missing sometimes.
    private static Item CreateItem(int number) => new Item
    {
        Number = number,
        Time = T0.AddSeconds(number * 10 - (number % 7 == 3 ? 25 : 0)),
        Tag = number % 5 == 0 ? null : "tag" + number % 11,
        Sensor = number % 6 == 0 ? null : "sensor" + number % 13,
        Counter = (ulong)(1000 + number * 3 - (number % 8 == 5 ? 20 : 0)),
        Rest = (ulong)(100000 - number * 3 + (number % 9 == 4 ? 20 : 0))
    };

    private static async Task Fill(LogWriter writer, int segments, int first = 0)
    {
        for (int segment = 0; segment < segments; segment++)
        {
            if (segment > 0) await writer.RolloverAsync();
            for (int i = 0; i < EntriesPerSegment; i++) writer.Append(CreateItem(first + segment * EntriesPerSegment + i));
        }
    }

    private static int[] Numbers(LogReader reader) => reader.QueryAsync<Item>(new LogQuery()).Result.Select(e => e.Payload.Number).ToArray();

    private static int[] Numbers(LogReader reader, LogQuery query) => reader.QueryAsync<Item>(query).Result.Select(e => e.Payload.Number).ToArray();

    private static LogIndexFileHeader ReadHeader(string indexFile, out int size)
    {
        using var stream = new FileStream(indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var header = LogIndexFileHeader.Read(stream);
        size = (int)stream.Position;
        return header;
    }

    private static void Apply(string indexFile, Damage damage)
    {
        if (damage == Damage.Missing)
        {
            File.Delete(indexFile);
            return;
        }
        var header = ReadHeader(indexFile, out int headerSize);
        var data = File.ReadAllBytes(indexFile);
        int recordSize = header.Schema.RecordSize;
        int tail = headerSize + 17 * recordSize;
        switch (damage)
        {
            case Damage.HeaderCorrupt: data[headerSize / 2] ^= 1; break;
            case Damage.HeaderTruncated: data = data.Take(headerSize / 2).ToArray(); break;
            case Damage.HeaderZeroed: Array.Clear(data, 0, headerSize); break;
            case Damage.HeaderReverted:
                data = new LogIndexFileHeader(header.Schema, header.SegmentSequence, DateTime.UtcNow, header.SecureDelete, header.LogId).ToBytes();
                break;
            case Damage.NoRecords: data = data.Take(headerSize).ToArray(); break;
            case Damage.TailTruncated: data = data.Take(tail).ToArray(); break;
            case Damage.TailTorn: data = data.Take(tail + recordSize / 2).ToArray(); break;
            case Damage.TailZeroed: Array.Clear(data, tail + recordSize / 2, data.Length - tail - recordSize / 2); break;
            case Damage.LastRecordZeroed: Array.Clear(data, data.Length - recordSize + 8, recordSize - 8); break;
            case Damage.AllRecordsZeroed: Array.Clear(data, headerSize, data.Length - headerSize); break;
        }
        File.WriteAllBytes(indexFile, data);
    }

    private string DamagedCopy(uint sequence) => IndexFile(sequence) + ".damaged";

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task DamagedIndex_IsRebuiltIdentically(LogHeaderMode mode, LogRecordFraming framing, Damage damage, uint sequence)
    {
        this.framing = framing;
        using (var writer = CreateWriter(mode))
        {
            await Fill(writer, 3);
            writer.Append(new Note { Time = T0.AddDays(1) });
        }
        string indexFile = IndexFile(sequence);
        string zoneMapFile = Path.ChangeExtension(indexFile, LogSegmentFiles.ZoneMapExtension);
        var index = File.ReadAllBytes(indexFile);
        var zoneMap = File.ReadAllBytes(zoneMapFile);
        var segment = File.ReadAllBytes(SegmentFile(sequence));
        Apply(indexFile, damage);
        if (damage == Damage.Missing) File.Delete(zoneMapFile);

        using (var writer = CreateWriter(mode)) { }
        Assert.Equal(index, File.ReadAllBytes(indexFile));
        Assert.Equal(segment, File.ReadAllBytes(SegmentFile(sequence)));
        if (sequence == 2) Assert.Equal(zoneMap, File.ReadAllBytes(zoneMapFile));

        using (var writer = CreateWriter(mode))
        {
            Assert.Equal(new LogEntryId(3, EntriesPerSegment + 1), writer.Append(CreateItem(1000)));
        }
        using var reader = CreateReader(mode);
        Assert.Equal(Enumerable.Range(0, 3 * EntriesPerSegment).Append(1000), Numbers(reader));
        Assert.Equal(new[] { 45 }, Numbers(reader, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 45) } }));
        Assert.Equal(Enumerable.Range(0, 3 * EntriesPerSegment).Where(n => n % 13 == 4 && n % 6 != 0),
            Numbers(reader, new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(4, "sensor4") } }));
    }

    [Fact]
    public async Task PartiallyZeroedLastRecord_OfClosedSegment_IsRebuilt()
    {
        using (var writer = CreateWriter()) await Fill(writer, 2);
        string indexFile = IndexFile(1);
        var index = File.ReadAllBytes(indexFile);
        int recordSize = ReadHeader(indexFile, out _).Schema.RecordSize;
        for (int zeroed = 1; zeroed <= recordSize; zeroed++)
        {
            var data = (byte[])index.Clone();
            Array.Clear(data, data.Length - zeroed, zeroed);
            File.WriteAllBytes(indexFile, data);
            CreateWriter().Dispose();
            Assert.True(index.SequenceEqual(File.ReadAllBytes(indexFile)), $"{zeroed} bytes zeroed");
        }
    }

    [Fact]
    public async Task AllIndexesAndOptionalFilesLost_LogIsRestored()
    {
        using (var writer = CreateWriter()) await Fill(writer, 4);
        var expected = Enumerable.Range(1, 4).Select(s => File.ReadAllBytes(IndexFile((uint)s))).ToArray();
        var indexFiles = Enumerable.Range(1, 4).Select(s => IndexFile((uint)s)).ToArray();
        foreach (var file in Directory.GetFiles(directory))
        {
            string name = Path.GetFileName(file);
            if (!name.EndsWith(LogSegmentFiles.SegmentExtension) && name != LogPayloadTypeMap.FileName && name != LogSchemaFile.FileName) File.Delete(file);
        }

        using (var writer = CreateWriter()) { }
        // The handles are assigned in the same order as before.
        for (int i = 0; i < 4; i++) Assert.Equal(expected[i], File.ReadAllBytes(indexFiles[i]));
        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(0, 4 * EntriesPerSegment), Numbers(reader));
    }

    [Fact]
    public async Task ReplacedIndex_IsKeptAsDamagedFile()
    {
        using (var writer = CreateWriter()) await Fill(writer, 2);
        Apply(IndexFile(1), Damage.HeaderCorrupt);
        var damaged = File.ReadAllBytes(IndexFile(1));
        CreateWriter().Dispose();
        Assert.Equal(damaged, File.ReadAllBytes(DamagedCopy(1)));

        // It belongs to the segment, so it is removed with it.
        using (var writer = CreateWriter(configure: o => o.Retention.MaxSegmentCount = 0)) await writer.RunMaintenanceAsync();
        Assert.Equal(new uint[] { 2 }, FileSequences());
    }

    [Theory]
    [InlineData(Damage.HeaderCorrupt, true)]
    [InlineData(Damage.TailTruncated, true)]
    [InlineData(Damage.Missing, false)]
    public async Task DeletedEntries_StayDeletedIfTheirIndexRecordIsReadable(Damage damage, bool kept)
    {
        using (var writer = CreateWriter())
        {
            await Fill(writer, 2);
            foreach (uint sequence in new uint[] { 1, 2 }) Assert.True(await writer.TryDeleteAsync(new LogEntryId(sequence, 3)));
        }
        Apply(IndexFile(1), damage);
        Apply(IndexFile(2), damage);

        CreateWriter().Dispose();
        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(0, 2 * EntriesPerSegment).Where(n => !kept || n % EntriesPerSegment != 3), Numbers(reader));
    }

    [Theory]
    [InlineData(Damage.Missing)]
    [InlineData(Damage.HeaderCorrupt)]
    [InlineData(Damage.TailZeroed)]
    [InlineData(Damage.LastRecordZeroed)]
    [InlineData(Damage.AllRecordsZeroed)]
    public async Task SecureDeletedEntries_StayDeleted(Damage damage)
    {
        void SecureDelete(LogStorageOptions o) => o.Maintenance.SecureDelete = true;
        // The first and the last entry of a segment have no neighbor to copy the time from.
        var deleted = new uint[] { 0, 3, 30, EntriesPerSegment - 1 };
        using (var writer = CreateWriter(configure: SecureDelete))
        {
            await Fill(writer, 2);
            foreach (uint sequence in new uint[] { 1, 2 })
                foreach (uint i in deleted) Assert.True(await writer.TryDeleteAsync(new LogEntryId(sequence, i)));
        }
        Apply(IndexFile(1), damage);
        Apply(IndexFile(2), damage);

        using (var writer = CreateWriter(configure: SecureDelete))
        {
            // The header still marks secure delete, so no new segment is started.
            Assert.Equal(new LogEntryId(2, EntriesPerSegment), writer.Append(CreateItem(1000)));
            // Not readable, but still there and already deleted.
            Assert.Equal(0, await writer.TryDeleteManyAsync(new uint[] { 1, 2 }.SelectMany(s => deleted.Select(i => new LogEntryId(s, i))).ToList()));
        }
        Assert.True(ReadHeader(IndexFile(1), out _).SecureDelete);
        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(0, 2 * EntriesPerSegment).Where(n => !deleted.Contains((uint)(n % EntriesPerSegment))).Append(1000), Numbers(reader));
        foreach (var info in await reader.QueryInfoAsync(new LogQuery())) Assert.InRange(info.Timestamp, T0, T0.AddDays(1));
        // The lost values of the first entry must not limit the ones of the following entries.
        foreach (int number in new[] { 20, EntriesPerSegment + 20 })
            Assert.Equal(new[] { number }, Numbers(reader, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(2, CreateItem(number).Rest) } }));
    }

    [Theory]
    [InlineData(Damage.Missing)]
    [InlineData(Damage.HeaderCorrupt)]
    [InlineData(Damage.TailTruncated)]
    public async Task SegmentsWithOnlySecureDeletedEntries_AreRebuilt(Damage damage)
    {
        void SecureDelete(LogStorageOptions o) => o.Maintenance.SecureDelete = true;
        using (var writer = CreateWriter(configure: SecureDelete))
        {
            await Fill(writer, 2);
            var ids = new uint[] { 1, 2 }.SelectMany(s => Enumerable.Range(0, EntriesPerSegment).Select(i => new LogEntryId(s, (uint)i))).ToList();
            Assert.Equal(ids.Count, await writer.TryDeleteManyAsync(ids));
        }
        Apply(IndexFile(1), damage);
        Apply(IndexFile(2), damage);

        using var reader = CreateReader();
        using (var writer = CreateWriter(configure: SecureDelete))
        {
            Assert.Empty(Numbers(reader));
            writer.Append(CreateItem(1000));
            Assert.False(await writer.TryDeleteAsync(new LogEntryId(1, EntriesPerSegment - 1)));
            Assert.False(await writer.TryDeleteAsync(new LogEntryId(2, EntriesPerSegment - 1)));
        }
        Assert.Equal(new[] { 1000 }, Numbers(reader));
        Assert.Equal(CreateItem(1000).Time, (await reader.QueryInfoAsync(new LogQuery())).Single().Timestamp);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CompressedSegments_AreRebuilt(bool compressIndex, bool onlyDamaged)
    {
        void Compress(LogStorageOptions o)
        {
            o.Maintenance.CompressAfter = TimeSpan.Zero;
            o.Maintenance.CompressIndex = compressIndex;
            o.Maintenance.CompressionBlockSize = 1024;
        }
        using (var writer = CreateWriter(configure: Compress))
        {
            await Fill(writer, 4);
            Assert.True(await writer.TryDeleteAsync(new LogEntryId(2, 3)));
            // Zeroes the deleted entry.
            await writer.RunMaintenanceAsync();
        }
        Assert.False(File.Exists(SegmentFile(2)));
        var indexFiles = new[] { IndexFile(2), IndexFile(3) };
        foreach (var file in indexFiles)
        {
            if (!onlyDamaged)
            {
                File.Delete(file);
                continue;
            }
            // Behind the header: the block table or the blocks.
            ReadHeader(file, out int headerSize);
            var data = File.ReadAllBytes(file);
            for (int i = headerSize; i < data.Length; i++) data[i] ^= 0x55;
            File.WriteAllBytes(file, data);
        }

        var expected = Enumerable.Range(0, 4 * EntriesPerSegment).Where(n => n != EntriesPerSegment + 3).ToArray();
        using (var writer = CreateWriter(configure: Compress))
        {
            using (var reader = CreateReader()) Assert.Equal(expected, Numbers(reader));
            await writer.RunMaintenanceAsync();
            Assert.True(await writer.TryDeleteAsync(new LogEntryId(3, 5)));
        }
        using (var reader = CreateReader()) Assert.Equal(expected.Where(n => n != 2 * EntriesPerSegment + 5), Numbers(reader));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task DamagedSegmentRecord_KeepsItsPlace(uint sequence)
    {
        using (var writer = CreateWriter()) await Fill(writer, 2);
        var header = ReadHeader(IndexFile(sequence), out int headerSize);
        var index = File.ReadAllBytes(IndexFile(sequence));
        var segment = File.ReadAllBytes(SegmentFile(sequence));
        // The last byte of the payloads of the entries 4 and 5.
        foreach (int next in new[] { 5, 6 }) segment[LogIndexRecordCodec.ReadPosition(header.Schema, index, headerSize + next * header.Schema.RecordSize) - 1] ^= 1;
        File.WriteAllBytes(SegmentFile(sequence), segment);
        File.Delete(IndexFile(sequence));

        CreateWriter().Dispose();
        using var reader = CreateReader();
        int first = (int)(sequence - 1) * EntriesPerSegment;
        Assert.Equal(Enumerable.Range(0, 2 * EntriesPerSegment).Where(n => n != first + 4 && n != first + 5), Numbers(reader));
        var (found, entry) = await reader.TryReadAsync<Item>(new LogEntryId(sequence, 6));
        Assert.True(found);
        Assert.Equal(first + 6, entry.Payload.Number);
        Assert.False((await reader.TryReadAsync<Item>(new LogEntryId(sequence, 4))).found);
    }

    // A power loss can leave zeros at the end of both files.
    [Theory]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.FullReadable, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Text)]
    public async Task ZeroedEndOfBothFiles_IsTruncated(LogHeaderMode mode, LogRecordFraming framing)
    {
        this.framing = framing;
        using (var writer = CreateWriter(mode)) await Fill(writer, 1);
        var header = ReadHeader(IndexFile(1), out int headerSize);
        var index = File.ReadAllBytes(IndexFile(1));
        int lost = headerSize + 20 * header.Schema.RecordSize;
        int segmentEnd = (int)LogIndexRecordCodec.ReadPosition(header.Schema, index, lost);
        Array.Clear(index, lost, index.Length - lost);
        File.WriteAllBytes(IndexFile(1), index);
        var segment = File.ReadAllBytes(SegmentFile(1));
        Array.Clear(segment, segmentEnd, segment.Length - segmentEnd);
        File.WriteAllBytes(SegmentFile(1), segment);

        using (var writer = CreateWriter(mode)) Assert.Equal(new LogEntryId(1, 20), writer.Append(CreateItem(20)));
        using var reader = CreateReader(mode);
        Assert.Equal(Enumerable.Range(0, 21), Numbers(reader));
    }

    [Fact]
    public async Task SchemaOfLostHeader_IsFound()
    {
        var oldSchema = CreateSchema(LogHeaderMode.Full, extraField: true);
        using (var writer = CreateWriter(schema: oldSchema)) await Fill(writer, 2);
        using (var writer = CreateWriter(configure: o => o.UpdateExistingLog = true)) await Fill(writer, 2, 2 * EntriesPerSegment);
        var files = Enumerable.Range(1, 4).Select(s => IndexFile((uint)s)).ToArray();
        var expected = files.Select(File.ReadAllBytes).ToArray();

        // From the segment summary, then from the neighbors.
        foreach (bool deleteSummary in new[] { false, true })
        {
            if (deleteSummary) File.Delete(Path.Combine(directory, LogSegmentSummaryFile.FileName));
            foreach (int i in new[] { 1, 2 })
            {
                File.Delete(files[i]);
                CreateWriter().Dispose();
                Assert.Equal(expected[i], File.ReadAllBytes(files[i]));
            }
        }
    }

    [Fact]
    public async Task SchemaChangedOnOpen_LostIndexesUseTheStoredSchema()
    {
        using (var writer = CreateWriter(schema: CreateSchema(LogHeaderMode.Full, extraField: true))) await Fill(writer, 1);
        string file = IndexFile(1);
        var expected = File.ReadAllBytes(file);
        File.Delete(file);

        using (var writer = CreateWriter(configure: o => o.UpdateExistingLog = true)) Assert.Equal(new LogEntryId(2, 0), writer.Append(CreateItem(EntriesPerSegment)));
        Assert.Equal(expected, File.ReadAllBytes(file));
        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(0, EntriesPerSegment + 1), Numbers(reader));
    }

    [Fact]
    public async Task KeyState_IsCorrectAfterRebuild()
    {
        void KeyState(LogStorageOptions o) => o.KeyState = new LogKeyStatePolicy { KeyFields = new[] { "sensor" } };
        using (var writer = CreateWriter(configure: KeyState))
        {
            await Fill(writer, 3);
            // The latest value of its sensor; the delete is lost with the index.
            Assert.True(await writer.TryDeleteAsync(new LogEntryId(2, EntriesPerSegment - 1)));
            await writer.RunMaintenanceAsync();
        }
        File.Delete(IndexFile(2));

        using (var writer = CreateWriter(configure: KeyState))
        {
            using var reader = CreateReader();
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (int last in new[] { 2 * EntriesPerSegment, 3 * EntriesPerSegment - 1 })
                {
                    var expected = Enumerable.Range(0, last + 1).Select(CreateItem).Where(i => i.Sensor != null).GroupBy(i => i.Sensor).Select(g => g.Last().Number).OrderBy(n => n);
                    var latest = await reader.QueryLatestAsync<Item>(new LogQuery(), T0.AddSeconds(last * 10));
                    Assert.Equal(expected, latest.Select(e => e.Payload.Number).Where(n => CreateItem(n).Sensor != null).OrderBy(n => n));
                }
                await writer.RunMaintenanceAsync();
            }
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    public async Task VerifyIndexes_RepairsHoles(uint sequence)
    {
        using var reader = CreateReader();
        using (var writer = CreateWriter()) await Fill(writer, 3);
        string file = IndexFile(sequence);
        var header = ReadHeader(file, out int headerSize);
        var index = File.ReadAllBytes(file);
        var damaged = (byte[])index.Clone();
        Array.Clear(damaged, headerSize + 10 * header.Schema.RecordSize, 5 * header.Schema.RecordSize);
        File.WriteAllBytes(file, damaged);

        CreateWriter().Dispose();
        Assert.Equal(damaged, File.ReadAllBytes(file));
        // Opens the damaged file, which has the same length as the repaired one.
        Assert.NotEqual(Enumerable.Range(0, 3 * EntriesPerSegment), Numbers(reader));

        using (var writer = CreateWriter(configure: o => o.VerifyIndexes = true))
        {
            Assert.Equal(index, ReadShared(file));
            Assert.Equal(Enumerable.Range(0, 3 * EntriesPerSegment), Numbers(reader));
        }
        Assert.True(File.Exists(DamagedCopy(sequence)));
    }

    [Theory]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Binary, false)]
    [InlineData(LogHeaderMode.FullReadable, LogRecordFraming.Binary, true)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Binary, false)]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Binary, false)]
    [InlineData(LogHeaderMode.Full, LogRecordFraming.Text, true)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Text, false)]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Text, true)]
    public async Task VerifyIndexes_KeepsIntactFiles(LogHeaderMode mode, LogRecordFraming framing, bool secureDelete)
    {
        this.framing = framing;
        void Configure(LogStorageOptions o)
        {
            o.Maintenance.SecureDelete = secureDelete;
            o.Maintenance.CompressAfter = TimeSpan.Zero;
            o.Maintenance.CompressIndex = true;
            o.Retention.MaxSegmentCount = 3;
        }
        using (var writer = CreateWriter(mode, Configure))
        {
            await Fill(writer, 3);
            await writer.RunMaintenanceAsync();
            // Clamped times and values also at the start of segments.
            for (int i = 0; i < 3; i++)
            {
                await writer.RolloverAsync();
                writer.Append(CreateItem(10 + i));
                writer.Append(new Item { Number = 500 + i, Time = T0.AddDays(1), Tag = "", Sensor = "", Counter = 0, Rest = uint.MaxValue });
            }
            foreach (uint sequence in new uint[] { 3, 4, 6 }) Assert.True(await writer.TryDeleteAsync(new LogEntryId(sequence, 0)));
            // Removes the first segments: the times of the remaining ones were clamped to entries that are gone.
            Assert.Equal(2, (await writer.RunMaintenanceAsync()).RemovedSegments);
        }
        Dictionary<string, byte[]> Files() => Directory.GetFiles(directory, LogSegmentFiles.Prefix + ".*").ToDictionary(f => f, File.ReadAllBytes);
        var before = Files();

        CreateWriter(mode, o => { Configure(o); o.VerifyIndexes = true; }).Dispose();
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task IndexOfOtherVersion_IsNotReplaced()
    {
        using (var writer = CreateWriter()) await Fill(writer, 2);
        string file = IndexFile(1);
        var data = File.ReadAllBytes(file);
        data[4]++;
        File.WriteAllBytes(file, data);

        CreateWriter(configure: o => o.VerifyIndexes = true).Dispose();
        Assert.Equal(data, File.ReadAllBytes(file));
        Assert.False(File.Exists(DamagedCopy(1)));
    }

    [Theory]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Binary)]
    [InlineData(LogHeaderMode.Minimal, LogRecordFraming.Text)]
    [InlineData(LogHeaderMode.None, LogRecordFraming.Text)]
    public async Task SegmentsWithoutFullHeader_AreKept(LogHeaderMode mode, LogRecordFraming framing)
    {
        this.framing = framing;
        using (var writer = CreateWriter(mode)) await Fill(writer, 3);
        var segments = new[] { SegmentFile(1), SegmentFile(2) };
        var expected = segments.Select(File.ReadAllBytes).ToArray();
        File.Delete(IndexFile(1));
        File.Delete(IndexFile(2));

        CreateWriter(mode).Dispose();
        Assert.Equal(expected, segments.Select(File.ReadAllBytes));
        using var reader = CreateReader(mode);
        Assert.Equal(Enumerable.Range(2 * EntriesPerSegment, EntriesPerSegment), Numbers(reader));
    }

    [Fact]
    public async Task UnreadableSegmentWithoutIndex_IsKept()
    {
        using (var writer = CreateWriter()) await Fill(writer, 3);
        string segmentFile = SegmentFile(2);
        var data = new byte[5000];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(segmentFile, data);
        File.Delete(IndexFile(2));

        CreateWriter().Dispose();
        Assert.Equal(data, File.ReadAllBytes(segmentFile));
        using var reader = CreateReader();
        Assert.Equal(Enumerable.Range(0, EntriesPerSegment).Concat(Enumerable.Range(2 * EntriesPerSegment, EntriesPerSegment)), Numbers(reader));
    }
}

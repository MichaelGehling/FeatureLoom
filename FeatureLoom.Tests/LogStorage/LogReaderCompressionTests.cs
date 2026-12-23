using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class LogReaderCompressionTests : IDisposable
{
    public class Msg
    {
        public DateTime Time { get; set; }
        public int Level { get; set; }
        public string User { get; set; }
        public string Text { get; set; }
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomLogReaderCompressionTests", Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int SegmentCount = 4;
    private const int EntriesPerSegment = 300;

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static LogIndexSchema CreateSchema(LogHeaderMode headerMode) => new LogIndexSchema(
        flagNames: new[] { "error" },
        fields: new[] { new LogFieldDefinition("level", LogFieldKind.Raw, 1) },
        typeIdSize: 1,
        headerMode: headerMode);

    private LogPayloadTypeRegistry CreateRegistry(LogIndexSchema schema)
    {
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Msg>(name: "msg")
            .Timestamp(m => m.Time)
            .Field("level", m => (ulong)m.Level)
            .Flag("error", m => m.Level > 7));
        return registry;
    }

    private LogReader CreateReader(LogIndexSchema schema) => new LogReader(directory, CreateRegistry(schema));

    // Several closed segments plus the active one; record sizes vary from a few bytes to several KB.
    private List<LogEntryId> WriteLog(LogIndexSchema schema)
    {
        var random = new Random(1);
        var ids = new List<LogEntryId>();
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry(schema));
        for (int s = 0; s < SegmentCount; s++)
        {
            for (int i = 0; i < EntriesPerSegment; i++)
            {
                int n = s * EntriesPerSegment + i;
                int textLength = n % 97 == 0 ? 5000 : random.Next(0, 200);
                ids.Add(writer.Append(new Msg { Time = T0.AddSeconds(n), Level = n % 10, User = "user" + (n % 7), Text = new string((char)('a' + n % 26), textLength) }));
            }
            if (s + 1 < SegmentCount) writer.RolloverAsync().Wait();
        }
        return ids;
    }

    private string[] IndexFiles() => Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private List<string> CompressClosedSegments(int blockSize, ILogSegmentCompression compression = null)
    {
        var compressed = new List<string>();
        var indexFiles = IndexFiles();
        for (int i = 0; i < indexFiles.Length - 1; i++)
        {
            compressed.Add(LogCompressedSegment.CompressSegment(indexFiles[i], compression, blockSize));
        }
        return compressed;
    }

    private static string Describe(LogEntry<Msg> e) => $"{e.Info.Id}|{e.Info.Timestamp.Ticks}|{e.Info.Flags}|{e.Payload.Level}|{e.Payload.User}|{e.Payload.Text}";

    private static async Task<List<string>> Snapshot(LogReader reader, List<LogEntryId> ids)
    {
        var result = new List<string>();
        result.AddRange((await reader.QueryAsync<Msg>(new LogQuery())).Select(Describe));
        result.Add("--reverse");
        result.AddRange((await reader.QueryAsync<Msg>(new LogQuery { Reverse = true })).Select(Describe));
        result.Add("--filtered");
        result.AddRange((await reader.QueryAsync<Msg>(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) }, From = T0.AddSeconds(100) })).Select(Describe));
        result.Add("--limit");
        result.AddRange((await reader.QueryAsync<Msg>(new LogQuery { Reverse = true, Limit = 5, To = T0.AddSeconds(EntriesPerSegment * 2 + 10) })).Select(Describe));
        result.Add("--count " + await reader.CountAsync(new LogQuery { RequiredFlags = 1UL << LogReservedFlags.Count }));
        result.Add("--points");
        for (int i = 0; i < ids.Count; i += 7)
        {
            var (found, entry) = await reader.TryReadAsync<Msg>(ids[i]);
            result.Add(found ? Describe(entry) : "missing");
        }
        return result;
    }

    [Theory]
    [InlineData(LogHeaderMode.None, 256)]
    [InlineData(LogHeaderMode.Minimal, 1024)]
    [InlineData(LogHeaderMode.Full, 256)]
    [InlineData(LogHeaderMode.FullReadable, LogCompressedSegment.DefaultBlockSize)]
    public Task Query_ResultsEqualBeforeAndAfterCompression(LogHeaderMode headerMode, int blockSize) =>
        AssertResultsEqualAfterCompression(headerMode, blockSize, LogSegmentCompressions.GZip, file =>
        {
#if NETCOREAPP
            return new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
#else
            // .NET Framework's GZipStream stops after the first member.
            return null;
#endif
        });

#if CORE_NET11_0
    [Theory]
    [InlineData(LogHeaderMode.None, 256)]
    [InlineData(LogHeaderMode.Full, LogCompressedSegment.DefaultBlockSize)]
    public Task Query_ResultsEqualBeforeAndAfterZstdCompression(LogHeaderMode headerMode, int blockSize) =>
        AssertResultsEqualAfterCompression(headerMode, blockSize, LogSegmentCompressions.Zstd, file => new ZstandardStream(File.OpenRead(file), CompressionMode.Decompress));
#endif

    // openStandardDecoder: the codec's standard stream decoder for the whole file (like gzip -dc / zstd -dc); null skips that check.
    private async Task AssertResultsEqualAfterCompression(LogHeaderMode headerMode, int blockSize, ILogSegmentCompression compression, Func<string, Stream> openStandardDecoder)
    {
        var schema = CreateSchema(headerMode);
        var ids = WriteLog(schema);
        List<string> expected;
        using (var reader = CreateReader(schema)) expected = await Snapshot(reader, ids);
        Assert.Equal(SegmentCount * EntriesPerSegment, expected.IndexOf("--reverse"));

        var originals = IndexFiles().Take(SegmentCount - 1).Select(f => File.ReadAllBytes(Path.ChangeExtension(f, LogSegmentFiles.SegmentExtension))).ToList();
        var compressedFiles = CompressClosedSegments(blockSize, compression);
        Assert.Equal(SegmentCount - 1, compressedFiles.Count);
        for (int i = 0; i < compressedFiles.Count; i++)
        {
            Assert.EndsWith(LogSegmentFiles.SegmentExtension + compression.FileExtension, compressedFiles[i]);
            Assert.False(File.Exists(Path.ChangeExtension(IndexFiles()[i], LogSegmentFiles.SegmentExtension)));
            Assert.False(File.Exists(compressedFiles[i] + LogCompressedSegment.TempExtension));
            Assert.True(new FileInfo(compressedFiles[i]).Length < originals[i].Length);
            using var decoder = openStandardDecoder(compressedFiles[i]);
            if (decoder == null) continue;
            var content = new MemoryStream();
            decoder.CopyTo(content);
            Assert.Equal(originals[i], content.ToArray());
        }

        using (var reader = CreateReader(schema)) Assert.Equal(expected, await Snapshot(reader, ids));
    }

    [Fact]
    public async Task OpenReader_KeepsReadingDeletedSegmentFile()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        var ids = WriteLog(schema);
        using var reader = CreateReader(schema);
        var expected = await Snapshot(reader, ids);

        CompressClosedSegments(512);
        Assert.Equal(expected, await Snapshot(reader, ids));
        using var newReader = CreateReader(schema);
        Assert.Equal(expected, await Snapshot(newReader, ids));
    }

    [Fact]
    public async Task BothFilesPresent_UncompressedFileIsPreferred()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        var ids = WriteLog(schema);
        string indexFile = IndexFiles()[0];
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        var original = File.ReadAllBytes(segmentFile);
        List<string> expected;
        using (var reader = CreateReader(schema)) expected = await Snapshot(reader, ids);

        // Crash state between rename and delete; a damaged compressed file proves the uncompressed one is read.
        string compressedFile = LogCompressedSegment.CompressSegment(indexFile, targetBlockSize: 512);
        File.WriteAllBytes(segmentFile, original);
        var bytes = File.ReadAllBytes(compressedFile);
        bytes[bytes.Length - 10] ^= 0xFF;
        File.WriteAllBytes(compressedFile, bytes);
        using (var reader = CreateReader(schema)) Assert.Equal(expected, await Snapshot(reader, ids));

        // Compressing again replaces the leftover compressed file.
        LogCompressedSegment.CompressSegment(indexFile, targetBlockSize: 512);
        Assert.False(File.Exists(segmentFile));
        using (var reader = CreateReader(schema)) Assert.Equal(expected, await Snapshot(reader, ids));
    }

    [Fact]
    public async Task DamagedBlock_SkipsOnlyItsEntries()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        WriteLog(schema);
        string compressedFile = LogCompressedSegment.CompressSegment(IndexFiles()[0], targetBlockSize: 1024);
        int firstBlockLength;
        using (var segment = LogCompressedSegmentReader.Open(File.OpenRead(compressedFile))) firstBlockLength = segment.GetCompressedBlockLength(0);
        var bytes = File.ReadAllBytes(compressedFile);
        bytes[firstBlockLength - 8] ^= 0xFF;
        File.WriteAllBytes(compressedFile, bytes);

        using var reader = CreateReader(schema);
        var entries = await reader.QueryAsync<Msg>(new LogQuery());
        int missing = SegmentCount * EntriesPerSegment - entries.Count;
        Assert.InRange(missing, 1, EntriesPerSegment - 1);
        // The damaged block holds the first entries of the first segment.
        Assert.Equal(new LogEntryId(entries[0].Info.Id.SegmentSequence, (uint)missing), entries[0].Info.Id);
        Assert.False((await reader.TryReadAsync<Msg>(new LogEntryId(entries[0].Info.Id.SegmentSequence, 0))).found);
    }

    [Fact]
    public async Task DamagedFooter_Throws()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        WriteLog(schema);
        string compressedFile = LogCompressedSegment.CompressSegment(IndexFiles()[0]);
        var bytes = File.ReadAllBytes(compressedFile);
        bytes[bytes.Length - 10] ^= 0xFF;
        File.WriteAllBytes(compressedFile, bytes);

        using var reader = CreateReader(schema);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.QueryAsync<Msg>(new LogQuery()));
    }

    [Fact]
    public void CompressSegment_RejectsLastSegment()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        using (var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, CreateRegistry(schema)))
        {
            writer.Append(new Msg { Time = T0, Level = 1, User = "a", Text = "x" });
        }
        string indexFile = Assert.Single(IndexFiles());
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);

        // Even without a running writer: the next writer would continue it as its active segment.
        Assert.Throws<InvalidOperationException>(() => LogCompressedSegment.CompressSegment(indexFile));
        Assert.True(File.Exists(segmentFile));
        Assert.Empty(Directory.GetFiles(directory, "*.gz*"));
    }

    [Fact]
    public void CompressSegment_FailsForSegmentHeldOpenForWriting()
    {
        // File sharing is advisory on Unix.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        var schema = CreateSchema(LogHeaderMode.Full);
        WriteLog(schema);
        string indexFile = IndexFiles()[0];
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);

        using (new FileStream(segmentFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.ThrowsAny<IOException>(() => LogCompressedSegment.CompressSegment(indexFile));
        }
        Assert.True(File.Exists(segmentFile));
        Assert.Empty(Directory.GetFiles(directory, "*.gz*"));
    }

    [Fact]
    public void CompressSegment_RejectsIndexNotMatchingSegment()
    {
        var schema = CreateSchema(LogHeaderMode.Full);
        WriteLog(schema);
        string indexFile = IndexFiles()[0];
        string segmentFile = Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension);
        var original = File.ReadAllBytes(segmentFile);
        // Truncated segment file: the last record starts are beyond its end.
        File.WriteAllBytes(segmentFile, original.Take(original.Length / 2).ToArray());

        Assert.Throws<InvalidDataException>(() => LogCompressedSegment.CompressSegment(indexFile));
        Assert.True(File.Exists(segmentFile));
        Assert.Empty(Directory.GetFiles(directory, "*.gz*"));
    }
}

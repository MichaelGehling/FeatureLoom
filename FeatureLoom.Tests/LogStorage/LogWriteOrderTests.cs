using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

/// <summary>
/// Files as seen by readers of other processes while a batch is written: an index record must never be visible before its segment record,
/// because readers skip entries they can't read.
/// </summary>
public class LogWriteOrderTests : LogStorageTestBase
{
    private const int PayloadLength = 6;
    private Action onEncode;

    private LogWriter CreateWriter(LogStorageOptions options)
    {
        options.Directory = directory;
        options.Schema = new LogIndexSchema(null, new[] { new LogFieldDefinition("group", LogFieldKind.Handle, 1) });
        var registry = new LogPayloadTypeRegistry(options.Schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<int>((value, stream) =>
        {
            onEncode?.Invoke();
            var bytes = System.Text.Encoding.ASCII.GetBytes(value.ToString("D" + PayloadLength));
            stream.Write(bytes, 0, bytes.Length);
        }, data => int.Parse(System.Text.Encoding.ASCII.GetString(data.ToArray())), "number").Field("group", value => "g" + (value % 200).ToString("D3")));
        return new LogWriter(options, registry);
    }

    /// <summary> Number of index records in the file; fails if the segment file doesn't contain all of their segment records. </summary>
    private static int CheckIndexedRecords(string indexFile)
    {
        // The index is read first: what it contains must be in the segment file by then.
        var index = ReadShared(indexFile);
        long segmentLength;
        using (var segment = new FileStream(Path.ChangeExtension(indexFile, LogSegmentFiles.SegmentExtension), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) segmentLength = segment.Length;
        LogIndexFileHeader header;
        using (var stream = new MemoryStream(index)) header = LogIndexFileHeader.Read(stream);
        int headerSize = header.ToBytes().Length;
        int recordSize = header.Schema.RecordSize;
        int count = (index.Length - headerSize) / recordSize;
        if (count < 2) return count;
        // All records have the same length.
        long recordLength = (long)LogIndexRecordCodec.ReadPosition(header.Schema, index, headerSize + recordSize);
        Assert.True(count * recordLength <= segmentLength, $"{count} index records, but only {segmentLength / recordLength} segment records in {Path.GetFileName(indexFile)}.");
        return count;
    }

    [Fact]
    public void AppendMany_LargerThanTheBuffers_WritesSegmentBeforeIndex()
    {
        const int Count = 30_000;
        using var writer = CreateWriter(new LogStorageOptions());
        string indexFile = IndexFile(1);
        int calls = 0;
        var visible = new HashSet<int>();
        onEncode = () =>
        {
            if (++calls % 50 == 0) visible.Add(CheckIndexedRecords(indexFile));
        };
        Assert.Equal(Count, writer.AppendMany(Enumerable.Range(0, Count)).Count);
        onEncode = null;

        Assert.Equal(Count, CheckIndexedRecords(indexFile));
        // Otherwise the test checked nothing: parts of the batch must have been visible before its end.
        Assert.True(visible.Count > 2, $"Only {visible.Count} states.");
    }

    [Fact]
    public async Task RolloverWithinBatch_WritesSegmentBeforeIndex()
    {
        // The key files make rollovers slower, so the observer sees the states in between.
        using var writer = CreateWriter(new LogStorageOptions
        {
            Rotation = new LogRotationPolicy { MaxSegmentSize = 2_000 },
            KeyState = new LogKeyStatePolicy { KeyFields = new[] { "group" } }
        });
        bool done = false;
        var observer = Task.Run(() =>
        {
            int checks = 0;
            for (uint sequence = 1; !Volatile.Read(ref done); checks++)
            {
                while (Directory.GetFiles(directory, LogSegmentFiles.GetIndexSearchPattern(sequence + 1)).Length > 0) sequence++;
                CheckIndexedRecords(IndexFile(sequence));
            }
            return checks;
        });
        // Several batches: index records of a segment started within a batch are only visible after its end or the next rollover.
        for (int i = 0; i < 5 && !observer.IsCompleted; i++) writer.AppendMany(Enumerable.Range(i * 1_000, 1_000));
        Volatile.Write(ref done, true);

        Assert.True(await observer > 0);
        Assert.True(writer.ActiveSegmentSequence > 50, $"Only {writer.ActiveSegmentSequence} segments.");
        foreach (uint sequence in FileSequences()) CheckIndexedRecords(IndexFile(sequence));
    }
}
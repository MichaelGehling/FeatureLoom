using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public partial class LogReaderTests
{
    [Fact]
    public async Task Query_SameProcessWriter_NewSegmentsVisibleWithoutFolderCheck()
    {
        var schema = CreateSchema();
        // A differently spelled path of the same folder must share the change signal.
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory + Path.DirectorySeparatorChar, Schema = schema }, CreateRegistry(schema));
        using var reader = CreateReader(schema);
        reader.SegmentListRefreshInterval = Timeout.InfiniteTimeSpan;

        writer.Append(new Msg { Level = 1 });
        Assert.Equal(1, await reader.CountAsync(new LogQuery()));
        await writer.RolloverAsync();
        writer.Append(new Msg { Level = 2 });
        await writer.RolloverAsync();
        writer.Append(new Msg { Level = 3 });

        var levels = (await reader.QueryAsync<Msg>(new LogQuery())).Select(e => e.Payload.Level).ToArray();
        Assert.Equal(new[] { 1, 2, 3 }, levels);
        Assert.Equal(3, Directory.GetFiles(directory, LogSegmentFiles.IndexSearchPattern).Length);
    }

    [Fact]
    public async Task Query_MissingFolderCreatedBySameProcessWriter_BecomesVisible()
    {
        var schema = CreateSchema();
        var registry = CreateRegistry(schema);
        using var reader = new LogReader(directory, registry);
        reader.SegmentListRefreshInterval = Timeout.InfiniteTimeSpan;
        Assert.Equal(0, await reader.CountAsync(new LogQuery()));

        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema }, registry);
        writer.Append(new Msg { Level = 7 });

        var entry = Assert.Single(await reader.QueryAsync<Msg>(new LogQuery()));
        Assert.Equal(7, entry.Payload.Level);
    }

    [Fact]
    public async Task Query_SegmentsOfOtherProcesses_VisibleAfterRefreshInterval()
    {
        // Segments copied into the folder simulate another process: no same-process change signal is raised.
        var schema = CreateSchema();
        string source = directory + "_source";
        try
        {
            using (var writer = new LogWriter(new LogStorageOptions { Directory = source, Schema = schema }, CreateRegistry(schema)))
            {
                for (int i = 1; i <= 4; i++)
                {
                    writer.Append(new Msg { Level = i });
                    await writer.RolloverAsync();
                }
            }
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.GetFiles(source).Where(f => !Path.GetFileName(f).StartsWith(LogSegmentFiles.Prefix + ".")))
            {
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            }
            var indexFiles = Directory.GetFiles(source, LogSegmentFiles.IndexSearchPattern).OrderBy(f => f, StringComparer.Ordinal).ToArray();
            Assert.True(indexFiles.Length >= 4);
            void CopySegment(int i)
            {
                foreach (var ext in new[] { LogSegmentFiles.SegmentExtension, LogSegmentFiles.IndexExtension })
                {
                    string file = Path.ChangeExtension(indexFiles[i], ext);
                    File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
                }
            }

            CopySegment(0);
            using var reader = CreateReader(schema);
            reader.SegmentListRefreshInterval = Timeout.InfiniteTimeSpan;
            Assert.Equal(1, await reader.CountAsync(new LogQuery()));

            CopySegment(1);
            Assert.Equal(1, await reader.CountAsync(new LogQuery()));
            // Changing the interval applies from the next query on, so the folder is checked right away.
            reader.SegmentListRefreshInterval = TimeSpan.FromMinutes(10);
            Assert.Equal(2, await reader.CountAsync(new LogQuery()));

            CopySegment(2);
            Assert.Equal(2, await reader.CountAsync(new LogQuery()));

            reader.SegmentListRefreshInterval = TimeSpan.FromMilliseconds(30);
            Assert.Equal(3, await reader.CountAsync(new LogQuery()));
            CopySegment(3);
            await Task.Delay(150);
            Assert.Equal(4, await reader.CountAsync(new LogQuery()));
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, true);
        }
    }

    [Fact]
    public void SegmentListRefreshInterval_RejectsNegativeValues()
    {
        using var reader = CreateReader(CreateSchema());
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.SegmentListRefreshInterval = TimeSpan.FromSeconds(-1));
        reader.SegmentListRefreshInterval = Timeout.InfiniteTimeSpan;
        Assert.Equal(Timeout.InfiniteTimeSpan, reader.SegmentListRefreshInterval);
        reader.SegmentListRefreshInterval = TimeSpan.Zero;
        Assert.Equal(TimeSpan.Zero, reader.SegmentListRefreshInterval);
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// One writer, any number of readers (also in other processes): writer lock, type ids resolved from the persisted map,
// and detection of segments created by other processes.
public class LogStorageSharingTests : IDisposable
{
    public class A
    {
        public int N { get; set; }
    }

    public class B
    {
        public string S { get; set; }
    }

    private static readonly LogIndexSchema Schema = new LogIndexSchema(typeIdSize: 1);
    private readonly string root = Path.Combine(Path.GetTempPath(), "FeatureLoomLogSharingTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private string Dir(string name = "log") => Path.Combine(root, name);

    private static LogWriter CreateWriter(string directory, LogPayloadTypeRegistry registry = null) =>
        new LogWriter(new LogStorageOptions { Directory = directory, Schema = Schema }, registry ?? new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(directory)));

    private static string ImplicitName<T>() => TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(T));

    [Fact]
    public async Task SecondWriter_IsRejected_UntilTheFirstIsDisposed()
    {
        var dir = Dir();
        var first = CreateWriter(dir);
        Assert.Throws<InvalidOperationException>(() => CreateWriter(dir));
        first.Append(new A { N = 1 });
        first.Dispose();

        using (var second = CreateWriter(dir)) second.Append(new A { N = 2 });

        using var reader = new LogReader(dir, new LogPayloadTypeRegistry(Schema));
        Assert.Equal(new[] { 1, 2 }, (await reader.QueryAsync<A>(new LogQuery())).Select(e => e.Payload.N));
    }

    [Fact]
    public void FailedWriterConstructor_ReleasesTheLock()
    {
        var dir = Dir();
        using (var writer = CreateWriter(dir)) writer.Append(new A { N = 1 });

        // Not created from the log's map: "b" gets id 0, which the log assigned to A.
        var conflicting = new LogPayloadTypeRegistry(Schema).Register(new LogPayloadType<B>(name: "b"));
        Assert.Throws<ArgumentException>(() => CreateWriter(dir, conflicting));

        using (var writer = CreateWriter(dir)) writer.Append(new A { N = 2 });
    }

    [Fact]
    public async Task Reader_ResolvesTypeIdsByName_WhenItsRegistryAssignedOtherIds()
    {
        var dir = Dir();
        using var writer = CreateWriter(dir, new LogPayloadTypeRegistry(Schema, allowImplicitTypes: false)
            .Register(new LogPayloadType<A>(name: "a")).Register(new LogPayloadType<B>(name: "b")));
        // Registered before the writer persisted any type, in the opposite order: b = 0, a = 1 locally; the log uses a = 0, b = 1.
        var readerRegistry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(dir), allowImplicitTypes: false)
            .Register(new LogPayloadType<B>(name: "b")).Register(new LogPayloadType<A>(name: "a"));
        using var reader = new LogReader(dir, readerRegistry);

        var a1 = writer.Append(new A { N = 1 });
        var b = writer.Append(new B { S = "x" });
        writer.Append(new A { N = 2 });

        Assert.Equal(new[] { 1, 2 }, (await reader.QueryAsync<A>(new LogQuery())).Select(e => e.Payload.N));
        Assert.Equal(new[] { "x" }, (await reader.QueryAsync<B>(new LogQuery())).Select(e => e.Payload.S));
        Assert.Equal(new[] { 1, 2 }, (await reader.QueryAsync<A>(new LogQuery { TypeIds = new ushort[] { 0 } })).Select(e => e.Payload.N));
        Assert.Equal(1, (await reader.TryReadAsync<A>(a1)).entry.Payload.N);
        Assert.False((await reader.TryReadAsync<A>(b)).found);
        Assert.Equal("x", (await reader.TryReadAsync<B>(b)).entry.Payload.S);
    }

    [Fact]
    public async Task Reader_ResolvesTypesTheWriterPersistedAfterTheReaderWasCreated()
    {
        var dir = Dir();
        using var writer = CreateWriter(dir);
        writer.Append(new A { N = 1 });
        var registry = new LogPayloadTypeRegistry(Schema, LogPayloadTypeMap.Load(dir));
        using var reader = new LogReader(dir, registry);
        Assert.Empty(await reader.QueryAsync<B>(new LogQuery()));

        writer.Append(new B { S = "late" });

        Assert.Equal(new[] { "late" }, (await reader.QueryAsync<B>(new LogQuery())).Select(e => e.Payload.S));
        // The registry learned the log's id, so types it registers later get the same id.
        Assert.True(registry.TypeMap.TryGetId(ImplicitName<B>(), out ushort id));
        Assert.Equal(LogPayloadTypeMap.Load(dir).Entries.Single(e => e.Key == ImplicitName<B>()).Value, id);
    }

    [Fact]
    public void Writer_ExtendsTheTypeMap_WhileAReaderHoldsIt()
    {
        var dir = Dir();
        using var writer = CreateWriter(dir);
        writer.Append(new A { N = 1 });
        // Readers open the map with read/write/delete sharing.
        using (new FileStream(Path.Combine(dir, LogPayloadTypeMap.FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.Append(new B { S = "x" });
        }
        Assert.True(LogPayloadTypeMap.Load(dir).TryGetId(ImplicitName<B>(), out _));
    }

    [Fact]
    public async Task Reader_Throws_WhenTheTypeMapOfANonEmptyLogIsMissing()
    {
        var dir = Dir();
        using (var writer = CreateWriter(dir)) writer.Append(new A { N = 1 });
        File.Delete(Path.Combine(dir, LogPayloadTypeMap.FileName));

        // A missing map is never taken as "no types": a follower would skip the entries for good.
        using var reader = new LogReader(dir, new LogPayloadTypeRegistry(Schema));
        await Assert.ThrowsAsync<IOException>(() => reader.QueryAsync<A>(new LogQuery()));
    }

    [Fact]
    public async Task Reader_TreatsAMissingTypeMapOfAnEmptyLogAsNoTypes()
    {
        var dir = Dir();
        using (CreateWriter(dir)) { }
        Assert.False(File.Exists(Path.Combine(dir, LogPayloadTypeMap.FileName)));

        using var reader = new LogReader(dir, new LogPayloadTypeRegistry(Schema));
        Assert.Empty(await reader.QueryAsync<A>(new LogQuery()));
    }

    [Fact]
    public async Task Reader_DetectsANewSegment_WhenTheFolderTimeDidNotChange()
    {
        // NTFS may update a folder's last-write time lazily. Simulated by restoring the time after another "process" added a segment.
        var source = Dir("source");
        using (var writer = CreateWriter(source))
        {
            writer.Append(new A { N = 1 });
            await writer.RolloverAsync();
            writer.Append(new A { N = 2 });
        }
        var lastIndex = Directory.GetFiles(source, LogSegmentFiles.IndexSearchPattern)
            .OrderBy(f => LogSegmentFiles.TryParseSequence(Path.GetFileName(f), out uint sequence) ? sequence : 0).Last();
        bool IsLastSegmentFile(string file) => Path.GetFileNameWithoutExtension(file) == Path.GetFileNameWithoutExtension(lastIndex);

        var dir = Dir();
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles(source).Where(f => !IsLastSegmentFile(f))) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        using var reader = new LogReader(dir, new LogPayloadTypeRegistry(Schema)) { SegmentListRefreshInterval = TimeSpan.Zero };
        Assert.Equal(new[] { 1 }, (await reader.QueryAsync<A>(new LogQuery())).Select(e => e.Payload.N));

        var stamp = Directory.GetLastWriteTimeUtc(dir);
        foreach (var file in Directory.GetFiles(source).Where(IsLastSegmentFile)) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        Directory.SetLastWriteTimeUtc(dir, stamp);

        Assert.Equal(new[] { 1, 2 }, (await reader.QueryAsync<A>(new LogQuery())).Select(e => e.Payload.N));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Opening logs with as little configuration as possible: path only, payload types in the options, schema and type ids from the log.
public class LogSetupTests : LogStorageTestBase
{
    public class A
    {
        public int N { get; set; }
    }

    public class B
    {
        public string S { get; set; }
    }

    private static LogIndexSchema CreateSchema(int typeIdSize = 1) =>
        new LogIndexSchema(new[] { "even" }, new[] { new LogFieldDefinition("n", LogFieldKind.Raw, 4) }, typeIdSize: typeIdSize);

    private static LogPayloadType<A> CreateTypeA() => new LogPayloadType<A>(name: "a").Flag("even", a => a.N % 2 == 0).Field("n", a => (ulong)a.N);

    private static LogPayloadType<B> CreateTypeB() => new LogPayloadType<B>(name: "b");

    private static async Task<int[]> ReadA(LogReader reader, LogQuery query = null) =>
        (await reader.QueryAsync<A>(query ?? new LogQuery())).Select(e => e.Payload.N).ToArray();

    private static async Task<string[]> ReadB(LogReader reader) => (await reader.QueryAsync<B>(new LogQuery())).Select(e => e.Payload.S).ToArray();

    private void CreateLogWithSchema(params int[] values)
    {
        var options = new LogStorageOptions { Directory = directory, Schema = CreateSchema() };
        options.PayloadTypes.Register(CreateTypeA());
        using var writer = new LogWriter(options);
        writer.AppendMany(values.Select(n => new A { N = n }));
    }

    [Fact]
    public async Task PathOnly_StoresSeveralTypes_AlsoAfterReopen()
    {
        using (var writer = new LogWriter(directory))
        {
            writer.Append(new A { N = 1 });
            writer.Append(new B { S = "x" });
        }
        using (var writer = new LogWriter(directory))
        {
            // Other order of first use than before.
            writer.Append(new B { S = "y" });
            writer.Append(new A { N = 2 });
            Assert.Equal(1u, writer.ActiveSegmentSequence);
        }

        using var reader = new LogReader(directory);
        Assert.Equal(new[] { 1, 2 }, await ReadA(reader));
        Assert.Equal(new[] { "x", "y" }, await ReadB(reader));
    }

    [Fact]
    public async Task RelativePath_RefersToTheCurrentDirectory()
    {
        string relative = Path.Combine("FeatureLoomLogSetupTests", Guid.NewGuid().ToString("N"));
        string absolute = Path.Combine(Directory.GetCurrentDirectory(), relative);
        try
        {
            using var writer = new LogWriter(relative);
            using var reader = new LogReader(relative);
            writer.Append(new A { N = 1 });

            Assert.Equal(absolute, writer.Directory);
            Assert.Equal(absolute, reader.Directory);
            Assert.True(Directory.Exists(absolute));
            Assert.Equal(new[] { 1 }, await ReadA(reader));
        }
        finally
        {
            if (Directory.Exists(absolute)) Directory.Delete(absolute, true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void MissingPath_IsRejected(string path)
    {
        Assert.Throws<ArgumentException>(() => new LogWriter(path));
        Assert.Throws<ArgumentException>(() => new LogReader(path));
        Assert.Throws<ArgumentException>(() => new LogWriter(new LogStorageOptions { Directory = path }));
        Assert.Throws<ArgumentNullException>(() => new LogWriter((LogStorageOptions)null));
    }

    [Fact]
    public async Task PathOnly_KeepsTheSchemaOfAnExistingLog()
    {
        CreateLogWithSchema(1, 2);

        using (var writer = new LogWriter(directory))
        {
            Assert.True(LogIndexSchemaCodec.AreEqual(CreateSchema(), writer.Schema));
            // The schema of the log is known now, so types using its fields can be registered.
            writer.PayloadTypes.Register(CreateTypeA());
            writer.Append(new A { N = 4 });
            Assert.Equal(1u, writer.ActiveSegmentSequence);
        }

        using var reader = new LogReader(directory);
        reader.PayloadTypes.Register(new LogPayloadType<A>(name: "a"));
        Assert.True(reader.Schema.TryGetFlagMask("even", out ulong even));
        Assert.Equal(new[] { 2, 4 }, await ReadA(reader, new LogQuery { RequiredFlags = even }));
    }

    [Fact]
    public async Task TypesRegisteredInTheOptions_KeepTheSchemaOfAnExistingLog()
    {
        CreateLogWithSchema(1);

        // No schema set: the registry is created with the default schema first.
        var options = new LogStorageOptions { Directory = directory };
        options.PayloadTypes.Register(CreateTypeB());
        using (var writer = new LogWriter(options))
        {
            Assert.Same(options.PayloadTypes, writer.PayloadTypes);
            Assert.Same(writer.Schema, options.Schema);
            Assert.True(LogIndexSchemaCodec.AreEqual(CreateSchema(), writer.Schema));
            writer.Append(new B { S = "x" });
            Assert.Equal(1u, writer.ActiveSegmentSequence);
        }

        using var reader = new LogReader(directory, options.PayloadTypes);
        Assert.Equal(new[] { "x" }, await ReadB(reader));
    }

    [Fact]
    public async Task SchemaSetAfterAccessingThePayloadTypes_IsUsed()
    {
        var options = new LogStorageOptions { Directory = directory };
        options.PayloadTypes.Register(CreateTypeB());
        options.Schema = CreateSchema();

        using var writer = new LogWriter(options);
        writer.PayloadTypes.Register(CreateTypeA());
        writer.Append(new A { N = 2 });
        writer.Append(new B { S = "x" });

        Assert.Same(options.Schema, writer.Schema);
        using var reader = new LogReader(directory, writer.PayloadTypes);
        writer.Schema.TryGetFieldIndex("n", out int n);
        Assert.Equal(new[] { 2 }, await ReadA(reader, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(n, 2) } }));
        Assert.Equal(new[] { "x" }, await ReadB(reader));
    }

    [Fact]
    public void RegistryInTheOptions_DefinesTheSchema()
    {
        var registry = new LogPayloadTypeRegistry(CreateSchema(), allowImplicitTypes: false).Register(CreateTypeA());
        var options = new LogStorageOptions { Directory = directory, PayloadTypes = registry };
        Assert.Same(registry.Schema, options.Schema);

        using (var writer = new LogWriter(options))
        {
            Assert.Same(registry.Schema, writer.Schema);
            writer.Append(new A { N = 1 });
            Assert.Throws<InvalidOperationException>(() => writer.Append(new B()));
        }

        // An equal schema is accepted, a different one isn't.
        options.Schema = CreateSchema();
        using (new LogWriter(options)) { }
        options.Schema = new LogIndexSchema(typeIdSize: 1);
        Assert.Throws<ArgumentException>(() => new LogWriter(options));
        Assert.Throws<ArgumentException>(() => new LogWriter(new LogStorageOptions { Directory = directory, Schema = options.Schema }, registry));
    }

    [Fact]
    public async Task TypesRegisteredInAnotherOrder_GetTheIdsOfTheLog()
    {
        LogWriter Open(params Action<LogPayloadTypeRegistry>[] register)
        {
            var options = new LogStorageOptions { Directory = directory, Schema = CreateSchema() };
            foreach (var action in register) action(options.PayloadTypes);
            return new LogWriter(options);
        }

        using (var writer = Open(t => t.Register(CreateTypeA()), t => t.Register(CreateTypeB())))
        {
            writer.Append(new A { N = 1 });
            writer.Append(new B { S = "x" });
        }
        using (var writer = Open(t => t.Register(new LogPayloadType<string>(name: "c")), t => t.Register(CreateTypeB()), t => t.Register(CreateTypeA())))
        {
            Assert.Equal(new[] { "a", "b", "c" }, writer.PayloadTypes.Types.OrderBy(t => t.TypeId).Select(t => t.Name));
            foreach (var type in writer.PayloadTypes.Types)
            {
                Assert.True(writer.PayloadTypes.TryGet(type.TypeId, out var found));
                Assert.Same(type, found);
            }
            writer.Append("new type");
            writer.Append(new B { S = "y" });
            writer.Append(new A { N = 2 });
        }

        using var reader = new LogReader(directory);
        reader.PayloadTypes.Register(CreateTypeB()).Register(new LogPayloadType<string>(name: "c")).Register(CreateTypeA());
        Assert.Equal(new[] { 1, 2 }, await ReadA(reader));
        Assert.Equal(new[] { "x", "y" }, await ReadB(reader));
        Assert.Equal("new type", Assert.Single(await reader.QueryAsync<string>(new LogQuery())).Payload);
        Assert.Equal(new ushort[] { 0, 1, 2, 1, 0 }, (await reader.QueryInfoAsync(new LogQuery())).Select(e => e.TypeId));
    }

    [Fact]
    public void TooManyTypesForTheLog_AreRejected()
    {
        var options = new LogStorageOptions { Directory = directory, Schema = CreateSchema(typeIdSize: 0) };
        options.PayloadTypes.Register(CreateTypeA());
        using (var writer = new LogWriter(options)) writer.Append(new A { N = 1 });

        // The only id belongs to "a".
        var other = new LogStorageOptions { Directory = directory };
        other.PayloadTypes.Register(CreateTypeB());
        Assert.Contains("'b'", Assert.Throws<ArgumentException>(() => new LogWriter(other)).Message);

        // The failed attempts release the log.
        using (var writer = new LogWriter(options)) writer.Append(new A { N = 2 });
    }

    [Fact]
    public async Task Reader_OpenedBeforeTheLogExists_TakesOverItsSchema()
    {
        using var reader = new LogReader(directory);
        Assert.Empty(await ReadA(reader));
        Assert.Empty(reader.Schema.Fields);

        CreateLogWithSchema(1, 2);

        reader.PayloadTypes.Register(CreateTypeA());
        Assert.True(reader.Schema.TryGetFieldIndex("n", out int n));
        Assert.True(WaitUntilSegmentsAreVisible(reader));
        Assert.Equal(new[] { 2 }, await ReadA(reader, new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(n, 2) } }));
    }

    private static bool WaitUntilSegmentsAreVisible(LogReader reader) => reader.GetEndId() != default;

    [Fact]
    public async Task OptionsCanBeReusedToReopenTheLog()
    {
        var options = new LogStorageOptions { Directory = directory, Schema = CreateSchema() };
        options.PayloadTypes.Register(CreateTypeA());
        using (var writer = new LogWriter(options)) writer.Append(new A { N = 1 });
        // Another writer adds a type meanwhile.
        using (var writer = new LogWriter(directory)) writer.Append(new B { S = "x" });
        using (var writer = new LogWriter(options))
        {
            writer.Append(new A { N = 2 });
            writer.Append(new B { S = "y" });
        }

        using var reader = new LogReader(directory, options.PayloadTypes);
        Assert.Equal(new[] { 1, 2 }, await ReadA(reader));
        Assert.Equal(new[] { "x", "y" }, await ReadB(reader));
    }

    [Fact]
    public async Task RegistrySharedByTwoLogs_StoresTheTypesInBoth_AndRejectsAContradictingLog()
    {
        string second = Path.Combine(root, "second");
        string contradicting = Path.Combine(root, "contradicting");
        using (var writer = new LogWriter(contradicting)) writer.Append(new B { S = "x" });

        var registry = new LogPayloadTypeRegistry(new LogIndexSchema(typeIdSize: 1));
        using var writer1 = new LogWriter(new LogStorageOptions { Directory = directory, PayloadTypes = registry });
        using var writer2 = new LogWriter(new LogStorageOptions { Directory = second, PayloadTypes = registry });
        writer1.Append(new A { N = 1 });
        writer2.Append(new A { N = 2 });

        using var reader1 = new LogReader(directory);
        using var reader2 = new LogReader(second);
        Assert.Equal(new[] { 1 }, await ReadA(reader1));
        Assert.Equal(new[] { 2 }, await ReadA(reader2));

        // Type id 0 is B there. Changing the ids would damage the logs that are open.
        Assert.Throws<ArgumentException>(() => new LogWriter(new LogStorageOptions { Directory = contradicting, PayloadTypes = registry }));
        writer1.Append(new A { N = 3 });
        Assert.Equal(new[] { 1, 3 }, await ReadA(reader1));
    }

    [Fact]
    public async Task ArchiveDirectory_CanBeRelative()
    {
        string relative = Path.Combine("FeatureLoomLogSetupTests", Guid.NewGuid().ToString("N"));
        string absolute = Path.Combine(Directory.GetCurrentDirectory(), relative);
        try
        {
            var options = new LogStorageOptions { Directory = directory };
            options.Maintenance.AutoRun = false;
            options.Retention.MaxSegmentCount = 0;
            options.Retention.ArchiveDirectory = relative;
            using var writer = new LogWriter(options);
            writer.Append(new A { N = 1 });
            await writer.RolloverAsync();
            await writer.RunMaintenanceAsync();

            using var archive = new LogReader(absolute);
            Assert.Equal(new[] { 1 }, await ReadA(archive));
        }
        finally
        {
            if (Directory.Exists(absolute)) Directory.Delete(absolute, true);
        }
    }
}

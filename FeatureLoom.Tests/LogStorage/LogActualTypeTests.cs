using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Payloads are stored as their actual type and can be read by any type they are assignable to.
public class LogActualTypeTests : LogStorageTestBase
{
    public interface INamed
    {
        string Name { get; }
    }

    public abstract class Device : INamed
    {
        public string Name { get; set; }
    }

    public class Press : Device
    {
        public int Force { get; set; }
    }

    public class Oven : Device
    {
        public int Temperature { get; set; }
    }

    public sealed class Note : INamed
    {
        public string Name { get; set; }
    }

    public class Animal
    {
        public string Name { get; set; }
    }

    public class Dog : Animal
    {
        public int Age { get; set; }
    }

    private const int NameField = 0;

    private static LogIndexSchema CreateSchema(int typeIdSize = 1) => new LogIndexSchema(
        flagNames: new[] { "hot" },
        fields: new[] { new LogFieldDefinition("name", LogFieldKind.Handle, 4) },
        typeIdSize: typeIdSize);

    private static LogPayloadTypeRegistry CreateRegistry(bool allowImplicitTypes = true, int typeIdSize = 1) =>
        new LogPayloadTypeRegistry(CreateSchema(typeIdSize), allowImplicitTypes: allowImplicitTypes);

    private static LogPayloadTypeRegistry CreateDeviceRegistry(bool allowImplicitTypes = true) => CreateRegistry(allowImplicitTypes)
        .Register(new LogPayloadType<Press>(name: "press").Field("name", p => p.Name))
        .Register(new LogPayloadType<Oven>(name: "oven").Field("name", o => o.Name).Flag("hot", o => o.Temperature > 100));

    private LogWriter CreateWriter(LogPayloadTypeRegistry types = null, LogKeyStatePolicy keyState = null)
    {
        types ??= CreateRegistry();
        return new LogWriter(new LogStorageOptions { Directory = directory, Schema = types.Schema, KeyState = keyState }, types);
    }

    private static string NameOf(Type type) => TypeNameHelper.Shared.GetSimplifiedTypeName(type);

    // Names of the types of all entries, in log order.
    private async Task<string[]> StoredTypes()
    {
        var map = LogPayloadTypeMap.Load(directory);
        using var reader = new LogReader(directory);
        return (await reader.QueryInfoAsync()).Select(i => map.TryGetName(i.TypeId, out string name) ? name : null).ToArray();
    }

    private static object[] Mixed() => new object[] { new Press { Name = "p", Force = 5 }, new Oven { Name = "o", Temperature = 200 }, new Note { Name = "n" } };

    private static void AssertMixed(IEnumerable<object> payloads)
    {
        var list = payloads.ToList();
        Assert.Equal(3, list.Count);
        Assert.Equal(5, Assert.IsType<Press>(list[0]).Force);
        Assert.Equal(200, Assert.IsType<Oven>(list[1]).Temperature);
        Assert.Equal("n", Assert.IsType<Note>(list[2]).Name);
    }

    [Theory]
    [InlineData("Append")]
    [InlineData("AppendMany")]
    [InlineData("AppendAsync")]
    [InlineData("AppendManyAsync")]
    [InlineData("AppendManyAsyncLazy")]
    [InlineData("Enqueue")]
    [InlineData("Sink")]
    [InlineData("MessageLog")]
    public async Task AllWaysToAppend_StoreTheActualType(string way)
    {
        object[] items = Mixed();
        using (var writer = CreateWriter())
        {
            switch (way)
            {
                case "Append": foreach (var item in items) writer.Append(item); break;
                case "AppendMany": writer.AppendMany(items); break;
                case "AppendAsync": foreach (var item in items) await writer.AppendAsync(item); break;
                case "AppendManyAsync": await writer.AppendManyAsync(items); break;
                case "AppendManyAsyncLazy": await writer.AppendManyAsync(items.Where(i => i != null)); break;
                case "Enqueue": foreach (var item in items) writer.Enqueue(item); break;
                case "Sink":
                    var sink = new LogWriterSink<object>(writer);
                    foreach (var item in items) sink.Post(item);
                    break;
                case "MessageLog":
                    var log = new MessageLog<object>(4, writer);
                    foreach (var item in items) log.Post(item);
                    break;
            }
        }

        // No id is used for object.
        Assert.Equal(3, LogPayloadTypeMap.Load(directory).Count);
        Assert.Equal(new[] { NameOf(typeof(Press)), NameOf(typeof(Oven)), NameOf(typeof(Note)) }, await StoredTypes());

        // The new reader knows none of the types.
        using var reader = new LogReader(directory);
        AssertMixed((await reader.QueryAsync<object>()).Select(e => e.Payload));
        Assert.Equal(5, Assert.Single(await reader.QueryAsync<Press>()).Payload.Force);
    }

    [Fact]
    public async Task FlagsAndFields_AreTakenFromTheActualType()
    {
        using (var writer = CreateWriter(CreateDeviceRegistry())) writer.AppendMany(new Device[] { new Press { Name = "a" }, new Oven { Name = "a", Temperature = 200 }, new Oven { Name = "b" } });

        using var reader = new LogReader(directory, CreateDeviceRegistry());
        reader.Schema.TryGetFlagMask("hot", out ulong hot);
        Assert.IsType<Oven>(Assert.Single(await reader.QueryAsync<Device>(new LogQuery { RequiredFlags = hot })).Payload);
        var a = new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceEquals(NameField, "a") } };
        Assert.Equal(new[] { typeof(Press), typeof(Oven) }, (await reader.QueryAsync<Device>(a)).Select(e => e.Payload.GetType()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitlyRegisteredDeclaredType_IsUsedForUnregisteredTypes(bool appendActualTypeFirst)
    {
        var types = CreateRegistry().Register(new LogPayloadType<Animal>(name: "animal").Field("name", a => a.Name));
        using (var writer = CreateWriter(types))
        {
            // The implicit registration of Dog doesn't change how a Dog declared as Animal is stored.
            if (appendActualTypeFirst) writer.Append(new Dog { Name = "x" });
            writer.Append<Animal>(new Dog { Name = "a", Age = 3 });
            writer.Append<object>(new Dog { Name = "b" });
        }

        var expected = new List<string> { "animal", NameOf(typeof(Dog)) };
        if (appendActualTypeFirst) expected.Insert(0, NameOf(typeof(Dog)));
        Assert.Equal(expected, await StoredTypes());
    }

    [Fact]
    public async Task ActualType_WinsIfBothAreRegistered()
    {
        var types = CreateRegistry().Register(new LogPayloadType<Animal>(name: "animal")).Register(new LogPayloadType<Dog>(name: "dog"));
        using (var writer = CreateWriter(types)) writer.AppendMany(new[] { new Animal(), new Dog(), new Animal() });

        Assert.Equal(new[] { "animal", "dog", "animal" }, await StoredTypes());
    }

    [Fact]
    public async Task SpecialPayloads()
    {
        object[] strings = new string[] { "x", "y" };
        using (var writer = CreateWriter())
        {
            writer.Append<object>(42);
            writer.Append<object>("text");
            writer.Append<object>(null);
            writer.Append<object>(new { Name = "anonymous" });
            writer.Append<object>(new[] { 1, 2 }.Select(i => i + 1));
            writer.Append(strings);
            writer.Append<IReadOnlyList<int>>(new List<int> { 7 });
        }

        Assert.Equal(new[]
        {
            NameOf(typeof(int)), NameOf(typeof(string)), NameOf(typeof(object)),
            // Types a reader can't find by name are stored as the declared type.
            NameOf(typeof(object)), NameOf(typeof(object)),
            NameOf(typeof(string[])), NameOf(typeof(List<int>))
        }, await StoredTypes());

        using var reader = new LogReader(directory);
        Assert.Equal(42, Assert.Single(await reader.QueryAsync<int>()).Payload);
        Assert.Equal("text", Assert.Single(await reader.QueryAsync<string>()).Payload);
        // Array covariance: a string[] is an object[].
        Assert.Equal(strings, Assert.IsType<string[]>(Assert.Single(await reader.QueryAsync<object[]>()).Payload));
        Assert.Equal(new[] { 7 }, Assert.Single(await reader.QueryAsync<IEnumerable<int>>()).Payload);
        var all = (await reader.QueryAsync<object>()).Select(e => e.Payload).ToList();
        // The LINQ iterator is missing: its JSON names an internal type that can't be created.
        Assert.Equal(6, all.Count);
        Assert.Equal(42, all[0]);
        Assert.Equal("text", all[1]);
        Assert.Null(all[2]);
        Assert.IsType<List<int>>(all[5]);
    }

    [Fact]
    public async Task ImplicitTypesDisallowed_OneOfBothTypesMustBeRegistered()
    {
        using (var writer = CreateWriter(CreateDeviceRegistry(allowImplicitTypes: false)))
        {
            writer.Append<object>(new Press { Name = "p" });
            Assert.Throws<InvalidOperationException>(() => writer.Append<object>(new Note()));
            Assert.Throws<InvalidOperationException>(() => writer.Append<object>(null));
            _ = new MessageLog<Device>(1, writer);
            _ = new MessageLog<object>(1, writer);
            Assert.Throws<InvalidOperationException>(() => new MessageLog<Animal>(1, writer));
        }

        Assert.Equal(new[] { "press" }, await StoredTypes());
    }

    [Fact]
    public async Task SingleTypeSchema_CanBeUsedByBaseType()
    {
        using (var writer = CreateWriter(CreateRegistry(typeIdSize: 0)))
        {
            writer.Append<object>(new Press { Name = "p" });
            Assert.ThrowsAny<Exception>(() => writer.Append<object>(new Oven()));
        }

        using var reader = new LogReader(directory);
        Assert.IsType<Press>(Assert.Single(await reader.QueryAsync<object>()).Payload);
    }

    [Fact]
    public async Task DropKey_AndQueryLatest_UseTheActualType()
    {
        using (var writer = CreateWriter(CreateDeviceRegistry(), new LogKeyStatePolicy { KeyFields = new[] { "name" } }))
        {
            writer.AppendMany(new object[] { new Press { Name = "a", Force = 1 }, new Oven { Name = "b" }, new Press { Name = "a", Force = 2 }, new Press { Name = "c" } });
            writer.DropKey<object>(new Press { Name = "c" });
        }

        using var reader = new LogReader(directory, CreateDeviceRegistry());
        var latest = (await reader.QueryLatestAsync<Device>()).OrderBy(e => e.Payload.Name).Select(e => e.Payload).ToList();
        Assert.Equal(2, latest.Count);
        Assert.Equal(2, Assert.IsType<Press>(latest[0]).Force);
        Assert.IsType<Oven>(latest[1]);
        Assert.Equal("a", Assert.Single(await reader.QueryLatestAsync<Press>()).Payload.Name);
        Assert.Empty(await reader.QueryLatestAsync<Note>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_ReturnsAllAssignableTypes(bool registered)
    {
        LogPayloadTypeRegistry Types() => registered ? CreateDeviceRegistry() : CreateRegistry();
        using (var writer = CreateWriter(Types())) writer.AppendMany(Mixed());

        using var reader = new LogReader(directory, Types());
        AssertMixed((await reader.QueryAsync<object>()).Select(e => e.Payload));
        AssertMixed((await reader.QueryAsync<INamed>()).Select(e => e.Payload));
        Assert.Equal(new[] { "p", "o" }, (await reader.QueryAsync<Device>()).Select(e => e.Payload.Name));
        Assert.Empty(await reader.QueryAsync<Animal>());
        Assert.Empty(await reader.QueryAsync<IDisposable>());
#if !CORE_NETSTANDARD2_0
        var streamed = new List<object>();
        await foreach (var entry in reader.QueryStreamAsync<object>()) streamed.Add(entry.Payload);
        AssertMixed(streamed);
#endif
    }

    [Fact]
    public async Task Query_CombinesWithOtherConditions()
    {
        using (var writer = CreateWriter()) writer.AppendMany(Mixed().Concat(Mixed()));

        using var reader = new LogReader(directory);
        var map = LogPayloadTypeMap.Load(directory);
        map.TryGetId(NameOf(typeof(Press)), out ushort press);
        map.TryGetId(NameOf(typeof(Note)), out ushort note);

        var query = new LogQuery { TypeIds = new[] { press, note } };
        Assert.Equal(new[] { "p", "n", "p", "n" }, (await reader.QueryAsync<INamed>(query)).Select(e => e.Payload.Name));
        Assert.Equal(new[] { "p", "p" }, (await reader.QueryAsync<Device>(query)).Select(e => e.Payload.Name));
        Assert.Empty(await reader.QueryAsync<Device>(new LogQuery { TypeIds = new[] { note } }));
        // The query object of the caller isn't changed.
        Assert.Equal(new[] { press, note }, query.TypeIds);

        Assert.Equal(new[] { "o", "p", "o" }, (await reader.QueryAsync<Device>(new LogQuery { Reverse = true, Limit = 3 })).Select(e => e.Payload.Name));
    }

    [Fact]
    public async Task TryRead_ReturnsAssignableTypes()
    {
        using var writer = CreateWriter();
        var press = writer.Append<object>(new Press { Name = "p", Force = 5 });
        using var reader = new LogReader(directory);
        Assert.Equal(5, Assert.IsType<Press>((await reader.TryReadAsync<object>(press)).entry.Payload).Force);
        Assert.True((await reader.TryReadAsync<Device>(press)).found);
        Assert.True((await reader.TryReadAsync<Press>(press)).found);
        Assert.False((await reader.TryReadAsync<Note>(press)).found);
        Assert.False((await reader.TryReadAsync<Animal>(press)).found);

        // Added to the log after the reader looked up the types.
        var oven = writer.Append<object>(new Oven { Temperature = 7 });
        Assert.Equal(7, Assert.IsType<Oven>((await reader.TryReadAsync<Device>(oven)).entry.Payload).Temperature);
        Assert.False((await reader.TryReadAsync<Press>(oven)).found);
    }

    [Fact]
    public async Task TypesAddedLater_AreFoundByFollowers()
    {
        using var writer = CreateWriter();
        using var reader = new LogReader(directory);
        Assert.Empty(await reader.QueryAsync<object>());

        LogEntryId? continuation = null;
        foreach (var item in Mixed())
        {
            writer.Append(item);
            var batch = await reader.ReadBatchAsync<object>(continuation: continuation);
            Assert.Equal(item.GetType(), Assert.Single(batch.Entries).Payload.GetType());
            continuation = batch.Continuation;
        }
    }

    [Fact]
    public async Task MessageLogReader_ForwardsActualTypes()
    {
        using var writer = CreateWriter();
        using var storage = new LogReader(directory);
        var sink = new CollectingSink<object>();
        var logReader = new MessageLogReader<object>(storage);
        logReader.ConnectTo(sink);
        using var cancellation = new CancellationTokenSource();
        var run = logReader.Run(cancellation.Token);
        foreach (var item in Mixed()) writer.Append(item);
        await WaitUntil(() => sink.Snapshot().Length == 3);
        cancellation.Cancel();
        try { await run; } catch (OperationCanceledException) { }

        AssertMixed(sink.Snapshot());
    }

    [Fact]
    public async Task MultiLogReader_ReturnsAssignableTypes()
    {
        using (var writer = CreateWriter()) writer.AppendMany(Mixed());

        using var single = new LogReader(directory);
        var reader = new MultiLogReader(new ILogReader[] { single });
        AssertMixed((await reader.QueryAsync<object>()).Select(e => e.Payload));
    }

    [Fact]
    public async Task EntriesStoredAsObject_StayReadable()
    {
        // As written by versions that stored the declared type.
        using (var writer = CreateWriter(CreateRegistry().Register(new LogPayloadType<object>())))
        {
            writer.Append<object>(new Press { Name = "old", Force = 3 });
            writer.Append(new Note { Name = "new" });
        }
        Assert.Equal(new[] { NameOf(typeof(object)), NameOf(typeof(Note)) }, await StoredTypes());

        using var reader = new LogReader(directory);
        var payloads = (await reader.QueryAsync<object>()).Select(e => e.Payload).ToList();
        Assert.Equal(2, payloads.Count);
        Assert.IsType<Note>(payloads[1]);
        Assert.Empty(await reader.QueryAsync<Press>());
    }

    [Fact]
    public async Task UnknownNames_AreSkippedUntilRegistered()
    {
        using (var writer = CreateWriter(CreateDeviceRegistry())) writer.AppendMany(Mixed());

        using var reader = new LogReader(directory);
        Assert.IsType<Note>(Assert.Single(await reader.QueryAsync<object>()).Payload);
        reader.PayloadTypes.Register(new LogPayloadType<Press>(name: "press"));
        reader.PayloadTypes.Register(new LogPayloadType<Oven>(name: "oven"));
        AssertMixed((await reader.QueryAsync<object>()).Select(e => e.Payload));
    }

    [Fact]
    public async Task UnregisteredTypes_AreNotReadIfImplicitTypesAreDisallowed()
    {
        using (var writer = CreateWriter(CreateDeviceRegistry())) writer.AppendMany(Mixed());

        using var reader = new LogReader(directory, CreateDeviceRegistry(allowImplicitTypes: false));
        Assert.Equal(new[] { typeof(Press), typeof(Oven) }, (await reader.QueryAsync<object>()).Select(e => e.Payload.GetType()));
        Assert.Equal(3, await reader.CountAsync());
    }

    [Fact]
    public async Task Reading_DoesNotRegisterTypes()
    {
        using (var writer = CreateWriter()) writer.AppendMany(Mixed());

        using var reader = new LogReader(directory);
        Assert.Equal(3, (await reader.QueryAsync<object>()).Count);
        // Still possible, and used from now on.
        reader.PayloadTypes.Register(new LogPayloadType<Note>((note, stream) => { }, data => new Note { Name = "own codec" }));
        Assert.Equal("own codec", ((Note)(await reader.QueryAsync<object>())[2].Payload).Name);
    }

    [Fact]
    public async Task ForbiddenTypes_AreSkipped()
    {
        // A log can contain any type name; the forbidden types of the JSON deserializer are never created.
        var types = CreateRegistry().Register(new LogPayloadType<Press>(name: NameOf(typeof(FileInfo))));
        using (var writer = CreateWriter(types)) writer.AppendMany(new object[] { new Press { Name = "p" }, new Note { Name = "n" } });

        using var reader = new LogReader(directory);
        Assert.IsType<Note>(Assert.Single(await reader.QueryAsync<object>()).Payload);
        Assert.Empty(await reader.QueryAsync<FileSystemInfo>());
    }
}

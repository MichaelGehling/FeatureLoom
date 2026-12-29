# FeatureLoom.LogStorage

A practical guide to the `FeatureLoom.LogStorage` namespace in `FeatureLoom.Core`.

Status: **Preview** – feature complete and extensively tested; the file format may still change until the first release ([plan](../../plans/storage-revamp/log-storage.md)).

LogStorage is an embedded, file-based, append-only log: entries of any type are appended to segment files, and an index next to them allows fast queries by time, flags and custom fields. It needs no server and no external packages, maintains itself (rotation, compression, retention) and recovers after crashes.

Use it for event logs, measurements, audit trails or replayable message streams of one application or one machine. It is not a replacement for a distributed system: there is one writer process per log, no replication and no network protocol.

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Schema and Payload Types](#schema-and-payload-types)
- [Codecs](#codecs)
- [Writing](#writing)
- [Querying](#querying)
- [Following a Log](#following-a-log)
- [Latest Value per Key](#latest-value-per-key)
- [Deleting Entries](#deleting-entries)
- [Maintenance: Rotation, Compression, Retention, Archive](#maintenance-rotation-compression-retention-archive)
- [Changing Options Later](#changing-options-later)
- [Snapshots and Several Logs](#snapshots-and-several-logs)
- [MessageFlow Integration](#messageflow-integration)
- [Several Processes](#several-processes)
- [Durability and Crash Recovery](#durability-and-crash-recovery)
- [Limits](#limits)
- [Target Framework Notes](#target-framework-notes)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/LogStorage/LogStorageGuideTests.cs`. All files of a log are specified in [docs/FileFormats.md](docs/FileFormats.md).

## Quick Start

```csharp
public class MachineEvent
{
    public DateTime Time { get; set; }
    public string Machine { get; set; }
    public int Level { get; set; }
    public string Text { get; set; }
}
```

```csharp
using var writer = new LogWriter("logs/machines");
writer.Append(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Level = 1, Text = "started" });

using var reader = new LogReader("logs/machines");
foreach (var entry in await reader.QueryAsync<MachineEvent>())
{
    Console.WriteLine($"{entry.Info.Id} {entry.Info.Timestamp:O} {entry.Payload.Text}");
}
```

The path is absolute or relative to the current directory; the folder is created if needed. Without further configuration, entries of any type are stored as JSON with the time of the append as timestamp. An existing log keeps its schema.

Everything else is set in the options: `new LogWriter(path, options => …)` changes the default options, or pass a `LogStorageOptions` object. The following sections show the parts.

## Core Concepts

- **Segment**: the log is split into segments (data file, index file and small helper files). Only the newest one, the active segment, is written; closed segments are compressed, archived or removed as a whole.
- **Entry id** (`LogEntryId`): segment number and entry number within the segment. Ids are ascending, never change and are never reused.
- **Index**: one small fixed-size record per entry with time, flags, payload type and custom fields. Filters are evaluated on the index; payloads are only read for matching entries.
- **Schema** (`LogIndexSchema`): defines which flags and fields the index has and how records are stored. All payload types share it. It is stored in the log and can be [changed later](#changing-the-schema-and-payload-types): the writer then starts a new segment, and older segments stay readable.
- **Payload type** (`LogPayloadType<T>`): defines for one class how its objects fill the flags and fields of the schema and how they are encoded. A log can have many.
- **Timestamps** in the index never decrease: an entry older than its predecessor gets the time of the predecessor. With a full record header, the original time is kept in the record.

## Benefits and Comparison

- **Part of one library**: payloads are encoded with FeatureLoom's JSON serializer or `SelectiveSerializer`, and logs connect directly to [MessageFlow](../MessageFlow/README.md) as sink and replayable source.
- **Embedded**: one folder, no server, no external packages, same file format on all target frameworks.
- **Typed and indexed**: entries are your objects; queries filter by time, flags and custom fields on a compact index and read only matching payloads.
- **Self-maintaining**: rotation, compression, retention and archiving run automatically; opening the writer repairs the state after a crash.
- **Live and replayable**: follow a log while it is written, get the latest value per key, and resume reading after a restart.
- **One writer, many readers**: readers in other processes of the same machine can read concurrently.

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| Text log files (Serilog, NLog, … file sinks) | Human-readable diagnostic logs, shipping to log platforms. | Querying means parsing text; LogStorage stores typed objects with an index. |
| SQLite and other embedded databases | Relational queries, in-place updates, transactions and joins. | Native library dependency; LogStorage is append-only and optimized for time-ordered appends, time-range queries and self-maintenance. |
| Kafka, EventStoreDB, time-series database servers | Replication and access from several machines. | LogStorage has one writer process per log, no server and no replication. |

## Schema and Payload Types

The index is like a table with one row per entry. The **schema** defines its columns, the **payload types** define how the objects of a class fill them:

| | Schema | Payload type |
|---|---|---|
| Defines | Names, kinds and sizes of the flags and fields | Where the values come from, and how the object itself is stored |
| Number per log | One at a time, shared by all classes; each segment keeps the one it was written with | One per class |
| Knows the class | No | Yes |
| Stored in the log | Yes | Only its name; the functions and the codec are code |
| Can be changed while the log is open | No | A registered type can't, but further types can be registered |
| Can be changed when the log is opened again | Everything, but only with `UpdateExistingLog = true`; otherwise a different schema is rejected | Functions: freely. Codec: if it can still read the older entries. Name: should stay the same |
| Effect of a change | New entries only | Functions: new entries only. Codec and name: also reading older entries |

Details about changes: [Changing the Schema and Payload Types](#changing-the-schema-and-payload-types).

Schema and payload types are connected by the names of the flags and fields. In this example, two classes share one schema. `OperatorNote` is a class with the properties `Machine` and `Text`:

```csharp
using var writer = new LogWriter(directory, options =>
{
    options.Schema = new LogIndexSchema(
        flagNames: new[] { "error" },
        fields: new[]
        {
            new LogFieldDefinition("machine", LogFieldKind.Handle, size: 4),
            new LogFieldDefinition("level", LogFieldKind.Raw, size: 1)
        },
        typeIdSize: 1);
    options.PayloadTypes.Register<MachineEvent>("MachineEvent", type => type
        .Timestamp(e => e.Time)
        .Flag("error", e => e.Level >= 3)
        .Field("machine", e => e.Machine)
        .Field("level", e => (ulong)e.Level));
    options.PayloadTypes.Register<OperatorNote>("OperatorNote", type => type
        .Field("machine", n => n.Machine));
});
using var reader = new LogReader(directory, writer.PayloadTypes);
```

Appended objects lead to these index values:

| Object | Time | Type | `error` | `machine` | `level` |
|---|---|---|---|---|---|
| `MachineEvent` with `Machine = "press-1"`, `Level = 3` | `Time` of the object | `MachineEvent` | set | `press-1` | 3 |
| `OperatorNote` with `Machine = "press-1"` | Time of the append | `OperatorNote` | not set | `press-1` | 0 |

A filter for `machine` = `press-1` matches both entries: `QueryAsync<object>` returns both objects, `QueryAsync<MachineEvent>` and `QueryAsync<OperatorNote>` only the one of their type. `CountAsync` and `QueryInfoAsync` use only the index and include both. The complete objects are stored in the data file; properties that aren't in the index can be read, but not used in a filter.

### Schema

- Set `Schema` before registering types: their flags and fields are checked against it, and an unknown name or a wrong kind of value throws an `ArgumentException`.
- Without `Schema`, an existing log keeps its schema; a new one gets a schema without flags and fields for up to 256 payload types. A schema that differs from the one of an existing log is [rejected](#changing-options-later).
- `typeIdSize`: size of the payload type in the index. The default of `LogIndexSchema` is 0 for logs with a single payload type; 1 byte allows 256 types, 2 bytes 65,536.

### Payload Types

`Register<T>(name, configure)` defines and registers the payload type for the class `T`. Both parameters are optional:

- `name`: name of the type in the log. Default: the name of the class. Set it explicitly, so the class can be renamed later.
- `configure`: action that gets the new `LogPayloadType<T>` and sets it up with the methods below.

All methods are optional. The functions passed to them are called for each append:

| Method | Defines | If not called |
|---|---|---|
| `.Timestamp(e => e.Time)` | Time of the entry | Time of the append |
| `.Flag("error", e => e.Level >= 3)` | When the flag is set. `.Flag("error")` sets it for every object of the class | Not set |
| `.Field("level", e => (ulong)e.Level)` | Value of a number field (`Raw`, `Ascending`, `Descending`) | 0; a filter can't tell it from a real 0 |
| `.Field("machine", e => e.Machine)` | Text of a `Handle` or `Hash` field | No text |
| `.UseCodec(codec)`, `.UseSelectiveCodec(…)` | How the object is converted to bytes and back, see [Codecs](#codecs) | JSON |

- The definition can't be changed after `Register`. More types can be registered at any time, also with `writer.PayloadTypes.Register`.
- An object is stored as its actual type, also if the variable has another type: the items of an `object[]` are stored as `MachineEvent`, `OperatorNote` and so on, with their flags and fields. Register each class: the definition of a base class is only used in the case below.
- Exceptions, where the type of the variable is used instead: it is registered and the actual type isn't (e.g. a common definition for an interface), the value is `null`, or the actual type can't be found by name later (e.g. anonymous types).
- Append LINQ results as a list or array (`ToList()`, `ToArray()`): the result of e.g. `Select` is an internal .NET type and can't be read back.
- Types that aren't registered are stored as JSON without flags and fields. To reject them, set `options.PayloadTypes = new LogPayloadTypeRegistry(schema, allowImplicitTypes: false)`. A reader with such a registry only returns objects of registered types; use it if you don't trust the origin of a log.
- Use separate options and payload types for each log.

A reader without the options of the writer, e.g. in another process, takes the schema from the log. It only has to register payload types with an explicit name or an own codec, without their flags and fields:

```csharp
using var reader = new LogReader(directory);
reader.PayloadTypes.Register<MachineEvent>("MachineEvent");
```

### Fields

A field is a value of an entry that is copied into the index, so queries can filter by it without reading the payload. `new LogFieldDefinition(name, kind, size)` defines it:

- `name`: unique name within the schema. `.Field(name, …)` of a payload type sets its value; `TryGetFieldIndex(name, …)` finds it for queries.
- `kind`: what is stored and how it can be searched, see the first table.
- `size`: number of bytes (1 to 8) the field takes in the index record of **every** entry. It isn't the length of the text: `Handle` and `Hash` fields accept texts of any length. What it limits depends on the kind, see the second table.

| Kind | Source | Use for |
|---|---|---|
| `Raw` | `ulong` | Numbers and enums; equality and range filters |
| `Ascending` / `Descending` | `ulong` | Numbers that only grow or only fall, e.g. sequence numbers; found by binary search |
| `Handle` | `string` | Values that repeat (machine, category, user); equality and predicate filters, key fields. Each different text is stored once in a table, the index holds its number |
| `Hash` | `string` | Values that rarely repeat (order number, correlation id); equality filters. The index holds a hash of the text |

| Kind | `size` limits | 1 byte | 2 bytes | 4 bytes | If exceeded |
|---|---|---|---|---|---|
| `Raw`, `Ascending`, `Descending` | The largest value | 255 | 65,535 | about 4.3 billion | The append fails with an `ArgumentException` |
| `Handle` | The number of different texts of the field in the whole log | 254 | 65,534 | about 4.3 billion | Queries stay correct, but have to read the records of the additional texts. In key fields, the append is rejected |
| `Hash` | The number of different hashes | 256 | 65,536 | about 4.3 billion | Queries stay correct, but have to read more records: different texts can have the same hash, and only the record tells them apart |

Choose the smallest size that is safe for the life of the log. In the example, `level` is never above 255, so 1 byte is enough. `machine` gets 4 bytes, so it can't run out of numbers; 2 bytes would do for up to 65,534 machines. For `Hash`, 4 bytes fit most logs. The source of number fields is a `ulong`, so add an offset to values that can be negative.

### Header Modes and Framing

Header modes (`headerMode`) define what is stored in front of each payload in the data file:

| Mode | Content | Consequence |
|---|---|---|
| `Full` (default) | Length, checksum and all index values | A lost or damaged index is rebuilt. Required for `Hash` and `Handle` fields |
| `FullReadable` | Like `Full` with fixed-width values | Easier to inspect, larger |
| `Minimal` | Length and checksum | Smallest with corruption detection; the index can't be rebuilt |
| `None` | Nothing | No corruption detection. Not for logs that are read while they are written, see [Limits](#limits) |

`framing: LogRecordFraming.Text` writes one readable line per record instead of a compact binary record. It is meant for debugging and simple text tools: files get larger, and writing and reading get slower.

## Codecs

Each payload type has its own codec, so they can be mixed in one log. The codec isn't stored in the log: readers must register the same one.

```csharp
options.PayloadTypes.Register<Measurement>("Measurement", type => type
    .UseSelectiveCodec(() => new Measurement(), members => members
        .Member(1, m => m.Sensor, (m, value) => m.Sensor = value)
        .Member(2, m => m.Value, (m, value) => m.Value = value)));

options.PayloadTypes.Register<string>("Text", type => type
    .UseCodec(
        encode: (text, stream) => { var data = Encoding.UTF8.GetBytes(text); stream.Write(data, 0, data.Length); },
        decode: data => data.ToString()));
```

| Codec | Result |
|---|---|
| `JsonLogEntryCodec<T>` (default) | Compact JSON; readable, tolerant to changed classes |
| `SelectiveLogEntryCodec<T>` | Only the declared members in a small binary form; members of unsupported types as JSON. Number the members from 1 without gaps; append new members, never reuse a number (`Removed<V>(n)` keeps the place of a removed one) |
| `DelegateLogEntryCodec<T>` / delegates | Own format |

## Writing

```csharp
LogEntryId id = writer.Append(machineEvent);
List<LogEntryId> ids = writer.AppendMany(machineEvents);
LogEntryId asyncId = await writer.AppendAsync(machineEvent);
List<LogEntryId> asyncIds = await writer.AppendManyAsync(machineEvents);
writer.Enqueue(machineEvent);
await writer.FlushAsync();
```

- `Append` writes each entry to the file before it returns. Use `AppendMany` for several entries: it writes them together and is many times faster per entry.
- `AppendAsync` and `Enqueue` queue the entry; a background loop writes everything queued so far as one batch. `Enqueue` doesn't report the result unless a callback is passed.
- Synchronous and queued appends are not ordered among each other.
- `LogFlushPolicy` (`options.Flush`) sets the batch delay, a queue limit and `FlushToDisk` (see [Durability](#durability-and-crash-recovery)).

## Querying

```csharp
var schema = reader.Schema;
schema.TryGetFieldIndex("machine", out int machine);
schema.TryGetFieldIndex("level", out int level);
schema.TryGetFlagMask("error", out ulong error);

var lastErrors = await reader.QueryAsync<MachineEvent>(new LogQuery
{
    From = DateTime.UtcNow.AddHours(-1),
    RequiredFlags = error,
    FieldFilters = new[] { LogFieldFilter.SourceEquals(machine, "press-1") },
    Reverse = true,
    Limit = 100
});

var warnings = await reader.QueryInfoAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueRange(level, 2, 3) } });
long presses = await reader.CountAsync(new LogQuery { FieldFilters = new[] { LogFieldFilter.SourceMatches(machine, name => name.StartsWith("press")) } });

var perMachine = await reader.CountByFieldAsync(machine);
var perHour = await reader.CountByTimeAsync(TimeSpan.FromHours(1));
```

- The `LogQuery` is optional: without it, all entries are covered.
- All criteria of a `LogQuery` must match. `From` is inclusive, `To` exclusive.
- `QueryAsync<T>` returns the entries of `T` and all types derived from it, each as its actual type. `T` can be an interface, or `object` for everything.
- Entries of types the reader doesn't know are skipped: types with an explicit name or an own codec have to be [registered](#payload-types), other types are found by their class name if their assembly is loaded. `QueryInfoAsync` and the counts use only the index and cover all types.
- `QueryStreamAsync<T>` returns an `IAsyncEnumerable` for large results (not in the .NET Standard 2.0 build).
- `ReadBatchAsync<T>` reads page by page: pass the `Continuation` of a batch to the next call. It can be stored and used after a restart.
- `TryReadAsync<T>(id)` reads a single entry.
- Entries whose record is damaged are skipped by payload queries.

## Following a Log

```csharp
LogEntryId? position = null;
while (!cancellationToken.IsCancellationRequested)
{
    var batch = await reader.ReadBatchAsync<MachineEvent>(new LogQuery { Limit = 256 }, position, cancellationToken);
    foreach (var entry in batch.Entries) Handle(entry);
    position = batch.Continuation;
    if (!batch.HasMore) await reader.WaitForEntriesAsync(batch.Continuation, TimeSpan.FromSeconds(1), cancellationToken);
}
```

Start with `reader.GetEndId()` as position to get only new entries. `MessageLogReader<T>` ([below](#messageflow-integration)) contains this loop and can store its position.

## Latest Value per Key

With a key state, the reader finds the latest entry of each key at any time without scanning the log, also after the segment with that entry was removed.

```csharp
options.KeyState = new LogKeyStatePolicy { KeyFields = { "machine" } };
```

```csharp
var current = await reader.QueryLatestAsync<MachineEvent>();
var yesterday = await reader.QueryLatestAsync<MachineEvent>(at: DateTime.UtcNow.AddDays(-1));
var series = await reader.QuerySeriesAsync<MachineEvent>(new LogQuery { From = DateTime.UtcNow.AddHours(-1) });
writer.DropKey(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Text = "removed" });
```

- Key fields must be `Handle` fields; use 4 bytes. By default, the payload type is part of the key.
- `QuerySeriesAsync` returns the entries of a period preceded by the state at its start.
- `DropKey` appends an entry that ends a key. `LogKeyStatePolicy.MaxAge` lets keys expire, `MaxRetiredValues` limits the values kept after their segments were removed.
- A key state can be added to an existing log at any time. Without `options.KeyState`, an existing log keeps its key state.

## Deleting Entries

```csharp
bool deleted = await writer.TryDeleteAsync(id);
int count = await writer.TryDeleteManyAsync(ids);
```

Deleted entries are only marked and no longer returned. Their content is cleared when the segment is compressed. With `options.Maintenance.SecureDelete = true` it is overwritten with every delete. This doesn't reach index values, the values of `Handle` fields, archives and backups. Delete several entries with one call of `TryDeleteManyAsync`; single deletes in closed segments are slow.

## Maintenance: Rotation, Compression, Retention, Archive

```csharp
options.Rotation.MaxSegmentSize = 64 * 1024 * 1024;
options.Rotation.MaxSegmentAge = TimeSpan.FromDays(1);

options.Maintenance.CompressAfter = TimeSpan.FromHours(1);

options.Retention.MaxAge = TimeSpan.FromDays(30);
options.Retention.MaxTotalSize = 10L * 1024 * 1024 * 1024;
options.Retention.MinFreeDiskSpace = 1024 * 1024 * 1024;
options.Retention.ArchiveDirectory = archiveDirectory;
```

- By default, segments are closed after 256 MB or one day. Compression, retention and archive are off.
- Compressed segments stay queryable. The default codec is Zstandard on .NET 11 and later, otherwise GZip. If older runtimes have to read the log, set `options.Maintenance.Compression = LogSegmentCompressions.GZip`.
- Retention removes complete closed segments, the oldest first; the active segment always stays. With `ArchiveDirectory` they are moved there. The archive itself isn't limited.
- Maintenance runs in the background. For control over the time, set `options.Maintenance.AutoRun = false` and call `RunMaintenanceAsync`.
- `writer.SegmentEvents` publishes a `LogSegmentEvent` after a segment was compressed, archived or deleted, e.g. to upload archived files.

## Changing Options Later

The writer copies the options when it is created. Changing the `LogStorageOptions` object afterwards has no effect; what can be changed while the log is open has a method:

```csharp
writer.ChangeRotation(rotation => rotation.MaxSegmentSize = 16 * 1024 * 1024);
writer.ChangeFlush(flush => flush.FlushToDisk = true);
writer.ChangeRetention(retention => retention.MaxAge = TimeSpan.FromDays(7));
writer.ChangeMaintenance(maintenance => maintenance.CompressAfter = TimeSpan.Zero);
writer.PayloadTypes.Register<Measurement>("Measurement");
```

- The action gets a copy of the current policy; values it doesn't set stay as they are. The change takes effect as a whole when the action returns.
- All other options are fixed until the log is opened again.
- A `LogReader` has no options; its properties, e.g. `SegmentListRefreshInterval`, can be changed at any time.

The schema and the key of the key state are stored in the log. Options that contradict them are rejected with an `ArgumentException` when the writer is created, and the log stays unchanged. Allow an intended change explicitly:

```csharp
options.Schema = newSchema;
options.UpdateExistingLog = true;
```

- A new schema applies to a new segment; existing segments aren't rewritten.
- Another key, or `options.KeyState = new LogKeyStatePolicy { Enabled = false }` to remove the key state, deletes the values kept of removed segments.
- An archive folder that belongs to another log is always rejected, also by `ChangeRetention`.

### Changing the Schema and Payload Types

Both can only be changed when the log is opened again. Entries that are already stored are never rewritten.

This works for the schema because every segment stores the schema it was written with:

1. The writer is opened with a new schema and `UpdateExistingLog = true`. It closes the active segment and starts a new one with the new schema.
2. The log now has segments with different schemas, e.g. segments 1 to 5 with the old one and segment 6 with the new one.
3. A query reads each segment with its own schema and finds the flags and fields of the filter by their names. So one query covers old and new segments.

A reader that was opened before the change also reads the new segments, but knows only the old flags and fields. Open it again to filter by new ones.

The effects of the possible changes:

| Change | Needs `UpdateExistingLog` | Effect on older entries |
|---|---|---|
| Add a flag or field | Yes | They don't have it: a filter that requires it doesn't match them, not even a filter for the value 0 |
| Remove a flag or field | Yes | They stay readable, but can't be filtered by it anymore |
| Rename a flag or field | Yes | Like removing the old one and adding a new one |
| Change the size of a field | Yes | None, filters work across both sizes |
| Change a field from number to text or back | Yes | Filters don't work for them. Use a new field name instead |
| Change a `Timestamp`, `Flag` or `Field` function | No | None, they keep their index values |
| Change the codec | No | Entries the new codec can't read are skipped by queries. Use a codec that reads both formats |
| Change the name of a payload type | No | They aren't found by `QueryAsync<T>` anymore, because they belong to the old name |
| Rename the class | No | None, if the payload type keeps its name |
| Register another payload type | No, possible at any time | None |

## Snapshots and Several Logs

```csharp
await writer.CreateSnapshotAsync(backupDirectory);

using var archive = new LogReader(archiveDirectory, writer.PayloadTypes);
var all = new MultiLogReader(new ILogReader[] { archive, reader });
var history = await all.QueryAsync<MachineEvent>();
```

- A snapshot is a complete, independent copy of the log. Appends continue meanwhile.
- Archives and snapshots are normal log folders: read them with a `LogReader`.
- `MultiLogReader` merges any logs by timestamp. It doesn't own the readers: dispose them yourself.

## MessageFlow Integration

```csharp
var sender = new Sender<MachineEvent>();
sender.ConnectTo(new LogWriterSink<MachineEvent>(writer, onError: e => Console.WriteLine(e.Message)));

var storageReader = new MessageLogReader<MachineEvent>(reader, positionStore: new StorageLogPositionStore("positions", "consumer-1"));
storageReader.ProcessMessage<MachineEvent>(e => Console.WriteLine(e.Text));
Task following = storageReader.Run(cancellationToken);
```

- `LogWriterSink<T>` writes all received messages to the log.
- `MessageLogReader<T>` forwards the stored entries and then follows the log. With a position store it continues after a restart; after a crash, the last messages can be forwarded again (at-least-once).
- `MessageLog<T>` can additionally store its messages: `new MessageLog<T>(bufferSize, writer)`.

## Several Processes

- One process writes (`writer.lock` enforces it), any number of processes on the same machine can read at the same time.
- Readers in other processes poll for new entries (`LogReader.ExternalWritePollInterval`, 100 ms) and new segments (`SegmentListRefreshInterval`, 1 s).
- Don't access a log on a network share from several machines at the same time.

## Durability and Crash Recovery

- When `Append` / `AppendMany` return or the task of an asynchronous append completes, the entries are handed over to the operating system. They survive a crash of the process.
- To survive a power loss as well, set `options.Flush.FlushToDisk = true`. Each batch then waits for the disk, so prefer batches.
- Opening the writer repairs incomplete ends of files, unfinished maintenance and, with a full record header, missing or damaged index files. `options.VerifyIndexes = true` compares all index files with the data; this reads the whole log.
- A reader never modifies the log.

## Limits

- One writer process per log; no replication, no transactions across logs.
- **Header mode `None` and live reading**: a record's length isn't stored, so the newest entry ends at the end of the data file. A reader that reads it while the next entries are being written can get bytes of these entries appended to the payload. Use `Minimal` or `Full` for logs that are read while they are written.
- Filters on `Raw`, `Handle` and `Hash` fields scan the index of the selected time range; summaries of index blocks and segments let them skip parts without matches.
- A segment covers about 5 days with the default time resolution (100 µs) and starts a new one afterwards.
- Zstandard segments and the codecs of your payload types aren't readable everywhere: readers need .NET 11 or later for the former, and the same codec registration for the latter.
- Deletes don't reach archives and backups.

## Target Framework Notes

- Zstandard segment compression (`ZstdLogSegmentCompression`) exists only in the net11.0 build.
- `QueryStreamAsync` (`IAsyncEnumerable`) is not available on netstandard2.0 / .NET Framework 4.8; use `QueryAsync` there.
- Everything else, including the file format, is the same on all target frameworks.

## Related Namespaces

- [MessageFlow](../MessageFlow/README.md): `MessageLog<T>` optionally persists messages to a log; `MessageLogReader<T>` reads a log as a message source.
- [Serialization](../Serialization/README.md): JSON (default payload codec) and `SelectiveSerializer` (compact codec).

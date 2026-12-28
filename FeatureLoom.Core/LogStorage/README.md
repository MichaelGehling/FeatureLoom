# FeatureLoom.LogStorage

A practical guide to the `FeatureLoom.LogStorage` namespace in `FeatureLoom.Core`.

LogStorage is an embedded, file-based, append-only log: entries of any type are appended to segment files, and an index next to them allows fast queries by time, flags and custom fields. It needs no server and no external packages, maintains itself (rotation, compression, retention) and recovers after crashes.

Use it for event logs, measurements, audit trails or replayable message streams of one application or one machine. It is not a replacement for a distributed system: there is one writer process per log, no replication and no network protocol.

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Schema and Payload Types](#schema-and-payload-types)
- [Codecs](#codecs)
- [Writing](#writing)
- [Querying](#querying)
- [Following a Log](#following-a-log)
- [Latest Value per Key](#latest-value-per-key)
- [Deleting Entries](#deleting-entries)
- [Maintenance: Rotation, Compression, Retention, Archive](#maintenance-rotation-compression-retention-archive)
- [Snapshots and Several Logs](#snapshots-and-several-logs)
- [MessageFlow Integration](#messageflow-integration)
- [Several Processes](#several-processes)
- [Durability and Crash Recovery](#durability-and-crash-recovery)
- [Limits](#limits)

The code of this guide is compiled and run by `FeatureLoom.Tests/LogStorage/LogStorageGuideTests.cs`. All files of a log are specified in [FileFormats.md](FileFormats.md).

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
var options = new LogStorageOptions { Directory = directory };
var types = new LogPayloadTypeRegistry(options.Schema, LogPayloadTypeMap.Load(directory));

using var writer = new LogWriter(options, types);
writer.Append(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Level = 1, Text = "started" });

using var reader = new LogReader(directory, types);
foreach (var entry in await reader.QueryAsync<MachineEvent>(new LogQuery()))
{
    Console.WriteLine($"{entry.Info.Id} {entry.Info.Timestamp:O} {entry.Payload.Text}");
}
```

Without further configuration, a log holds a single payload type, stores it as JSON and uses the time of the append as timestamp.

## Core Concepts

- **Segment**: the log is split into segments (data file, index file and small helper files). Only the newest one, the active segment, is written; closed segments are compressed, archived or removed as a whole.
- **Entry id** (`LogEntryId`): segment number and entry number within the segment. Ids are ascending, never change and are never reused.
- **Index**: one small fixed-size record per entry with time, flags, payload type and custom fields. Filters are evaluated on the index; payloads are only read for matching entries.
- **Schema** (`LogIndexSchema`): defines what the index contains and how records are stored. It can be changed later: the writer then starts a new segment, and older segments stay readable.
- **Payload type** (`LogPayloadType<T>`): defines how the index values are derived from an object and how the object is encoded.
- **Timestamps** in the index never decrease: an entry older than its predecessor gets the time of the predecessor. With a full record header, the original time is kept in the record.

## Schema and Payload Types

```csharp
var schema = new LogIndexSchema(
    flagNames: new[] { "error" },
    fields: new[]
    {
        new LogFieldDefinition("machine", LogFieldKind.Handle, 4),
        new LogFieldDefinition("level", LogFieldKind.Raw, 1)
    },
    typeIdSize: 1);

var types = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
types.Register(new LogPayloadType<MachineEvent>(name: "MachineEvent")
    .Timestamp(e => e.Time)
    .Flag("error", e => e.Level >= 3)
    .Field("machine", e => e.Machine)
    .Field("level", e => (ulong)e.Level));

var options = new LogStorageOptions { Directory = directory, Schema = schema };
```

- The options and the registry must use the same `LogIndexSchema` instance.
- `typeIdSize`: 0 (default) for a single payload type, 1 or 2 bytes for logs with several types.
- Types that aren't registered are stored as JSON without flags and fields. Pass `allowImplicitTypes: false` to the registry to reject them.
- Set the name of a payload type explicitly: it is stored in the log, so the class can be renamed later.

Field kinds:

| Kind | Source | Use for |
|---|---|---|
| `Raw` | `ulong` | Numbers and enums; equality and range filters |
| `Ascending` / `Descending` | `ulong` | Numbers that only grow or only fall, e.g. sequence numbers; found by binary search |
| `Handle` | `string` | Values that repeat (machine, category, user); equality and predicate filters, key fields |
| `Hash` | `string` | Values that rarely repeat (order number, correlation id); equality filters |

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
types.Register(new LogPayloadType<Measurement>(
    new SelectiveLogEntryCodec<Measurement>(new SelectiveSerializer<Measurement>(() => new Measurement())
        .Member(1, m => m.Sensor, (m, value) => m.Sensor = value)
        .Member(2, m => m.Value, (m, value) => m.Value = value)),
    name: "Measurement"));

types.Register(new LogPayloadType<string>(
    encode: (text, stream) => { var data = Encoding.UTF8.GetBytes(text); stream.Write(data, 0, data.Length); },
    decode: data => data.ToString(),
    name: "Text"));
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

var perMachine = await reader.CountByFieldAsync(machine, new LogQuery());
var perHour = await reader.CountByTimeAsync(TimeSpan.FromHours(1), new LogQuery());
```

- All criteria of a `LogQuery` must match. `From` is inclusive, `To` exclusive.
- `QueryAsync<T>` returns only entries of the payload type `T`. `QueryInfoAsync` and the counts use only the index and cover all types.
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
var current = await reader.QueryLatestAsync<MachineEvent>(new LogQuery());
var yesterday = await reader.QueryLatestAsync<MachineEvent>(new LogQuery(), at: DateTime.UtcNow.AddDays(-1));
var series = await reader.QuerySeriesAsync<MachineEvent>(new LogQuery { From = DateTime.UtcNow.AddHours(-1) });
writer.DropKey(new MachineEvent { Time = DateTime.UtcNow, Machine = "press-1", Text = "removed" });
```

- Key fields must be `Handle` fields; use 4 bytes. By default, the payload type is part of the key.
- `QuerySeriesAsync` returns the entries of a period preceded by the state at its start.
- `DropKey` appends an entry that ends a key. `LogKeyStatePolicy.MaxAge` lets keys expire, `MaxRetiredValues` limits the values kept after their segments were removed.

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

## Snapshots and Several Logs

```csharp
await writer.CreateSnapshotAsync(backupDirectory);

using var archive = new LogReader(archiveDirectory, archiveTypes);
var all = new MultiLogReader(new ILogReader[] { archive, reader });
var history = await all.QueryAsync<MachineEvent>(new LogQuery());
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

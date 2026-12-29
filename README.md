# FeatureLoom
![FeatureLoom Image](https://raw.githubusercontent.com/MichaelGehling/FeatureLoom/master/Resources/FeatureLoom_256.png)

FeatureLoom is a C# library for lean, decoupled and fast application code: local messaging, JSON serialization, an embedded log storage, synchronization primitives and many helpers.

Design principles:
- **Lean:** simple defaults, opt-in control. `FeatureLoom.Core` has no external dependencies.
- **Fast:** low allocations, hot paths are benchmarked.
- **Sync and async:** most APIs offer both, so each caller can choose.
- **One library:** the namespaces build on each other (services, time, locks, messaging, serialization, storage), so one package with shared concepts covers needs that otherwise take several libraries.

> Status: pre-release (`alpha`). Most namespaces are stable and well tested; some are being reworked (see the [namespace map](#namespace-map)).

## Contents
- [Packages and target frameworks](#packages-and-target-frameworks)
- [Installation](#installation)
- [Five-minute tour](#five-minute-tour)
- [Namespace map](#namespace-map)
- [Performance](#performance)
- [Building and testing](#building-and-testing)
- [License](#license)

## Packages and target frameworks
| Package | Content | Target frameworks |
|---|---|---|
| `FeatureLoom.Core` | Everything without external dependencies (all namespaces below) | net11.0, net8.0, netstandard2.1, netstandard2.0 (incl. .NET Framework 4.8) |
| `FeatureLoom.Web` | Kestrel-based web server, web endpoints, security (users, sessions, identities). A redesign based on ASP.NET minimal APIs is planned | netstandard2.1, netstandard2.0 |
| `FeatureLoom` | Bundle of `FeatureLoom.Core` and `FeatureLoom.Web` | netstandard2.1, netstandard2.0 |
| `FeatureLoom.Forms` | Windows Forms helpers and controls (logging window, property control) | .NET Framework 4.8 |
| `FeatureLoom.Deprecated` | Old components kept for existing users | netstandard2.1, netstandard2.0 |

Modern .NET (net8/net11, netstandard2.1) is the main focus; netstandard2.0 stays compatible. Features that need .NET 11 APIs (e.g. the Zstd codec of LogStorage) exist only in the net11.0 build.

## Installation
```
dotnet add package FeatureLoom.Core --prerelease
```
The package contains the XML documentation of all APIs, which IDEs and AI coding assistants use directly.

## Five-minute tour
**MessageFlow** – connect senders, connectors and receivers ([manual](FeatureLoom.Core/MessageFlow/README.md)):
```csharp
var sender = new Sender<string>();
var receiver = new QueueReceiver<string>();
sender.ConnectTo(receiver);

sender.Send("System started");
if (receiver.TryReceive(out string message)) Console.WriteLine(message);
```

**JSON** – fast serializer and deserializer ([manual](FeatureLoom.Core/Serialization/docs/README.md)):
```csharp
var serializer = new JsonSerializer();
var deserializer = new JsonDeserializer();

string json = serializer.Serialize(order);
if (deserializer.TryDeserialize(json, out Order copy)) { /* ... */ }
```

**LogStorage** – embedded append-only log with queries ([manual](FeatureLoom.Core/LogStorage/README.md)):
```csharp
using var writer = new LogWriter("logs/machines");
writer.Append(new MachineEvent { Machine = "press-1", Text = "started" });

using var reader = new LogReader("logs/machines");
foreach (var entry in await reader.QueryAsync<MachineEvent>()) Console.WriteLine(entry.Payload.Text);
```

**Synchronization** – lightweight locks, sync and async:
```csharp
var microLock = new MicroLock();
using (microLock.Lock()) { /* short critical section */ }

var featureLock = new FeatureLock();
using (await featureLock.LockAsync()) { /* may await inside */ }
```

**Services** – simple service locator with automatic creation:
```csharp
Service<Settings>.Instance.Timeout = 5.Seconds();
```

## Namespace map
All namespaces are part of `FeatureLoom.Core` and start with `FeatureLoom.`.
Status: **Stable** = ready to use · **Preview** = usable, API or format may change · **Legacy** = works, rework planned · **Planned for removal** = will be replaced.

| Namespace | Purpose | Status | Manual |
|---|---|---|---|
| `MessageFlow` | Local messaging: senders, receivers, connectors and endpoints, sync and async | Stable | [README](FeatureLoom.Core/MessageFlow/README.md) |
| `Serialization` | JSON serializer/deserializer, compact `SelectiveSerializer`, Base64 streams, XML helpers | Stable (JSON, Base64), Preview (Selective) | [README](FeatureLoom.Core/Serialization/README.md), [JSON docs](FeatureLoom.Core/Serialization/docs/README.md) |
| `LogStorage` | Embedded file-based append-only log with queries, compression, retention, crash recovery | Preview (file format not yet released) | [README](FeatureLoom.Core/LogStorage/README.md), [file formats](FeatureLoom.Core/LogStorage/docs/FileFormats.md) |
| `Synchronization` | `MicroLock`, `FeatureLock`, `MicroValueLock`, async wait handles and events, task helpers, shared data | Stable | [README](FeatureLoom.Core/Synchronization/README.md) |
| `DependencyInversion` | `Service<T>` locator with named and context-local instances, `Factory` | Stable | [README](FeatureLoom.Core/DependencyInversion/README.md) |
| `Helpers` | Pools, buffers, lazy values, `UndoRedo`, misc helpers | Stable | [README](FeatureLoom.Core/Helpers/README.md) |
| `Collections` | Circular log buffer, in-memory cache, priority queue, lazy collections, byte/text segments, string caches | Stable | [README](FeatureLoom.Core/Collections/README.md) |
| `Extensions` | Extension methods for strings, collections, numbers, tasks, … | Stable | [README](FeatureLoom.Core/Extensions/README.md) |
| `Time` | `AppTime`, time extensions (`42.Seconds()`), `TimeFrame`, `TimeKeeper` | Stable | [README](FeatureLoom.Core/Time/README.md) |
| `Scheduling` | Scheduler service for timed and recurring actions, delayed invocation | Stable | [README](FeatureLoom.Core/Scheduling/README.md) |
| `Logging` | `Log` and filtered `OptLog` facades; console, file and in-memory loggers connected via MessageFlow | Stable | [README](FeatureLoom.Core/Logging/README.md) |
| `RPC` | Remote procedure calls over MessageFlow connections | Legacy, moves into `MessageFlow` | – |
| `TCP` | MessageFlow endpoints for TCP servers and clients | Legacy, moves into `MessageFlow` | – |
| `Statemachines` | State machines whose states run as sync/async jobs | Preview, moves into `Helpers` | – |
| `Storages` | Generic storage service interface (files, memory, certificates) | Planned for removal (replaced by an object storage) | – |

## Performance
Hot paths are measured with BenchmarkDotNet in `FeatureLoom.PerformanceTests`. Serialization results and tuning: [JSON performance](FeatureLoom.Core/Serialization/docs/08-performance.md).

## Building and testing
- Solution: `FeatureProjects.sln`.
- Tests: `dotnet test FeatureLoom.Tests/FeatureLoom.Tests.csproj -f net11.0` (xUnit; also runs on net10.0, net9.0, net8.0 and net48).
- Benchmarks: `dotnet run -c Release --project FeatureLoom.PerformanceTests`.

## License
See [LICENSE](LICENSE).
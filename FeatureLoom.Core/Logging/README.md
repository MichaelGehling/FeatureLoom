# FeatureLoom.Logging

Application logging: a simple static `Log` facade, the filter-based `OptLog` that costs nearly nothing for disabled messages, and console, file and in-memory loggers that are connected via [MessageFlow](../MessageFlow/README.md).

Status: **Stable**. The logger and filter settings derive from the legacy `Storages.Configuration`; they will migrate together with the planned Object Storage.

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Log: Simple Logging](#log-simple-logging)
- [OptLog: Filtered Logging](#optlog-filtered-logging)
- [Loggers](#loggers)
- [Custom Sinks and Testing](#custom-sinks-and-testing)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Logging/LoggingGuideTests.cs`.

## Quick Start

```csharp
Log.INFO("Service started");                          // always sent to the loggers
Log.ERROR("Connection lost", "Retrying in 5 s");      // short text + detail text

int count = 42;
OptLog.INFO()?.Build($"Processed {count} items");   // formatted only if INFO passes the filters
OptLog.TRACE()?.Build($"Item {count} done");         // TRACE is off by default: no formatting, no allocation
```

By default the console shows WARNING and more important messages, and `logs/log.txt` receives all messages.

## Core Concepts

- **Levels.** `Loglevel` goes from `IMPORTANT` (0) over `CRITICAL`, `ERROR`, `WARNING`, `INFO`, `DEBUG` to `TRACE` (6). A lower value is more important. `IMPORTANT` is for messages that must always appear, e.g. a startup banner; it is not an error.
- **Two front ends.**
  - `Log` (backed by `Service<LogService>`) always creates and sends the message; each logger decides by its own level whether it writes it.
  - `OptLog` (backed by `Service<OptLogService>`) decides *before* the message is created. Its level methods return a pooled logger or `null`, so `OptLog.DEBUG()?.Build(...)` skips formatting completely when the message is filtered out.
- **Message flow.** Both front ends post a `LogMessage` struct into `Log.LogSink`. From there it is forwarded to
  - `Log.QueuedLogSource`: a queue with its own thread, connected to the default `ConsoleLogger`; use it for slow sinks.
  - `Log.SyncLogSource`: synchronous in the logging thread, connected to the default `FileLogger`; connected sinks must be fast.
- **Loggers are message sinks.** `ConsoleLogger`, `FileLogger` and `InMemoryLogger` implement `IMessageSink`, so every MessageFlow element (filters, splitters, queues, your own sinks) can be connected to the log sources.
- **Caller information.** File, member and line are captured by compiler attributes, without stack walking. Stack traces are only added on request.

## Benefits and Comparison

- **Part of one library**: loggers are MessageFlow sinks; services are `Service<T>` instances that `TestHelper.PrepareTestContext()` isolates per test and that capture errors and warnings for assertions; time stamps come from [AppTime](../Time/README.md); the `InMemoryLogger` is a `CircularLogBuffer` from [Collections](../Collections/README.md).
- **Zero cost for disabled messages**: `OptLog.X()?.Build(...)` does not evaluate the message expression at all, without a source generator and without `IsEnabled` checks around every call.
- **Fine-grained filters at runtime**: enable DEBUG for one file, method, line range or request context, or mute a noisy component, without restarting.
- **Batteries included**: colored console output with optional stderr for errors, a file logger with size-based rotation into a zip archive and an archive size limit, and an in-memory logger for diagnostics pages and tests.
- **No dependencies**: no DI container, configuration framework or extra package needed.

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| `Microsoft.Extensions.Logging` | Abstraction for DI-based applications with a provider ecosystem and category-based filtering from configuration. | Requires an `ILogger` per class via DI; zero-cost disabled logging needs `IsEnabled` checks or the `LoggerMessage` source generator. FeatureLoom's loggers are static facades with filters by file, method, line and context. No provider ecosystem; connect your own MessageFlow sink instead. |
| Serilog | Structured logging with message templates, enrichers and many sinks (Seq, Elasticsearch, …). | Serilog keeps properties as structured data; FeatureLoom logs formatted text with fixed fields (level, context, caller, thread, time). No structured sinks out of the box. |
| NLog | Highly configurable routing of messages to many targets via configuration files. | NLog has more targets and layout options; FeatureLoom is configured in code (or via `Configuration` storage) and covers console, file and memory. |
| `Console.WriteLine`, `Debug.WriteLine` | Quick output without setup. | No levels, filters, files or caller information; FeatureLoom's `Log.INFO` is as short to write. |

## Feature Catalog

| Type | Purpose | Section |
|---|---|---|
| `Log`, `LogService` | Static facade and service: level methods, `LogOnException`, sinks and sources. | [Log](#log-simple-logging) |
| `OptLog`, `OptLogService` | Filtered logging with whitelist/blacklist filters and a roaming context. | [OptLog](#optlog-filtered-logging) |
| `OptLogService.FilteredLogger`, `FilteredLoggerExtension` | Pooled logger returned by `OptLog` and its `Build`/`Send` methods. | [OptLog](#optlog-filtered-logging) |
| `LogMessage`, `Loglevel` | The message struct with its print formats, and the levels. | [Custom Sinks](#custom-sinks-and-testing) |
| `ConsoleLogger`, `FileLogger`, `InMemoryLogger` | Writers for console, file (with archive) and memory. | [Loggers](#loggers) |

## Log: Simple Logging

```csharp
Log.FORCE("Version 1.2 starting");                        // level IMPORTANT
Log.WARNING("Disk almost full", detailText: "C: 95 %");
Log.ERROR("Unexpected state", addStackTrace: true);
Log.INFO(this.GetHandle(), "Connected");                  // the object handle is the log context
Log.CRITICAL("Database lost");

Log.LogOnException("Loading config",
	() => throw new InvalidOperationException("File missing"),
	rethrowException: false);                             // logs an ERROR with the exception as detail text

Log.Settings.addStackTraceToErrors = true;                // every ERROR and CRITICAL gets a stack trace
```

- Every level method exists with and without an `ObjectHandle` as context. An appended stack trace starts at the calling method.
- `LogOnException` can also log the start and the end of the action and uses `exceptionLogLevel` (default `ERROR`) for the exception.

## OptLog: Filtered Logging

A message passes if its level is at least as important as `globalLogLevel` (default `INFO`) and no blacklist filter matches, or if it is less important and a whitelist filter matches.

```csharp
OptLog.ApplySettings(new OptLogService.Settings()
{
	globalLogLevel = Loglevel.WARNING,
	whiteListFilterSettings =
	{
		// DEBUG and more important from the network code
		new OptLogService.LogFilterSettings() { sourceFileMask = "*Network*", maxloglevel = Loglevel.DEBUG }
	},
	blackListFilterSettings =
	{
		// mute warnings of health checks
		new OptLogService.LogFilterSettings() { contextMask = "HealthCheck*", minloglevel = Loglevel.WARNING }
	}
});

OptLog.WARNING("HealthCheck-DB")?.Build("Slow response");   // muted
OptLog.INFO()?.Build("Not from network code");               // filtered by the global level
```

- **Filter fields.** `minloglevel`/`maxloglevel` restrict the levels a filter applies to (`minloglevel` is the *most important*, `maxloglevel` the *least important* level). `sourceFileMask`, `methodMask` and `contextMask` support `*` and `?`; `minLine`/`maxLine` limit the line range. All set fields must match.
- **Changing filters.** `AddWhiteListFilter`/`AddBlackListFilter` add a filter at runtime; `ApplySettings` replaces all of them.
- **Settings from storage.** `OptLogService.Settings` and `Log.Settings` are `Configuration`s, but they are not loaded automatically. Load them explicitly, e.g. at startup:

```csharp
var settings = new OptLogService.Settings();
if (settings.TryUpdateFromStorage(false)) OptLog.ApplySettings(settings);
Log.Settings.TryUpdateFromStorage(false);
```
- **Context.** Pass it as an argument (`OptLog.INFO("Request42")`) or set the roaming context `OptLog.LogContext`, which flows into called and awaited code (it is an `AsyncLocal`):

```csharp
OptLog.LogContext = "Request42";
OptLog.WARNING()?.Build("Retrying");     // context "Request42"
OptLog.LogContext = null;
```

- **Build overloads.** `Build(message)`, `Build(message, detailText)`, `Build(message, exception)` and variants with `addStackTrace`. For an exception, the message and stack trace of the innermost exception become the detail text. `Send(in LogMessage)` sends a prepared message. ERROR and CRITICAL messages get a stack trace by default (`logLevelsToAddStackTrace`).
- **Other levels.** `OptLog.WithLevel(level)` returns the logger for a level only known at runtime.
- **Always use `?.`.** Calling `Build` without `?.` on a filtered message does nothing but log a warning about the wrong usage (`logOnWrongUsage`). A logger that you don't build must be disposed to return it to the pool.

## Loggers

```csharp
Log.DefaultConsoleLogger.config.loglevel = Loglevel.INFO;     // console shows INFO and more important
Log.DefaultFileLogger.config.logFileLoglevel = Loglevel.DEBUG; // file skips TRACE

var fileLogger = new FileLogger(new FileLogger.Config()
{
	logFilePath = "logs/network.txt",
	archiveFilePath = "logs/networkArchive.zip",
	logFileSizeLimitInMB = 2,
	logFilesArchiveLimitInMB = 20
});
Log.SyncLogSource.ConnectTo(fileLogger);
// ...
Log.SyncLogSource.DisconnectFrom(fileLogger);
fileLogger.Dispose();                                          // writes the remaining messages
```

- **`ConsoleLogger`**: writes WARNING and more important (configurable) with a color per level; ERROR and CRITICAL go to stderr, unless `useErrorStream` is set to `false` to write everything to stdout (e.g. for hosts or pipelines that treat stderr output as failure). `format` and `timeStampFormat` define the line; `omitLoggingWithoutConsole` skips writing in processes without a console window. Its `config` is loaded from storage with the first message and then updated on storage changes. Messages that are no `LogMessage` are written via `ToString()` regardless of the level.
- **`FileLogger`**: queues messages and writes them in batches on its own task (`delayAfterWritingInMs`, default 100 ms; messages of `skipDelayLogLevel`, default ERROR, are written without delay). When the file reaches `logFileSizeLimitInMB` (default 5), it is moved into the zip archive (`compressedArchive`, default) or renamed next to the log file with a time stamp. The archive never exceeds `logFilesArchiveLimitInMB` (default 100): the oldest archived files are deleted first, and a file larger than the limit is not kept at all. `newFileOnStartup` archives an existing log file on start. The queue holds `maxQueueSize` messages; newer messages are dropped on overflow and a warning is written. `Dispose()` stops the writer task and writes the messages still queued; `Stop()`/`Start()` pause and resume it.
- **`InMemoryLogger`**: keeps the last `bufferSize` messages; `GetAllLogMessages()` returns them oldest first.
- Placeholders of the format strings: `{0}` time stamp, `{1}` level, `{2}` message, `{3}` thread ID, `{4}` context, `{5}` source file, `{6}` line, `{7}` caller, `{8}` detail text. An empty `logFileLogFormat` uses `LogMessage.defaultFormat`.

## Custom Sinks and Testing

Any `IMessageSink` can be connected to the log sources. Use `SyncLogSource` only for fast sinks and `QueuedLogSource` for anything that may block.

```csharp
var memoryLogger = new InMemoryLogger(1000);
Log.SyncLogSource.ConnectTo(memoryLogger);

int errorCount = 0;
var errorCounter = new ProcessingEndpoint<LogMessage>(msg => { if (msg.level <= Loglevel.ERROR) errorCount++; });
Log.SyncLogSource.ConnectTo(errorCounter);

Log.ERROR("Something failed");
LogMessage last = memoryLogger.GetAllLogMessages().Last();
string line = last.Print("{1}: {2}");                    // "ERROR: Something failed"
```

In tests, `TestHelper.PrepareTestContext()` creates fresh `LogService`/`OptLogService` instances, disconnects the default loggers and collects errors and warnings in `testContext.logErrors` and `testContext.logWarnings`.

## Thread Safety and Allocations

- `Log`, `OptLog`, their services and all loggers are thread-safe.
- A `LogMessage` is a struct. `Log` level methods always build the message, including the context string of an `ObjectHandle`, even if no logger writes it.
- `OptLog` level methods allocate nothing for a filtered message. For a passing message the `FilteredLogger` comes from a pool and returns to it in `Build`/`Send`.
- `SyncLogSource` sinks run in the thread of the caller; the file logger only enqueues there. The console logger runs on the queue thread of `QueuedLogSource`.

## Target Framework Notes

The API and behavior are identical on all target frameworks.

## Pitfalls and Limits

- **Replacing `DefaultConsoleLogger`/`DefaultFileLogger` doesn't rewire.** The properties only hold references; connect a new logger to `QueuedLogSource`/`SyncLogSource` yourself and disconnect the old one.
- **The default file logger starts with `LogService`.** The first use of `Log` or `OptLog` creates `logs/log.txt` relative to the working directory and archives an existing file into `logs/logArchive.zip`.
- **`Log` ignores the `OptLog` filters.** Only the levels of the individual loggers apply to `Log` messages.
- **Context filters don't match context-less messages.** A blacklist filter with `contextMask` never suppresses a message without a context, and a whitelist filter with `contextMask` never enables one.
- **The roaming context doesn't flow back.** A value set inside `Task.Run` or an awaited method is not visible to the caller afterwards.
- **Filtered loggers are pooled.** Don't keep a `FilteredLogger`; build exactly once or dispose it.
- **Text, not structured data.** Messages are formatted strings; for structured queries store entries in a [LogStorage](../LogStorage/README.md).
- **Dispose file loggers you create.** A `FileLogger` runs a writer task until it is stopped; without `Dispose()` (or `Stop()`) the task and the queued messages stay alive. Disconnect it from its source first.

## Related Namespaces

- [MessageFlow](../MessageFlow/README.md) — the sources, sinks and queues behind the logging flow.
- [DependencyInversion](../DependencyInversion/README.md) — `Service<T>` instances of `LogService` and `OptLogService`.
- [Helpers](../Helpers/README.md) — `TestHelper.PrepareTestContext()` for isolated tests with log capture.
- [Collections](../Collections/README.md) — `CircularLogBuffer` behind `InMemoryLogger`.
- [LogStorage](../LogStorage/README.md) — a queryable, append-only log for structured entries.

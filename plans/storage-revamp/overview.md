# Storage Revamp – Overview

## Goals
1. ✅ New **Log Storage**: append-only data plus an index built alongside it for fast lookup by timestamp, flags and custom fields.
2. ⬜ New **Object Storage**: replaces `IStorageReader`/`IStorageWriter` (`FeatureLoom.Core/Storages`).
3. Old storage stays until the new one is stable, then moves to `FeatureLoom.Deprecated`.

## Positioning
An embedded, zero-install log store for applications where a server-based solution (Kafka, time-series DB, log server) would be overkill: fast, file-based, self-maintaining, copy-to-backup. Covers the common cases without the heavy environment; it does not aim to replace these products (see non-goals in [log-storage.md](log-storage.md)).

## Robustness requirements
- **File format versioning from day one**: every segment/index/lookup table file carries a format version; readers support all older versions, writers write the current one. Format changes are documented.
- **Crash/recovery testing**: simulated crashes at arbitrary write points (torn writes, missing index tail, partial lookup table), plus randomized (fuzz-style) operation sequences verifying that every flushed entry is readable and nothing corrupt is returned.

## Target priority
- **Main focus**: modern .NET (net8, net10, net11, netstandard2.1). Performance work, design trade-offs and benchmarks are optimized for these.
- **net48 / netstandard2.0**: must stay functionally compatible (fallback code paths via `#if NETSTANDARD2_0`, e.g. software CRC32), but no design compromises or performance degradation for modern targets on their behalf.

## Decisions
| # | Decision | Rationale |
|---|---|---|
| D1 | Order: Log Storage first, then Object Storage | Purely additive and low risk; nothing existing has to migrate yet. |
| D2 | Object Storage does not depend on Log Storage | Keeps the two designs separate and simpler. |
| D3 | Both live in FeatureLoom.Core, in new namespaces (`FeatureLoom.LogStorage`; name for the object storage open) | No external dependencies needed. Package policy: Core (planned rename to `FeatureLoom`) stays dependency-free and hosts everything that needs none; optional `FeatureLoom.XXX` packages exist mainly for parts with additional dependencies. |
| D4 | Shared low-level primitives are general helpers in the fitting FeatureLoom namespace, not a separate `FeatureLoom.Storage.Primitives`. So far in `FeatureLoom.Helpers`: `AtomicFile` (atomic write/replace), `Crc32C`. Segment file IO and flush policy stay in `FeatureLoom.LogStorage` until the object storage needs them | Avoids designing these twice; helpers are also usable outside the storages. |
| D5 | Log entry encoding uses a replaceable codec per payload type (`ILogEntryCodec<T>`): JSON (default), selected members in binary form (`SelectiveLogEntryCodec<T>`), or own delegates, e.g. for text or raw bytes | The user wants to log objects, text or bytes through a swappable writer/reader. |
| D6 | First-version index keys: write timestamp, flag bits, custom fields (`Raw`, `Hash`, `Handle`, `Ascending`/`Descending`) defined per log schema | Replaces dynamic tags and user keys; see [log-storage.md](log-storage.md). |
| D7 | Durability: batched flush with a configurable policy (max entries / max delay / explicit FlushAsync) | Balances throughput and safety. |
| D8 | Use `.ConfiguredAwait()`; no new external dependencies; `#if NETSTANDARD2_0` only where needed | Follows the repo rules. |
| D9 | Segment lifecycle policy: rotation (max age, soft max size), optional compression (after a configurable age), retention (max age, max total size, max segment count, min free disk space) by deleting or archiving | User requirement; all limits configurable and optional. |
| D10 | Query API offers both: a batch API (`Task<LogBatch<T>> ReadBatchAsync(query, continuation)`) on all targets, plus `IAsyncEnumerable<LogEntry<T>>` where available (netstandard2.1, net8+), conditionally compiled; both use the same scan | One core implementation; no extra package for net48/netstandard2.0. |
| D11 | Performance and allocations are primary design goals: zero-allocation steady-state hot paths, pooled buffers, batched IO, benchmarks with `MemoryDiagnoser` as acceptance criterion | Storage is infrastructure on hot paths; waste multiplies. |
| D12 | Setup works with a path only; everything else is optional and configured by actions. Options are copied on open, later changes need a dedicated method, and options that contradict the stored data are rejected | Short quick start, and it is clear what can be changed when. Also the model for the Object Storage API. |
| D13 | Payloads are stored as their actual type; reading as a base class, an interface or `object` returns all assignable types | Mixed collections keep their types without extra code. |

## Phases
Status: ✅ done, ⬜ open.
1. ✅ [Log Storage](log-storage.md): all required steps done, incl. compression, retention, archiving, key state, crash recovery and `MessageLog<T>` on top of it. Remaining optional items: see "Next" there. User guide: [README.md](../../FeatureLoom.Core/LogStorage/README.md), file formats: [FileFormats.md](../../FeatureLoom.Core/LogStorage/docs/FileFormats.md).
2. ⬜ Object Storage: **next step**, starting with its sub-plan.
3. ⬜ Migrate the users of the old storage:
   - Core: `Configuration` (base class of many settings, e.g. loggers and TCP endpoints), certificate lookup in `TcpServerEndpoint`, `StorageLogPositionStore` (LogStorage), `TestHelper`
   - Web: `StorageWebAccess`, `DefaultWebServer` (certificates), `IdentityAndAccessManagementHandler`, `Session`, `Identity`, `IdentityGroup`, `IdentityRole` (Security moved from Core to Web, see `core-improvement/05-security-decision.md`; likely replaced by the ASP.NET-based redesign instead of migrated)
   - Storage implementations that need a counterpart: `TextFileStorage`, `MemoryStorage`, `CertificateStorageReader`, `EnvironmentVariableStorage`
4. ⬜ Move the old `Storages` code to `FeatureLoom.Deprecated`.


## Open questions
- Object Storage: name and namespace (D3); scope and API are to be defined in its sub-plan.

# FeatureLoom.Core – Quality Overview (tests, docs, realization state)

Snapshot: 2026-12-29. Basis for closing coverage/doc gaps and the AI-instruction packaging decision.
Improvement plan based on this snapshot: [core-improvement/00-overview.md](core-improvement/00-overview.md).

## How the numbers were obtained
- **Coverage**: `dotnet test FeatureLoom.Tests -f net11.0 --collect "Code Coverage;Format=cobertura"` (Core built as net11.0). 3616 passed, 5 skipped, 0 failed. Lines deduplicated per file/line. Other TFMs (`#if NETSTANDARD2_0` paths) not measured.
- **XML docs**: heuristic script — share of `public`/`protected` declarations (no overrides) directly preceded by `///`. Includes public members of internal types, so it is a trend indicator, not exact.
- **Bug candidates**: static read-only review of the weakest namespaces; items marked ✔ were confirmed by reading the code, the rest are unconfirmed.

## Summary per namespace

| Namespace | Lines | Line % | Branch % | Tests | XML doc % | Manual | Realization state |
|---|---:|---:|---:|---:|---:|---|---|
| Collections | 2067 | 80.4 | 73.3 | 206 | 89 | – | Stable |
| DependencyInversion | 647 | 92.1 | 82.6 | 28 | 77 | – | Stable; deadlock/async-scope fixes done (plans `service-*`) |
| Extensions | 1830 | **35.0** | 33.1 | 76 | **14** | – | Legacy grab bag; low tests/docs; confirmed bugs |
| Helpers | 4273 | 78.2 | 68.3 | 316 | 88 | README (1058 lines) | Stable |
| LogStorage | 9566 | **96.1** | 85.9 | 471 | 72 | README + FileFormats | New; phase 1 complete, file format not yet released; optional items open (`storage-revamp/log-storage.md` "Next") |
| Logging | 753 | 51.1 | 34.9 | 1 | **0** | – | Legacy; depends on old `Storages.Configuration` (migration planned) |
| MessageFlow\Common | 839 | 72.7 | 60.9 | 43 | 91 | README (709 lines) | Stable |
| MessageFlow\Connectors | 1216 | 59.9 | 55.5 | 88 | 90 | (shared) | Stable |
| MessageFlow\Endpoints | 1915 | 67.0 | 58.3 | 132 | 94 | (shared) | Stable; `ValueWrappingQueueReceiver` untested |
| RPC | 632 | 57.1 | 60.8 | (via MessageFlow) | **2** | – | Legacy/prototype |
| Scheduling | 245 | 73.1 | 76.7 | 3 | 15 | – | Small, usable |
| Security | 598 | **0.0** | 0.0 | 0 | **0** | – | Legacy; uses old storage → migration to Object Storage planned; ECDSA cert creation `NotImplementedException` |
| Serialization | 15246 | 77.8 | 71.2 | 1185 | 31 | docs/ (13 pages) | Active: custom type handler **reader side not started**; doc open points (`serialization-docs.md`); `XmlHelper`, Base64 streams untested |
| Statemachines | 133 | **0.0** | 0.0 | 0 | 28 | – | Prototype |
| Storages | 1543 | **22.9** | 16.5 | few | **0** | – | **To be replaced** by Object Storage (next step), then moved to `FeatureLoom.Deprecated`; `EnvironmentVariableStorage` write side `NotImplementedException` |
| Synchronization | 3267 | 70.0 | 62.2 | 203 | 74 | – | Mature; open points in `synchronization-review-open-points.md`; `LockOrderDeadlockResolver` 0 % |
| TCP | 617 | 64.3 | 56.4 | (indirect) | **2** | – | Legacy; uses old storage for certificates; confirmed bugs |
| Time | 387 | 55.0 | 56.4 | 3 | **2** | – | Usable; confirmed bugs |
| **Total** | **45774** | **74.5** | | 3621 | | | |

## Coverage blockers (files ≥ 20 lines with < 30 % line coverage)
- **Extensions**: `StringExtensions` (21 % of 616), `OtherExtensions` (19 % of 376), `ByteArrayExtensions` (18 % of 250), `TupleExtensions` (6 % of 144), `FileSystemInfoExtensions` (10 %), `ObjectHandle` (14 %), `StreamExtensions`, `DictionaryExtensions`, `EnumExtensions`, `CloningExtensions`, `DelegateExtensions` (0 %), `NumberConversionExtensions` (0 %).
- **Serialization**: `XmlHelper` (0 % of 566), `Base64DecodingStream` (0 % of 251), `Base64EncodingStream` (0 % of 195).
- **Storages**: `TextFileStorage` (15 % of 1135), Uri decorators (0 %, 318 lines), `StorageExtensions` (9 %), `CertificateStorageReader` (13 %).
- **Security**: everything 0 % (`Identity`, `IdentityGroup`, `Session`, `ItemAccessHelper`, `UserNamePasswordPBKDF2Handler`, `CertificateBuilder`, …).
- **Statemachines**: everything 0 %.
- **Synchronization**: `LockOrderDeadlockResolver` (0 % of 220), `AwaitConfig` (27 %).
- **Logging**: `Log` (4 %), `InMemoryLogger` (0 %), `LogService` (23 %), `OptLog` (30 %).
- **Other**: `ValueWrappingQueueReceiver` (0 % of 120), `IMessageWrapper` (0 %), `SchedulingExtensions` (21 %), `TimeSpanExtensions` (15 %), `DateTimeExtensions` (18 %), `TestHelper` (29 %), TCP `ClientSslStreamUpgrader`/`ConnectionRoutingWrapper` (0 %).

Largest absolute gains (uncovered lines): Serialization 3387, Extensions 1189, Storages 1190, Helpers 932, Synchronization 980, MessageFlow 1348 (all three), Security 598.
Reaching 85 % total needs 38 908 covered lines (+4 823). Not worth chasing in `Storages`/`Security`/`TCP` before the Object Storage migration decides their fate.

## Bug candidates
Confirmed (✔) by reading the code:
1. ✔ `Extensions\CollectionExtensions.cs:161` `CopyToArray` checks `count > Length + targetOffset` instead of `Length - targetOffset` → `IndexOutOfRangeException` instead of `ArgumentOutOfRangeException`.
2. ✔ `Extensions\CollectionExtensions.cs:193` `RemoveIndexFromCopy` second copy uses length `Length - index` (should be `Length - index - 1`) and destination index `0` (should be `index`) → throws for any non-last index, wrong content otherwise. Test gap: never called by tests.
3. ✔ `TCP\VariantStreamReader.cs:134-146` `EnsureNextChunkInMemoryStream` loops forever when `ReadAsync` returns 0 (peer closed mid-frame).
4. ✔ `TCP\VariantStreamReader.cs:61-66` unknown message type: bytes copied before `EnsureNextChunkInMemoryStream(messageLength)` → reads incomplete/invalid buffer for fragmented frames.
5. ✔ `TCP\TcpClientEndpoint.cs:79` `Stop()` calls `connection.Close()` without null check → NRE on `Dispose()` before a connection existed.
6. ✔ `Storages\CertificateStorageReader.cs:75-79` `TryReadAsync` always returns `true`.
7. ✔ `Storages\TextFileStorage.cs:323,333` root check via `StartsWith(rootDir.FullName)` without trailing separator → sibling dir `C:\database` passes for root `C:\data` (path-escape protection bypass).
8. ✔ `Time\DateTimeExtensions.cs:11-20` Unix conversions ignore `DateTimeKind` (local times give offset results); `ToUnixTimeInSeconds` ignores `clampZero`.

Unconfirmed (from review, verify before fixing):
- `TCP\TcpConnection.cs` receive loop retries while `client.Connected` is stale (possible busy loop); `stream` may be null after failed TLS upgrade but `Dispose` calls `stream.Dispose()`.
- `Logging\FileLogger.cs` unobserved `Task.Run(Run)` faults on `Stop()`; repeated `Start()` creates parallel writer loops.
- `Time\TimeFrame.cs` negative/overflowing durations not clamped (`new TimeFrame(TimeSpan.MinValue)` throws).
- `Extensions\NumberConversionExtensions.cs:22-32` big-endian branch uses `i <= len`.
- `Security\UserNamePasswordPBKDF2Handler.cs:69` hash compare is not constant time.
- `Storages\MemoryStorage.cs:205-216` invalid UTF-8 accepted as successful string read.
- `Storages\FileSystemObserver.cs:104-109` `dirWatcher`/`forwarder` not disposed.
- Serialization: `JsonDeserializer.TypeReaderCreation.cs:579` `NotImplementedException` for interfaces without known implementation; `ReaderStrategies.cs:138,177` TODO "too late, elements may already reference the item" (reference handling edge case); `Base64DecodingStream.cs:198` `NotImplementedException`.

## Documentation state
- **Manuals exist**: Helpers, MessageFlow, LogStorage (+ FileFormats), Serialization (JSON docs set). Root `README.md` is only 35 lines.
- **No manual**: Collections, DependencyInversion, Extensions, Logging, RPC, Scheduling, Security, Statemachines, Storages, Synchronization, TCP, Time. Priority: Synchronization, DependencyInversion (Service<T>), Collections, Logging — stable and widely used. Skip Storages/Security until migrated.
- **XML docs**: good (≥ 74 %) in Collections, DependencyInversion, Helpers, MessageFlow, Synchronization, LogStorage; poor in Extensions, Logging, RPC, Scheduling, Security, Statemachines, Storages, TCP, Time. Serialization 31 % (mostly public members of builder/settings APIs).
- `CS1591` is suppressed in the csproj, so missing docs are invisible in builds. Option: enable it per namespace once a namespace reaches 100 %.
- **Packaging**: no `PackageReadmeFile`, manuals are not packed → NuGet users see none of them. Only the generated XML doc file ships.
- Stale reference: `custom-typehandler-api-redesign.md` points to `Serialization/CUSTOM_TYPE_WRITERS.md`, which no longer exists.

## AI instructions for NuGet consumers (options)
Facts: no agent auto-loads files from the NuGet package cache. What agents see automatically from a package is the **XML doc file** (IntelliSense/symbol tools) — so XML doc completeness is the most effective AI documentation for consumers.

| Option | Reach | Effort | Notes |
|---|---|---|---|
| A. Complete XML docs (+ `<example>`) | Every consumer/agent automatically | Medium | Highest value; prerequisite for everything else |
| B. Pack manuals + AI skill files into the nupkg (`docs/`, `ai/`) + `PackageReadmeFile` | Visible on nuget.org; files in package cache | Low | Not auto-discovered by agents |
| C. Opt-in MSBuild target in `buildTransitive/FeatureLoom.Core.targets` that copies skill files into the consumer repo (e.g. `.github/skills/featureloom-<area>/SKILL.md`) when `FeatureLoomInstallAiSkills=true` | Auto-loaded by Copilot/agents in the consumer repo | Medium | Never overwrite silently; versioned header so updates are detectable |
| D. Publish the same files on GitHub + `llms.txt` index | Web-enabled agents | Low | Single source with B/C |
| E. Separate `FeatureLoom.Mcp` package (dotnet tool, MCP server) serving docs/skills by topic | Any MCP-capable agent, version-matched to the installed package | High | Needs MCP SDK dependency → separate package per package policy |

Recommendation: A + B + C + D from one source folder (e.g. `docs/ai/<area>/SKILL.md`, Agent-Skills format: frontmatter `name` + `description`, short rules + minimal examples, links to the full manual). E later, if demand exists.
Note: the repo's own `.github/skills/*.md` are contributor rules (flat files with `applyTo`), not consumer skills; keep both sets separate. Verify the host actually loads flat `.github/skills/*.md` with `applyTo` (Copilot's documented location for path-scoped rules is `.github/instructions/*.instructions.md`).

## Suggested order
1. Fix confirmed bugs 1–8 with regression tests (Extensions, Time first; TCP/Storages only if they stay in Core until migration).
2. Tests + XML docs for Extensions, Time, Logging, Scheduling, Synchronization (`LockOrderDeadlockResolver`), Serialization (`XmlHelper`, Base64 streams), MessageFlow (`ValueWrappingQueueReceiver`).
3. Manuals: Synchronization, DependencyInversion, Collections, Logging; expand root README.
4. Packaging: `PackageReadmeFile`, pack docs, AI skill set (options A–D).
5. Decide fate of Statemachines, RPC, TCP, Security, Storages together with the Object Storage plan (test only what survives).

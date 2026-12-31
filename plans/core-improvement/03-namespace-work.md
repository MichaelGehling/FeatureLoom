# 03 – Namespace Work (tests, XML comments, manuals)

Sub-plan of [00-overview.md](00-overview.md), phase 3. Definition of done: see overview.
Per namespace: scan (from [01-bugs.md](01-bugs.md) D) → tests → XML comments → manual → enable CS1591 → status ✅.
Coverage numbers: baseline net11.0 run, see [../core-quality-overview.md](../core-quality-overview.md).

## Wave A – small namespaces with known bugs
### Extensions (35 % lines, 14 % XML) ✅
- Done: bugs E26–E45 fixed with regression tests (open decisions C14–C23); full XML docs, CS1591 enabled; tests for every public member (22 test files + 12 `ExtensionsGuideTests`); manual `FeatureLoom.Core/Extensions/README.md`.
- Tests: `StringExtensions` (616 lines, 21 %), `OtherExtensions` (376, 19 %), `ByteArrayExtensions` (250, 18 %), `TupleExtensions`, `FileSystemInfoExtensions`, `ObjectHandle`/`MetaData`, `StreamExtensions`, `DictionaryExtensions`, `EnumExtensions`, `CloningExtensions`, `DelegateExtensions`, `NumberConversionExtensions`, `CollectionExtensions` (array copy helpers), `WildcardMatchExtension`, `ReflectionExtensions`, `StringBuilder*InterpolationHandler`.
- Cleanup check: extensions that duplicate BCL APIs on modern targets or belong elsewhere. Decide per item; list moves here before doing them. Proposals (not done, need a decision):
  - `MetaData`, `MetaDataExtensions`, `ObjectHandle` → `FeatureLoom.Helpers` (a feature, not extensions; together with the C21 lifetime redesign).
  - `ReflectionExtensions` → own file; `TryConvertTo` → a conversion helper; `WaitForExited`, `AwaitCancellation` → `Synchronization`.
  - Remove `DelegateExtensions.WrapInTryCatchIfAsync` (broken, no callers; C22).
  - BCL duplicates on modern TFMs: `TypeExtensions.IsAssignableTo` (.NET 5+), `IsAsciiDigit` (.NET 7+), `ArraySegment` helpers in `ByteArrayExtensions`, ns2.0 polyfills; shadowing `string.StartsWith(char)`/`Contains(char)` (C14).
  - Non-generic `Select/Skip/All/ToArray` shadow LINQ in the namespace; `CompareTo(bool)`/`EnumExtensions.CompareTo` misleading (C20).
  - API polish: inferable type parameters (`AllItemsToString`, `ForeachAsync`, `TryConvertAll`), generic `RefreshAnd<T>`, iterative `InnerOrSelf`, typo `enumarable`.
- `FileSystemInfoExtensions` TODOs: .NET has no truly async directory enumeration, thread-pool offloading stays. Optional: return the `Task.Run` task directly, add `EnumerationOptions` overloads on modern TFMs.
- Manual: `Extensions/README.md` grouped by target type (string, collections, byte arrays/streams, numbers, reflection/types, tasks/delegates, metadata).

### Time (55 %, 2 %) ✅
- Done: bugs E17–E21 fixed with regression tests, C13 (`CoarseNow` torn read) open; full XML docs, CS1591 enabled in `.editorconfig`; tests for all types (41 tests incl. `TimeGuideTests`); manual `FeatureLoom.Core/Time/README.md`.
- Tests: `TimeSpanExtensions` (15 %), `DateTimeExtensions` (18 %), `TimeFrame` edge cases (B6), `AppTime`/`AppTimeService` (coarse vs. precise time, wait helpers), `TimeKeeper`.
- Manual: AppTime concept (why not `DateTime.UtcNow`), TimeFrame, TimeKeeper, fluent time literals.

### Scheduling (73 %, 15 %) ✅
- Done: bugs E22–E25 fixed with tests; full XML docs, CS1591 enabled; tests for `SchedulingExtensions`, `ScheduleStatus`, failure isolation, interruption stress, weak references (17 tests incl. `SchedulingGuideTests`); manual `FeatureLoom.Core/Scheduling/README.md`.
- Tests: `SchedulingExtensions` (21 %), `SchedulerService` timing behavior, `ScheduleStatus`.
- Manual: scheduling model (shared thread, cycle times), recurring/one-shot, interaction with AppTime.

## Wave B – widely used infrastructure
### Synchronization (70 %, 74 %) ✅
- Done: bugs E46–E58 fixed with regression tests (open decisions C25–C29, C25 high: async reentrant `FeatureLock` self-deadlock); full XML docs, CS1591 enabled; tests for `LockOrderDeadlockResolver`, `AwaitConfig`, `MicroValueLock`, `WaitHandleCollection`, `SharedData`, `DistributedData`, `OnEvent` + 14 `SynchronizationGuideTests`; manual `FeatureLoom.Core/Synchronization/README.md`; watchdog test flake fixed. Remaining cosmetic item: null checks in the static `AsyncWaitHandle` helpers (OP-6).
- Tests: `LockOrderDeadlockResolver` (0 %), `AwaitConfig` (27 %), `MicroValueLock`, `FeatureLockSettings`, `SleepHandle`, `WaitHandleCollection`, `SynchronizationContextRestorer`, `ISharedData`/`DistributedDataUpdate`.
- Open points from `../synchronization-review-open-points.md`.
- Manual: choosing a lock (MicroLock / FeatureLock / MicroValueLock / BCL), async wait handles, `.ConfiguredAwait()`, sync-context pitfalls (blocking waits), shared data. Possibly `docs/` pages for FeatureLock (priority, reentrancy, read/write) and wait handles.

### DependencyInversion (92 %, 77 %) ✅
- Done: bugs E62–E67 fixed with regression tests (Factory overrides now per scope, auto-dispose once, `Set` before first access uses the `Init` factory); open decisions C32–C34; skipped tests replaced by parallel-safe versions; XML docs completed, CS1591 enabled; 8 `DependencyInversionGuideTests`; manual `FeatureLoom.Core/DependencyInversion/README.md`.
- Tests: `IServiceInstanceContainer`/`IServiceInstanceCreator` paths, skipped tests (`ServicesWithDefaultConstructorDontNeedInit`, `ServiceInstance_IsAutomaticallyDisposed_WhenUnreferenced`): fix or document why skipped.
- Manual: `Service<T>` model, local scopes and async identity, registration, disposal, performance expectations.

### Collections (80 %, 89 %) ✅
- Done: bugs E68–E77 fixed with regression tests (open decisions C35–C37); full XML docs, CS1591 enabled; coverage 78.0 % → 98.7 % (remaining: race path in `CircularLogBuffer.GetAllAvailable`, unreachable `PriorityQueue` branch, `StringInternCache` second-slot span path, a few non-generic enumerator lines); 9 `CollectionsGuideTests`; manual `FeatureLoom.Core/Collections/README.md`.
- Tests: `BulkResult*`, `CacheItemInfo`, log buffer interfaces, `SplitEnumerator`, branch gaps.
- Manual: catalog (ring buffers, caches, priority queue, `TextSegment`, `StringInternCache`, …) with when-to-use.

### Logging (51 %, 0 %) ✅
- Done: bugs E78–E92 fixed with regression tests (C38–C42 resolved as E88–E92; C43 moved to Helpers → E93); full XML docs, CS1591 enabled; coverage 51 % → 97 % (remaining: error catch paths of the `FileLogger` loop); tests for all types incl. 6 `LoggingGuideTests`; manual `FeatureLoom.Core/Logging/README.md`; `ConsoleRedirectionCollection` serializes tests that redirect `Console`.
- Tests: `Log`, `OptLog`, `LogService`, `InMemoryLogger`, `ConsoleLogger`, `FileLogger` (B4, B5), filters.
- Note: logger settings derive from the old `Storages.Configuration`; keep as is (D3), mention in the manual; migration comes with the Object Storage.
- Manual: `Log` vs. `OptLog` (zero-cost disabled logging), loggers, MessageFlow integration, filters.

## Wave C – large documented namespaces, gap filling
### Helpers (78 %, 88 %) ✅
- Done: bugs E93–E115 and E119 fixed with regression tests (incl. C43 → E93: test contexts dispose their file logger); open decisions C44–C46; full XML docs, CS1591 enabled; coverage 78 % → 95.9 % (remaining: rare `DeepCloner` paths, `AtomicFile`/`DiskSpace` I/O error paths); 44 `HelpersGuideTests` mirror the manual snippets; manual corrected where snippets were wrong.
- Statemachine joined in phase 4 ([04-restructuring.md](04-restructuring.md)): E169–E177.
- Later (optional): split the manual (1058 lines) into `docs/` pages (pooling, lazy values, deep clone/compare, files, undo/redo).

### MessageFlow (60–73 %, 90 %+) ✅
- Done: bug scan (Common, Connectors, Endpoints); E116–E118 fixed with regression tests; open C49–C51, C53; full XML docs, CS1591 enabled (class summaries of `QueueReceiver`/`PriorityQueueReceiver` corrected: default drops the newest / evicts the lowest priority); coverage 68 % → 96.7 % with MessageFlow tests only (99 % incl. LogStorage tests; remaining: rare concurrent paths, `CurrentContextForwarder` cancel catch); 25 `MessageFlowGuideTests` mirror the manual snippets; manual snippets fixed (`var source` instead of `IMessageSource`, `FilterMessage` else routing, auto-activation start state, delay ordering); empty `MessageFlowExtensions_Requester_Tests.cs` removed.
- 3 skipped timing tests stay skipped with accurate reasons (±10 ms tolerances, even consumer split); deterministic full-queue tests cover the behavior.
- TCP/RPC joined in phase 4 ([04-restructuring.md](04-restructuring.md)).
- Manual aligned; `docs/` pages for request/response + RPC and for TCP exist (phase 4).

### Serialization (78 %, 31 %) ✅
- Done: E120–E133 fixed with regression tests; XML docs complete (CS1591 enabled for the folder, 0 warnings); `PreparationApi.ConvertFieldNameToByteSegment` added (escaped field names for custom readers); mid-value buffer compaction removed again (E127, hot path unchanged).
- Coverage (Serialization tests only; baseline 71.7 %, 10951/15271 lines): now 95.9 % merged net11+net48 (net11 95.2 %, net48 95.4 %). Merged writer tests (`JsonSerializerCoverage{Collection,Dictionary,PrimitiveMatrix}Tests`), reader tests (`JsonDeserializerCoverage{Number,Parsing}Tests`) and docs snippet tests for pages 01–09 and the migration pages/feature matrix (`SerializationDocs0*Tests`, `SerializationDocsMigrationTests`; pages 04–07 corrected: culture-invariant `Money` writer, qualified custom-writer types, `AddDynamicFields` reader contract, `int` in `object` gets an envelope under `AddDeviatingTypeInfo`, alias sets are registered by default, custom names skip the whitelist, forbidden + custom name throws, page 07: abbreviated output marked, dictionary meta fields; pages 01/09: untyped arrays become typed arrays (common type), not `List<object>`; page 08: source gen 2–6 %; migration pages: `NoRefCheck` fails at `maxDepth`, recursive naming rule instead of "no naming policy", case-insensitive matching and null skipping definitely not available; feature matrix: async/resync rows updated, broken references note and Ecosystem bullet completed). Gap tests: `JsonDeserializerCoverageGapTests` (readonly/struct/property members, nullable segments, enum/dictionary error paths, mapping options, empty `JsonFragment`, populate overloads, escapes and buffer growth on chunked streams, truncated streams), `JsonSerializerCoverageGapTests` (raw/emoji fragments, lone surrogates, all `ValueWriteApi`/`RawWriteApi` methods, dynamic field and key writers with JSONPath refs), `JsonDeserializerMutableCollectionTests` (E165–E167). Dead code removed: `NoCheck_ElementReader`, `CreateGenericMutableCollectionTypeReaderViaStrategy`, `JsonUTF8StreamWriter.WriteTypeInfo(string)`, `TrySkipRemainingFieldsOfObject`, `BytesToInteger`, private `DecodeUtf8Bytes(ArraySegment<byte>)`. Accepted as uncovered: the 69 `else writer.WriteNullValue()` branches in `JsonSerializer.PrimitiveWriters.cs` (defensive, only reachable via `WriteItem_NoCheck` with a null value), stream/EOF edge branches. Open: remaining small writer/reader gaps, non-JSON parts.
- No open bugs (C72 fixed → E168, C73 decided: keep rejecting) (found by coverage tests; failing ones are skipped with reason `Open bug Cxx`). C54 fixed → E136–E138; C59–C63, C65, C66, C69 fixed → E139–E146; C55, C64, C56, C68 fixed → E147–E150; review finding → E151; C67 fixed → E152; C58 fixed → E153; E154 (`ArrayList`); C57 fixed → E155; C70 fixed → E156; C71 fixed → E157; docs 05/06 tests → E158 (proposed-type cache name view), E159 (`SetProposedTypeHandling(false)` lost through a single mapping); docs 07 tests → E160/E161 (leading `$type`/`$id` of dictionaries read as entries); migration docs tests → E162 (raw value/number end decided by buffer position), E163 (quoted number closing quote left unconsumed by ExtensionApi number reads); review finding → E164 (proposed-type cache kept a `null` reader decided for the first read's expected type); coverage gap tests → E165 (mutability probe instantiated abstract collections with refs on), E166 (generic collections without `IEnumerable<T>` ctor, e.g. `List<T>` subclasses, unreadable), E167 (`new()` constraint blocked abstract/non-public-ctor/configured-ctor dictionaries); C72 → E168 (serializer `ConfigureElement<V>` for pair arrays).
- `XmlHelper`: status Stable (used in production, extended on demand; decision 2026-12-30). Optional low-hanging fruit for later, no priority: error details for `Try*` methods (e.g. `out Exception`/log on failure), `TryDeserializeXml` overloads for `byte[]`/`TextReader`, async stream variants.
- Tests: `XmlHelper` (covered by `XmlHelperTests` since E132), `Base64EncodingStream`/`Base64DecodingStream` (covered since phase 1: `Base64StreamTests`), `JsonHelper` and attributes (`JsonIgnore`, `JsonInclude`, `JsonTypeConfiguration`) covered (checked). `EncoderRegistry`/`IEncoder` removed (C12).
- XML: public builder/settings APIs of JSON (writer side complete per `custom-typehandler-api-redesign.md`; reader side not started → document the current reader API only where it stays).
- Manual: entry `Serialization/README.md` exists (phase 2); finish open points of `../serialization-docs.md`.

## Wave D
### LogStorage (96 %, 72 %) ✅
- Done: XML comments for the remaining 20 public members (`LogEntryId` equality/comparison members and operators, constructors and `ToString` of `LogEntryInfo`, `LogEntry<T>`, `LogBatch<T>`, `MultiLogBatch<T>`, `LogFieldCount`, `LogTimeCount`, `LogFieldDefinition.ToString`); incomplete `param` tags completed (15 CS1573 warnings in internal members); CS1591 enabled, 0 warnings on all Core TFMs; tests for the documented `ToString` formats and the `LogEntryId` operators (`LogStorageScaffoldingTests`). Manual already complete (`FileFormats.md` moved to `docs/` in phase 2). Also fixed: 4 crefs to span members missing in netstandard2.0 (`StringInternCache`, `JsonDeserializer.BufferSegment`), so the Core build has no XML doc warnings left.

## Not in phase 3
- TCP, RPC → [04-restructuring.md](04-restructuring.md).
- Security → [05-security-decision.md](05-security-decision.md).
- Storages → frozen (D3).

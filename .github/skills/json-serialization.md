---
applyTo: "**/Serialization/**"
---
# JSON Serializer / Deserializer

## Architecture
- `FeatureLoom.Core/Serialization/`, namespace `FeatureLoom.Serialization`.
- `JsonSerializer` and `JsonDeserializer` are `sealed partial` classes split by concern. Find the right partial before reading:
  - `JsonDeserializer.cs` — entry points, ctor, fields
  - `.Settings.cs` — global settings, `ConfigureType<T>` / `ConfigureMember<TMember>` per-member overrides / `ConfigureElement<TElement>` per-container-element overrides / `ConfigureKey<TKey>` dictionary key formatters and `SetDictionaryShape`
  - `.Parsing.cs` — primitives, numbers, strings
  - `.Buffer.cs` / `.BufferHandling.cs` — byte-level reads, recording, refill
  - `.ReaderStrategies.cs` — per-member reader structs (one variant per configuration combination)
  - `.CachedTypeReader.cs` / `.TypeReaderCreation.cs` — compiled per-type readers
  - `JsonSerializer.*.cs` mirrors this (`WriterStrategies`, `PrimitiveWriters`, `JsonUTF8StreamWriter`, handlers)
	- `JsonSerializer.CustomTypeWriter.cs` — custom writers: `ObjectWriterBuilder<T>` field declarations (`AddField`, `AddObject`, `AddArray`, `AddRawField`) plus `AddDynamicFields` / `AddDynamicObject` for names known only at write time, and `AddExistingFields` to emit the default configured members of `T` and extend them
	- `BaseTypeWriteSettings.ConfigureRecursively` applies restricted policy defaults to the configured type/member/element scope and its complete value subtree during writer preparation. Local type/member/element settings win per option; nested recursive settings layer onto inherited settings; dictionary keys are excluded.
- Manual UTF-8 parsing over pooled buffers. Readers/writers are compiled once per type and cached; per-member configuration is baked into strategy structs at that point, not checked per value.
- `Utf8StringCache` (`FeatureLoom.Core/Collections/`) dedupes recurring string values; usable globally or per member.
- Unknown `object` arrays can be converted to a common typed array. `SetCastObjectArrayToCommonTypeArray` overrides this behavior per type/member and through recursive settings; the decision is baked into the prepared `object` reader.
- `SetAllowUninitializedObjectCreation` can override constructor-free creation per type/member. It remains restricted to `PublicAndPrivateFields` and is intentionally not recursive because it changes object-construction safety across an entire subtree.

## Deserializer multi-option mappings
- `AddInstanceTypeMappingOption<TMap>()` keeps field-name inference. Its overload with `<TMap,TField>(fieldName, predicate, configure)` adds an option-local typed field checker: true selects immediately, false/unreadable excludes that option, and an absent field leaves it eligible for inference.
- Unresolved field checkers prevent inference from finishing early. Multiple checkers for one field run in registration order; the first true result wins. A false result remains excluded for duplicate occurrences.
- `AddInstanceTypeMappingValueOption<TValue,TMap>` inspects a complete JSON value. The predicate overload rewinds and invokes the mapped reader; the `TryMapValue<TValue,TMap>` overload returns a produced result directly.
- `AddDefaultStringValueMappings` is opt-in recognition for canonical `Guid`, offset-bearing `DateTimeOffset`, ISO-8601 `DateTime`, and constant-format `TimeSpan`. Explicit value mappings run before defaults; unrecognized values remain strings.
- A valid allowed `$type` is handled by the outer cached-reader path and takes precedence over mapping inference/checkers. Mapped readers still enforce forbidden-type and whitelist policies.

## Rules
- Work in UTF-8 bytes. Do not add `Encoding.GetString` on a hot path just to reuse a `string` API.
- Do not add per-value branches for something decidable at reader-creation time — add a strategy variant instead.
- Keep hot methods small. Move `throw` into separate `ThrowXxx()` methods so the caller stays inlinable.
- Fast path + slow fallback is the established pattern (e.g. `TryReadSimpleStringBytes` for escape-free strings). Keep the fast path allocation-free and let the fallback stay simple.
- Multi-target: .NET Framework 4.8 / netstandard2.0 / netstandard2.1 / .NET 8 / .NET 10 / .NET 11. `Span`-, `Utf8Parser`- or `Math`-based APIs may need `#if NET6_0_OR_GREATER` (or similar) with a working fallback.
- Standard conformance beats micro-optimization. If a fast path can produce a different value than the spec-correct path, it must be guarded and covered by a test.
- Try keep patterns consistent between serializer and deserializer. If a change is made to one, check the other for symmetry.

## Writer settings resolution
- A context-local override (member settings, `PrepareTypeWriter(configure)`, `AddField/AddArray(…, configure)`) is **merged onto** the type's general settings via `BaseTypeWriteSettings.MergeOnto`, not used as a replacement. Local value wins per field and per member name.
- Settings for a constructed generic type are merged onto its open generic definition once in `CompiledSettings`; exact settings win per option/member while unspecified generic and recursive settings remain active.
- Merged writers are **not** put into the shared per-type cache — they are only valid in the context the override came from.
- Termination for recursive types relies on the merge being one level deep (`isMerged` flag). Do not remove that guard without a replacement cycle check.
- Runtime polymorphy: a value whose runtime type deviates is written by the runtime type's writer. `GetTransferableSubset()` decides what follows it — policy fields and `memberSettingsDict` do, `customTypeName` and `customTypeWriterCreator` do not.
- `CachedTypeWriter.NoRefTypes` describes the **declared** type only. Use `NoRefTypesIncludingRuntimeTypes` when the declared type can deviate at runtime, otherwise ref-path bookkeeping can be skipped unsoundly.

## Type self-configuration
- A type can own its configuration through a static method marked `[JsonTypeConfiguration]` taking `JsonSerializer.TypeWriteSettings<T>` or `JsonDeserializer.TypeSettings<T>` (T = declaring type). Discovery/validation lives in `TypeSelfConfigurationHelper` (cached per type, `DeclaredOnly`, no inheritance).
- Only effective if `typeSelfConfigurationMode` is `Enabled`/`EnabledKeepRefTrackingOff`, or via `Settings.ApplyTypeSelfConfiguration<T>()`. Default `IgnoreButWarn` logs once per type; `Ignore` does no reflection.
- Resolution happens only in `CompiledSettings.TryGetTypeSettings` (both sides): settings entry (exact, then generic definition) is merged onto the type-own config with `ignoreMergedFlag: true`, cached per type. Keep all type-settings lookups going through it.
- Anything prepared upfront (custom type names, proposed types, predicate-selected custom writers, deserializer ref-resolution/string-cache flags) cannot see lazily discovered config. Deserializer `Enabled` therefore skips the ref-resolution ForceDisabled downgrade and always creates the string cache.

## Nesting depth guard
- Both sides have `maxDepth` (default 1000), rounded up to a multiple of 32 by `JsonDeserializer.RoundUpMaxDepth`. This lets one `(depth & 31) == k` test cover both the limit and the `RuntimeHelpers.EnsureSufficientExecutionStack` check in a non-inlined `CheckNesting`.
- Serializer: counted only in `JsonUTF8StreamWriter.OpenObject/OpenArray` (decremented in Close*), independent of indentation depth; reset in `ResetBuffer`. Check at `% 32 == 1`.
- Deserializer: counted around `CachedTypeReader.ReadValue_*` delegate calls and in `SkipObject/SkipArray`. Typed leaves count one level, so the check is at `% 32 == 2`. Primitive/string reader strategies bypass `CachedTypeReader` and are not counted.
- Dispatchers that already counted a level (untyped object/array, unknown dictionary/array) must call `ReadValue_NoCheckUncounted`, otherwise containers are counted twice.
- No `finally` decrement (hot path). `currentDepth` is reset in `ResetRefResolutionHelper`; any catch site that swallows an exception and continues parsing must save and restore `currentDepth`.
- `NoCheck` means "no type/ref check", not "non-recursive" — never drop counting there.
- Tests: `JsonMaxDepthTests`.

## Definition of done
Any parsing/formatting change needs a regression test in `FeatureLoom.Tests/Serialization/` (see the testing instructions), and a benchmark run if it was performance motivated.

# Log Storage – Payload types and schema evolution

Parent: [log-storage.md](../log-storage.md)

## Prepared payload types
- Payload types are prepared in a `LogPayloadTypeRegistry` (explicitly, or implicitly on first use, see below); with implicit types disabled, appending an unprepared type throws.
- A payload is stored as its actual type, so the items of an `object[]` keep their types, flags and fields. The declared type `T` is used if only `T` is registered explicitly, for null, and for types that can't be found by name (anonymous types, internal runtime types). Implicit registrations don't count, so the result doesn't depend on the order of appends. Other registered base types are not considered.
- `Register<T>(name = null, configure = null)` creates the definition, lets the action configure it and registers it (like `ConfigureType<T>` of the JSON settings); an instance created before can be registered too. `UseCodec(codec)` / `UseCodec(encode, decode)` / `UseSelectiveCodec(factory, declareMembers)` sets the codec.

- `LogPayloadType<T>(codec = null, name = null)` configures index metadata via Funcs or constants (default codec: `JsonLogEntryCodec<T>`, compact FeatureLoom JSON): `Timestamp(Func)` (optional, default = write time UTC), `Flag(name, predicate)` / `Flag(name)`, `Field(name, Func<T,ulong>)` / `Field(name, ulong)` for Raw/Ascending/Descending, `Field(name, Func<T,string>)` / `Field(name, string)` for Hash/Handle. Unconfigured fields are 0/null.
- Implicit types: with `allowImplicitTypes` (default true) the writer registers unknown types on first use with JSON codec, default name and no fields/flags. Set it to false to enforce explicit preparation. Registry lookups are lock-free (copy-on-write dictionaries).
- Type ids are not user-defined: the name (default = `TypeNameHelper` simplified type name; set explicitly to survive CLR renames) is mapped to an id via `LogPayloadTypeMap` (`types.map` in the log folder, CRC-protected, written atomically via temp+replace before the first entry with a new id). Ids are assigned sequentially and never reused.
- Registration validates names, field kinds and type id range against the schema, resolves names to index/mask arrays and freezes the definition (no lookups on append).
- Multiple types per log: the schema's `TypeIdSize` (0/1/2 B) stores the type id in each index record; the Full record header also stores it (u16) for index rebuild. Readers select the codec by type id; `QueryAsync<T>` returns the entries of all types assignable to `T`: registered types, and with implicit types also types of loaded assemblies found by their stored name. Unknown types are skipped.
- Setup: `LogStorageOptions.PayloadTypes` holds the registry (created on first access), `LogStorageOptions.Schema` is optional; `new LogWriter(path, options => …)`, `new LogWriter(options)` and `new LogReader(path)` need no registry. Schema of the writer: explicit schema, else the one of an existing log, else that of the registry (default: no flags/fields, 1-byte type id, so several types work without configuration). Different instances of an equal schema are accepted.
- The writer takes over the ids of `types.map` when it opens the log and renumbers types registered before, so loading the map first (`LogPayloadTypeMap.Load`) is not needed. Once a writer used them, the ids of a registry are fixed; a log with contradicting ids is rejected.
- `LogAppendInfo` removed; the writer owns a reusable `LogEntryMetadata` scratch object.

## Options of an existing or open log
- The writer copies `LogStorageOptions` including its policies (the payload type registry is shared). Later changes need a method of the writer: `ChangeRotation`, `ChangeFlush`, `ChangeRetention`, `ChangeMaintenance`. Each takes an action on a copy of the current policy, so values that aren't set stay as they are; it runs without a lock and is repeated if another change was faster. Fixed until reopening: directory, schema, key state, zone map block size, handling of monotonic fields.
- An explicitly set schema that differs from `schema.def` is rejected (`ArgumentException`, log unchanged). `UpdateExistingLog = true` allows the change, which starts a new segment. Without a set schema the log keeps its own.
- The same rule applies to the key of the key state; not set = kept, `LogKeyStatePolicy.Enabled = false` = remove. Adding a key state is no contradiction.
- An archive folder of another log is rejected on open and in `ChangeRetention`, not only by the first maintenance pass that moves a segment.
- `LogReader` has no options object; its settings are properties that apply immediately.

## Schema evolution
- Adding a field/flag to a payload type that already exists in the schema: no schema change. Older entries keep 0/null in that slot (no backfill); filters on it don't match them unless 0/null matches. The type id stays the same (bound to the name).
- Registering a type with fields/flags not in the current schema: behavior depends on `SchemaGrowth` (below). With growth enabled, the writer derives a new schema (existing fields/flags keep their order, kind and size; new ones are appended) and triggers a rollover; the new segment's `.idx` header carries the new schema.
- The schema changes only at rollover. Changing a field's kind or size, reordering, or removing a field/flag is likewise a new schema and only takes effect at rollover; it never rewrites existing segments.
- The current schema is persisted in the log folder as `schema.def` (`LogSchemaFile`: magic, version, log id, schema, CRC; atomic write like `types.map`) before the first entry of the new segment, so reopening the log continues with the evolved schema. Schema bytes are shared with the `.idx` header via `LogIndexSchemaCodec`; the `.idx` header also carries the log id.
- Readers use the schema of each segment. In queries across segments, a filter on a field that is missing in a segment excludes that segment (or optionally ignores the filter), the same rule as for logs with different schemas.
- Flag/type-id width growth (more flags than the current width, more types than `TypeIdSize` allows) is also a schema change and handled the same way.
- `SchemaGrowth` option (per log): `Disabled` (default; registration of a type whose fields/flags are not a subset of the schema throws, schema only changes by explicit reconfiguration at rollover), `Append` (dynamic growth as above; useful for prototyping and evolving applications without deleting old logs). Optional `ShrinkAtRollover` (with `Append`): at rollover rebuild the schema from currently registered types only, dropping unused fields/flags.
- Caveats:
  - Field identity is the name: renaming a field creates a new field; queries on the new name miss old segments unless an alias (old name -> new name) is configured.
  - Changing kind or size under the same name: readers always interpret values with the segment's own field definition; filters are evaluated per segment.
  - Old segments never contain values for added fields; they are only reachable via time, type and shared fields. Possible later extension: reindex job for old segments if the payload contains the value.
  - Type renames create a new type id; set explicit type names once leaving prototyping.
  - With `Append` and a fresh log, the initial layout depends on registration order; production setups should declare the schema upfront.
- Status: `schema.def`, per-segment schemas in readers (field/flag mapping by name) and a new segment on a schema change when opening the log (requires `UpdateExistingLog`) are implemented; `SchemaGrowth`, `ShrinkAtRollover` and field aliases are pending.

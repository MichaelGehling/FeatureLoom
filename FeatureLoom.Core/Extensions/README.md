# FeatureLoom.Extensions

Extension methods for strings, collections, byte arrays, streams, numbers, enums, types, tasks, files and network addresses, plus per-object metadata.

Status: **Stable**. A cleanup that moves some members to better-fitting namespaces is planned (see [plans/core-improvement/03-namespace-work.md](../../plans/core-improvement/03-namespace-work.md)).

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Strings and StringBuilder](#strings-and-stringbuilder)
- [Collections and Dictionaries](#collections-and-dictionaries)
- [Bytes and Streams](#bytes-and-streams)
- [Numbers, Enums and Tuples](#numbers-enums-and-tuples)
- [Types, Reflection and Cloning](#types-reflection-and-cloning)
- [Tasks and Delegates](#tasks-and-delegates)
- [MetaData and Object Handles](#metadata-and-object-handles)
- [File System and Network](#file-system-and-network)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Extensions/ExtensionsGuideTests.cs`.

## Quick Start

```csharp
using FeatureLoom.Extensions;

bool parsed = "x=12, y=34".TryExtract("x={x}, y={y}", out int x, out int y); // true, 12, 34
string path = "logs".AddToPath("2024", '/');                                // "logs/2024"
bool isReport = "report_2024.txt".MatchesWildcardPattern("report_*.txt");   // true
int[] values = new[] { 1, 2 }.AddToCopy(3);                                 // { 1, 2, 3 }
int percent = 150.Clamp(0, 100);                                            // 100
```

## Core Concepts

- **One namespace, many targets.** All extensions live in `FeatureLoom.Extensions`; one `using` makes them available. The classes are grouped by target type (`StringExtensions`, `CollectionExtensions`, …).
- **Ordinal and invariant by default.** String searches are ordinal, conversions use the invariant culture.
- **Allocation awareness.** Many members avoid intermediate strings or arrays (`TextSegment`-based wildcard matching, pooled `StringBuilder`s for interpolation, single enumeration of sequences). Where a method allocates a new array (`AddToCopy`, `RemoveFromCopy`), it does so on purpose for copy-on-write use.
- **Try-pattern.** Members that can fail for normal input (`TryExtract`, `TryFindFirst`, `TryConvertTo`, `TryCloneDeep`, `TryGetValueUsingReflection`) return `bool` and an `out` value instead of throwing.

## Benefits and Comparison

- **Part of one library**: the extensions are the shared base of all FeatureLoom namespaces, so one `using` gives the same helpers that the library itself uses.
- **Common tasks in one call** (pattern extraction, wildcard matching, copy-on-write arrays, byte pattern search, …) instead of project-local helper classes.
- **Same API on .NET Framework 4.8 and modern .NET**: polyfills fill the gaps of netstandard2.0.
- **Safe defaults**: ordinal string comparison and invariant culture avoid culture-dependent bugs.
- **Allocation-aware implementations** and the try-pattern for input that can fail.
- **Data for objects you don't own**: `MetaData` attaches values, handles, locks and destructors to any object.

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| BCL and LINQ | Basics on every target framework. | Several members here are missing on older frameworks or need more code; where the BCL of your target has an equivalent (e.g. `Math.Clamp`), both work. |
| `ConditionalWeakTable` | Attaching a value to an object. | `MetaData` builds on it and adds handles, per-object locks, update notifications and destructors. |
| MoreLINQ, CommunityToolkit, … | Large specialized catalogs. | Separate dependencies with their own focus; FeatureLoom's extensions are a broad base set in the same package as everything else. |

## Feature Catalog

| Class | Purpose | Section |
|---|---|---|
| `StringExtensions`, `StringBuilderExtensions` | extract, replace, insert, trim, paths, file names, text wrap, interned/pooled string building | [Strings](#strings-and-stringbuilder) |
| `WildcardMatchExtension` | `*`/`?` matching without allocations | [Strings](#strings-and-stringbuilder) |
| `CollectionExtensions`, `NullHandlingExtensions` | copy-on-write arrays, find/peek/pop, async foreach, null-to-empty | [Collections](#collections-and-dictionaries) |
| `DictionaryExtensions` | `GetOrAdd`, `GetOrCreate`, `TryUpdate` with one lookup on .NET 5+ | [Collections](#collections-and-dictionaries) |
| `ByteArrayExtensions`, `StreamExtensions` | combine, compare, pattern search, `ArraySegment` helpers, stream ↔ string/bytes | [Bytes and Streams](#bytes-and-streams) |
| `NumberConversionExtensions`, `ComparableExtensions`, `EnumExtensions`, `TupleExtensions` | byte conversion, truncation, clamping, fast enum names/flags, `(bool, T)` deconstruction | [Numbers](#numbers-enums-and-tuples) |
| `TypeExtensions`, `ReflectionExtensions`, `CloningExtensions` | type checks, generic interface inspection, member access by name, deep cloning | [Types](#types-reflection-and-cloning) |
| `OtherExtensions`, `DelegateExtensions` | `AwaitCancellation`, `TryConvertTo`, `WaitForExited`, misc helpers | [Tasks](#tasks-and-delegates) |
| `MetaData`, `MetaDataExtensions`, `ObjectHandle` | attach data, handles, locks and destructors to any object | [MetaData](#metadata-and-object-handles) |
| `FileSystemInfoExtensions`, `NetworkExtensions` | async directory listing, change detection, IP resolution | [File System](#file-system-and-network) |
| `NetStandardCompatibilityExtensions` | polyfills for APIs missing on netstandard2.0 | [Target Framework Notes](#target-framework-notes) |

## Strings and StringBuilder

```csharp
"<b>bold</b>".TryExtract("<b>", "</b>", out string inner);     // "bold"
string replaced = "a[b]c".ReplaceBetween("[", "]", "x");        // "a[x]c"
string inserted = "Hello World".InsertBefore("World", "dear "); // "Hello dear World"
string trimmed = "AbcAbcXyz".TrimStart("Abc");                  // "Xyz"
string fileName = "a/b".MakeValidFilename();                    // "a_b"
string last = "logs/2024/app.log".GetLastPathElement('/');      // "app.log"
```

- `TryExtract(pattern, out …)` parses up to eight values from a placeholder pattern (`"x={x}, y={y}"`). Two placeholders need static text between them. Parsed patterns are cached.
- `ReplaceBetween` / `ReplaceAllBetween` return the input unchanged if a marker is missing; `InsertBefore` / `InsertAfter` throw in that case.
- Path helpers (`AddToPath`, `GetLastPathElement`, `RemoveLastPathElement`) take the separator as a parameter (default `'\\'`) and do not touch the file system.

Wildcards: `*` matches any sequence, `?` one character; the whole text must match. There is no escaping.

```csharp
"app.log".MatchesWildcardPattern("*.log");                   // true
"v1.2".MatchesWildcardPattern("v?.?");                       // true
"APP.LOG".MatchesWildcardPattern("*.log", ignoreCase: true); // true
```

Interpolated strings with a thread-local pooled builder (C# 14 static extension members on `StringBuilder`):

```csharp
string message = StringBuilder.BuildString($"Hello {name}, you have {count} messages");
string status = StringBuilder.BuildCachedString($"state={count}"); // deduplicated via StringInternCache
```

`BuildCachedString` and `sb.BuildWithCache()` return a shared instance for repeated short content; use them for low-cardinality strings (states, keys). For unique strings use `BuildString`.

## Collections and Dictionaries

```csharp
string[] names = null;
foreach (var n in names.EmptyIfNull()) { }           // no NullReferenceException

int[] subscribers = new[] { 1, 2, 3 };
subscribers = subscribers.RemoveFromCopy(2);         // { 1, 3 }, the old array stays valid for readers

var items = new List<int> { 1, 5, 7 };
items.TryFindFirst(i => i > 4, out int firstLarge);  // true, 5
await items.ForeachAsync<int, List<int>>(async i => await ProcessAsync(i));
```

`AddToCopy` / `RemoveFromCopy` support lock-free readers: build a new array and publish it with one reference write.

```csharp
var lengths = new Dictionary<string, int>();
int length = lengths.GetOrCreate(word, w => w.Length, word); // the creator input avoids a capturing lambda
int same = lengths.GetOrAdd(word, 0);
```

`GetOrCreate` invokes the creator only for a missing key; if the creator throws, the dictionary stays unchanged.

## Bytes and Streams

```csharp
byte[] data = new byte[] { 1, 2, 3 }.Combine(new byte[] { 4, 5 }); // { 1, 2, 3, 4, 5 }
int pos = data.FindPatternPos(new byte[] { 3, 4 });                  // 2
var segment = new ArraySegment<byte>(data).Slice(1, 2);              // { 2, 3 }
string text = Encoding.UTF8.GetBytes("hello").GetString();           // UTF-8 by default

using Stream stream = "hello stream".ToStream();
string read = stream.ReadToString();

byte[] all = await source.ReadToByteArrayAsync(4096);                // reads to the end
```

`CompareTo` returns `true` if two byte arrays (or sections given by offsets and length) have equal content. `ReadToByteArrayAsync` throws for `bufferSize <= 0`.

## Numbers, Enums and Tuples

```csharp
byte[] bigEndian = 0x01020304.ToBytes(littleEndian: false); // { 1, 2, 3, 4 }
int truncated = 3.7.ToIntTruncated();                       // 3 (NaN → 0)
string name = DayOfWeek.Monday.ToName();                    // cached, no allocation
DayOfWeek day = "Friday".ToEnum<DayOfWeek>();
bool hidden = (FileAttributes.ReadOnly | FileAttributes.Hidden).IsFlagSet(FileAttributes.Hidden);
var readWrite = FileAccess.Read.WithFlags(FileAccess.Write);  // FileAccess.ReadWrite, no boxing
bool canWrite = readWrite.HasAllFlags(FileAccess.Write);      // like Enum.HasFlag

static (bool, int) TryParse(string s) => (int.TryParse(s, out int v), v);
if (TryParse("42").TryOut(out int value)) { }               // value = 42
```

`Clamp`, `ClampLow` and `ClampHigh` work for every `IComparable<T>`. Enum helpers (`ToName`, `ToUtf8Name`, `ToInt`, `ToLong`, `ToUlong`, `IsFlagSet`, `HasAllFlags`, `WithFlags`, `WithoutFlags`, comparisons) use a per-enum cache or plain integer operations instead of boxing (see `EnumHelper` in [FeatureLoom.Helpers](../Helpers/README.md)).

## Types, Reflection and Cloning

```csharp
typeof(int?).IsNullable();                                       // true
typeof(List<int>).ImplementsGenericInterface(typeof(IEnumerable<>)); // true

original.TryCloneDeep(out Settings copy);                        // deep copy via DeepCloner
original.TryGetValueUsingReflection("secret", out int secret);   // private members too
copy.TrySetValueUsingReflection("secret", 8);
```

- `GetSimplifiedTypeName`, `IsNumericType`, `IsIntegerType` and the generic-interface helpers are used by the serializers.
- Reflection access searches base types and non-public members; properties win over fields of the same name. Values are converted via `TryConvertTo` if the types differ.
- `InvokeGenericMethod` calls a generic method by name with runtime type arguments; the argument count must match the parameter count.

## Tasks and Delegates

```csharp
Task stopped = cancellationToken.AwaitCancellation(); // completes when the token is cancelled
await stopped;
```

`AwaitCancellation` continuations run asynchronously, never inside `Cancel()`. `featureLock.WaitForExited()` (waits until a `FeatureLock` is released) and `TryConvertTo` are in `OtherExtensions`.

## MetaData and Object Handles

`MetaData` attaches key/value data to any reference object without changing its type. The object is held weakly; the data lives as long as the object.

```csharp
var connection = new Connection();
connection.SetMetaData("owner", "alice");
connection.TryGetMetaData("owner", out string owner);  // "alice"

ObjectHandle handle = connection.GetHandle();          // stable id, does not keep the object alive
handle.TryGetObject(out Connection sameConnection);
handle.TryGetMetaData("owner", out string ownerViaHandle);
```

- `obj.GetLock()` returns a `FeatureLock` bound to the object.
- `obj.AttachDestructor(o => …)` runs code when the object is finalized. It runs on the finalizer thread, adds GC cost and has no guaranteed timing.
- `ObjectHandle` is a `long` id; it can be stored, compared and sent in messages instead of the object.

## File System and Network

```csharp
FileInfo[] logs = await new DirectoryInfo(dir).GetFilesAsync("*.log", SearchOption.AllDirectories);

FileInfoStatus status = fileInfo.GetFileInfoStatus();
// ... later
bool changed = fileInfo.ChangedSince(status);          // length, creation or write time differs

IPAddress ip = await "127.0.0.1".ResolveToIpAddressAsync(); // IP literals are returned directly, names via DNS
```

`GetFilesAsync` / `GetDirectoriesAsync` run the synchronous enumeration on the thread pool; .NET has no truly asynchronous directory enumeration.

## Thread Safety and Allocations

- Most members are stateless and thread-safe as far as their arguments are. Members that modify their argument (`List`, `Dictionary`, `StringBuilder`) need external synchronization.
- `MetaData`, `ObjectHandle`, the `TryExtract` pattern cache, the enum name cache and the pooled interpolation builders are thread-safe.
- Pooled builders are thread-local; a nested `BuildString` call on the same thread uses a fresh builder.
- Copy-on-write helpers (`AddToCopy`, `RemoveFromCopy`) allocate a new array per call by design.

## Target Framework Notes

- `StringBuilderExtensions.TryAsSpan` is only available on .NET 5+.
- `DictionaryExtensions` use `CollectionsMarshal` (one lookup) on .NET 5+ and two lookups elsewhere.
- `NetStandardCompatibilityExtensions` (`Split(char)`, `TryAdd`, `TryDequeue`) and the `ArraySegment` helpers (`Slice`, `CopyTo`, `ToArray`, …) are polyfills; on newer frameworks the BCL members are used.
- `BuildString` / `sb.Append($"…")` mainly help on .NET Framework / netstandard, where `$"…"` compiles to `string.Format`. On .NET 6+ the compiler handlers already avoid boxing.
- On newer frameworks some BCL instance methods win over extensions with the same name (e.g. `string.StartsWith(char)`, `string.Contains(char)`); see C14 in [01-bugs.md](../../plans/core-improvement/01-bugs.md).

## Pitfalls and Limits

- String searches are ordinal; use the `ignoreCase` / `StringComparison` overloads where available.
- Missing markers: `ReplaceBetween` returns the input, `InsertBefore` / `InsertAfter` throw.
- `TextWrap` treats existing line breaks like spaces.
- `MakeValidFilename` / `MakeValidFilePath` use the platform's invalid characters, so results differ between Windows and Linux.
- `EmptyOrNull(IEnumerable)` starts enumerating; do not use it on one-shot sequences.
- `ForeachAsync`, `AllItemsToString` and `TryConvertAll` need explicit type arguments.
- `IsNumericType` and related checks count enums as numbers.
- Reflection access throws `AmbiguousMatchException` for members hidden with `new`.
- `AttachDestructor`: an exception in the destructor terminates the process; `MetaData.Unregister` can trigger destructors early (C21).
- `ResolveToIpAddressAsync` returns the first DNS address; IPv4/IPv6 order depends on the OS.
- Open design questions are tracked as C14–C23 in [01-bugs.md](../../plans/core-improvement/01-bugs.md).

## Related Namespaces

- [FeatureLoom.Helpers](../Helpers/README.md): `DeepCloner`, `EnumHelper`, `TypeNameHelper` behind several extensions.
- `FeatureLoom.Collections`: `TextSegment`, `StringInternCache` used by the string extensions.
- [FeatureLoom.Time](../Time/README.md): `TimeSpan` and `DateTime` extensions (`42.Seconds()`).
- [FeatureLoom.Scheduling](../Scheduling/README.md): `InvokeDelayed` and recurring execution of delegates.
- `FeatureLoom.Synchronization`: `FeatureLock` returned by `GetLock()`.

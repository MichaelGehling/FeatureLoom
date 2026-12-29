# FeatureLoom.Collections

Specialized collections and buffers: allocation-free text and byte segments, lazily created collections, bounded string caches, an in-memory cache, a circular log buffer, a priority queue and bulk results.

Status: **Stable**.

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Text and Byte Segments](#text-and-byte-segments)
- [Lazy Collections](#lazy-collections)
- [String Caches](#string-caches)
- [In-Memory Cache](#in-memory-cache)
- [Circular Log Buffer](#circular-log-buffer)
- [Priority Queue](#priority-queue)
- [Bulk Results](#bulk-results)
- [Other Helpers](#other-helpers)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Collections/CollectionsGuideTests.cs`.

## Quick Start

```csharp
TextSegment line = "name=Alice; age=42";
foreach (TextSegment part in line.Split(';'))      // no allocation per part
{
	TextSegment trimmed = part.Trim();
	Console.WriteLine(trimmed.ToString());
}
line.TryExtract("age=", ";", out int age);           // false: no ';' after "age="
line.TryExtract("name=", ";", out string name);      // true, name == "Alice"

LazyList<int> rarelyUsed = new LazyList<int>();     // no List<int> allocated yet
Console.WriteLine(rarelyUsed.Count);                 // 0
rarelyUsed.Add(1);                                   // now the list is created
```

## Core Concepts

- **Segments instead of copies.** `TextSegment` and `ByteSegment` are structs that reference a part of a `string` or `byte[]`. Slicing, trimming, searching and splitting create new segments without copying; a `string` or `byte[]` is only allocated on `ToString()`/`ToArray()`.
- **Allocate on first write.** `LazyList<T>`, `LazyDictionary<TKey, TValue>` and `LazyHashSet<T>` are structs that create the underlying BCL collection on the first write. Reads on an uncreated collection return empty results. This saves memory for the many objects whose optional collections stay empty.
- **Bounded caches.** `StringInternCache` and `Utf8StringCache` have a fixed capacity and replace old entries instead of growing. They deduplicate strings without leaking memory. `InMemoryCache<K, V>` evicts by size, age, usage and priority.
- **IDs instead of indexes.** `CircularLogBuffer<T>` gives every added item an increasing ID. Readers keep their last ID and fetch everything newer, even when the buffer has wrapped around.

## Benefits and Comparison

- **Part of one library**: the JSON serializer parses with `ByteSegment`/`TextSegment` and deduplicates property names with `Utf8StringCache`; `InMemoryCache` cleans up on the [Scheduling](../Scheduling/README.md) thread; `CircularLogBuffer` is the base of `InMemoryLogger` and the MessageFlow `MessageLog`; `PriorityQueue` backs the MessageFlow `PriorityQueueReceiver`; `TextSegment` is used by `PatternExtractor` and the string extensions.
- **No allocation for parsing work**: splitting, trimming and searching segments create no garbage; `Split` enumerates with a struct enumerator. `TryExtract<T>` parses numbers directly from the segment.
- **Memory saving for sparse data**: lazy collections cost only a reference field while empty.
- **Bounded deduplication**: string caches cannot grow without limit, unlike `string.Intern`, and `StringInternCache.Intern(ReadOnlySpan<char>)` avoids the allocation on a hit (not on netstandard2.0).
- **Log-style reading**: `CircularLogBuffer` supports multiple readers that resume from their last ID and an async wait for new items.

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| `ReadOnlySpan<char>`, `ReadOnlyMemory<char>`, `ArraySegment<byte>` | Slicing without copies. | Spans can't be stored in fields or used across `await`; `TextSegment`/`ByteSegment` can, and add trimming, splitting, extraction, conversion (`IConvertible`) and content-based equality and hashing. `AsSpan()` converts to a span. |
| `string.Split`, `Regex` | Splitting and pattern matching. | Allocate an array or strings per part; `TextSegment.Split` allocates nothing. Regex has a much richer pattern language. |
| `string.Intern` | Process-wide interning with reference identity. | Unbounded and never released; `StringInternCache` is bounded and scoped, but guarantees only value equality. |
| `Microsoft.Extensions.Caching.Memory.MemoryCache` | Feature-rich cache with expiration policies, change tokens and DI integration. | External package; `InMemoryCache` has no dependencies and evicts by a combined size, recency, frequency and priority rating, but has no per-item expiration or callbacks. |
| `System.Collections.Generic.PriorityQueue<TElement, TPriority>` (.NET 6+) | Binary heap, O(log n) enqueue and dequeue. | Not available on net48/netstandard; not stable for equal priorities. FeatureLoom's `PriorityQueue<T>` is a sorted list: O(n) enqueue, but dequeue from both ends and insertion order for equal priorities (when dequeuing the highest). |

## Feature Catalog

| Type | Purpose | Section |
|---|---|---|
| `TextSegment` | Slice of a `string`: search, trim, split, extract, convert | [Text and Byte Segments](#text-and-byte-segments) |
| `ByteSegment` | Slice of a `byte[]` with content-based equality and cached hash code | [Text and Byte Segments](#text-and-byte-segments) |
| `LazyList<T>`, `LazyDictionary<TKey, TValue>`, `LazyHashSet<T>` | Collections created on the first write | [Lazy Collections](#lazy-collections) |
| `StringInternCache` | Bounded, thread-safe string deduplication | [String Caches](#string-caches) |
| `Utf8StringCache` | Bounded cache mapping UTF-8 bytes to strings | [String Caches](#string-caches) |
| `InMemoryCache<K, V>` | Size-limited cache with eviction rating | [In-Memory Cache](#in-memory-cache) |
| `CircularLogBuffer<T>`, `ILogBuffer<T>` | Fixed-size buffer with item IDs and async waiting | [Circular Log Buffer](#circular-log-buffer) |
| `PriorityQueue<T>` | Sorted queue, dequeue highest or lowest | [Priority Queue](#priority-queue) |
| `BulkResult`, `BulkResult<T>`, `IBulkResult` | Collects successes, warnings and errors of a batch operation | [Bulk Results](#bulk-results) |
| `ArraySegmentBuilder<T>` | Appends segments into one contiguous segment | [Other Helpers](#other-helpers) |
| `EnumerableAsCollection<T>` | Exposes an `IEnumerable<T>` as a read-only `ICollection<T>` | [Other Helpers](#other-helpers) |

## Text and Byte Segments

`TextSegment` converts implicitly from and to `string`. Equality and hash code are based on the content, so segments work as dictionary keys.

```csharp
TextSegment header = "Content-Length: 1234\r\n";
TextSegment? value = header.SubSegment(":", "\r\n");          // " 1234"
int length = int.Parse(value.Value.Trim());                    // or value.Value.Trim().TryToType(out int length)
bool isHeader = header.StartsWith("Content-");

var counts = new Dictionary<TextSegment, int>();
foreach (TextSegment word in new TextSegment("a b a").Split(' ', skipEmpty: true))
{
	counts[word] = counts.TryGetValue(word, out int c) ? c + 1 : 1;   // counts["a"] == 2
}
```

`ByteSegment` does the same for bytes. Its hash code is computed once and cached; pass `initHash: true` to compute it up front.

```csharp
ByteSegment data = new ByteSegment(new byte[] { 1, 2, 0, 3, 4 });
foreach (ByteSegment chunk in data.Split(0)) Console.WriteLine(chunk.Count);   // 2, 2
data.TryFindIndex(new ByteSegment(new byte[] { 3, 4 }), out int index);         // index == 3
ByteSegment text = new ByteSegment("abc");                                      // UTF-8 bytes
Console.WriteLine(text.ToString());                                             // "abc"
ByteSegment detached = data.SubSegment(1, 2).CropArray(forceCopy: false);       // own array { 2, 0 }
```

`CropArray` creates an array of exactly the segment's size, which releases the large source array for garbage collection.

## Lazy Collections

Use lazy collections for optional fields of objects that exist in large numbers.

```csharp
class Node
{
	public LazyList<Node> children;                 // no allocation until the first child is added
	public LazyDictionary<string, string> tags;
}

var node = new Node();
Console.WriteLine(node.children.Count);         // 0, still nothing allocated
node.tags["color"] = "red";                     // creates the dictionary
List<Node> list = node.children;                // implicit conversion
```

They implement `IList<T>`, `IDictionary<TKey, TValue>` and `ISet<T>`. Set operations on an uncreated `LazyHashSet<T>` behave like on an empty set.

## String Caches

`StringInternCache` returns one shared instance for equal strings, as long as it is still cached. `StringInternCache.Shared` is an optional process-wide instance with 8192 slots for strings up to 128 characters.

```csharp
var cache = new StringInternCache(hashSizeInBits: 10, maxStringLength: 64);
string a = cache.Intern("status");
string b = cache.Intern("status".AsSpan());        // no allocation if "status" is cached
bool same = ReferenceEquals(a, b);                 // true here, but not guaranteed in general
string viaSegment = new TextSegment("x=status", 2).ToStringCached(cache);
```

`Utf8StringCache` maps UTF-8 bytes to strings without decoding them on a hit. It is not thread-safe; use one instance per thread or per parser.

```csharp
var utf8Cache = new Utf8StringCache(hashSizeInBits: 8, maxStringLength: 32);
string key = utf8Cache.GetOrCreate(new ByteSegment("propertyName"));
```

## In-Memory Cache

`InMemoryCache<K, V>` needs a function that estimates the size of a value in bytes. When the total size exceeds `targetCacheSizeInByte + cacheSizeMarginInByte`, a cleanup reduces it to `targetCacheSizeInByte`. Items not accessed for `maxUnusedTimeInSeconds` are always evicted first, the rest by a rating of recency, frequency, size and priority.

```csharp
var settings = new InMemoryCache<string, byte[]>.CacheSettings { targetCacheSizeInByte = 10_000_000 };
var cache = new InMemoryCache<string, byte[]>(bytes => bytes.Length, settings);
Service<SchedulerService>.Instance.AddSchedule(cache);   // periodic cleanup; keep the cache referenced

cache.Add("logo", LoadImage("logo"), priorityFactor: 2); // higher priority, evicted later
if (cache.TryGet("logo", out byte[] image)) Display(image);
cache.Remove("logo");
```

## Circular Log Buffer

`Add` returns the ID of the item. `GetAllAvailable` returns all items from a requested ID on; items that have been overwritten are skipped. The `lastProvidedId` output is exclusive: it is the ID to request next (-1 if nothing was returned).

```csharp
var log = new CircularLogBuffer<string>(bufferSize: 1000);
long id = log.Add("started");                     // 0

long nextId = 0;
string[] newEntries = log.GetAllAvailable(nextId, out long firstId, out long endId);
if (newEntries.Length > 0) nextId = endId;         // resume here next time

Task waitForNext = log.WaitForIdAsync(nextId);     // completes when the next item is added
log.Add("next");
await waitForNext;
```

Pass `threadSafe: false` to the constructor to skip locking when only one thread uses the buffer.

## Priority Queue

`PriorityQueue<T>` keeps its items sorted by an `IComparer<T>`. `Dequeue(true)` removes the highest item, `Dequeue(false)` the lowest. A new item is placed behind items of equal priority: `Dequeue(true)` returns equal items in insertion order, `Dequeue(false)` in reverse order.

```csharp
var jobs = new PriorityQueue<Job>(Comparer<Job>.Create((x, y) => x.Priority.CompareTo(y.Priority)));
jobs.Enqueue(new Job("backup", 1));
jobs.Enqueue(new Job("alert", 9));
Job next = jobs.Dequeue(highest: true);            // "alert"
if (jobs.TryDequeue(out Job remaining, highest: true)) Run(remaining);
```

## Bulk Results

`BulkResult<T>` collects the outcome of many single operations. `Succeeded()` is true if at least one success and no error (and optionally no warning) occurred.

```csharp
var result = new BulkResult<string>();
foreach (string file in files)
{
	if (TryImport(file)) result.AddSuccess(file, "imported");
	else result.AddError(file, f => $"could not import {f}");
}
if (result.Failed())
{
	foreach (string failedFile in result.GetResultValues(ignoreSuccesses: true, ignoreErrors: false)) Retry(failedFile);
	Console.WriteLine(string.Join(", ", result.ErrorDescriptions));
}
```

`BulkResult` (non-generic) collects descriptions only.

## Other Helpers

`ArraySegmentBuilder<T>` appends segments into one contiguous segment, backed by a `SlicedBuffer<T>` (by default the thread's shared buffer). It extends in place as long as no other slice was taken from the buffer in between.

```csharp
using var builder = new ArraySegmentBuilder<byte>();
builder.Append(new ArraySegment<byte>(new byte[] { 1, 2 }));
ArraySegment<byte> combined = builder.Append(new ArraySegment<byte>(new byte[] { 3 }));   // { 1, 2, 3 }
```

`EnumerableAsCollection<T>` exposes an enumerable as a read-only collection. The source is enumerated once, on the first access to `Count` or the items.

```csharp
ICollection<int> numbers = new EnumerableAsCollection<int>(Enumerable.Range(1, 3));
int count = numbers.Count;                         // 3
```

## Thread Safety and Allocations

| Type | Thread safety |
|---|---|
| `TextSegment`, `ByteSegment` | Immutable views; safe as long as the underlying string or array is not modified. |
| `LazyList`, `LazyDictionary`, `LazyHashSet`, `PriorityQueue`, `ArraySegmentBuilder`, `EnumerableAsCollection`, `Utf8StringCache` | Not thread-safe. |
| `StringInternCache` | Thread-safe and lock-free. |
| `InMemoryCache`, `CircularLogBuffer` (default), `BulkResult` | Thread-safe (internal locks). |

- Segment operations (`SubSegment`, `Trim`, `Split`, `TryFindIndex`, and on modern .NET `TryExtract` of numbers) don't allocate. `ToString()`, `ToArray()` and `CropArray` allocate.
- Lazy collections allocate only on the first write.
- `CircularLogBuffer.GetAllAvailable` allocates the result array; `CopyTo` copies into an existing array.

## Target Framework Notes

- netstandard2.0 (used on .NET Framework): `TextSegment.AsSpan()`, `ByteSegment.AsSpan()` and `StringInternCache.Intern(ReadOnlySpan<char>)` are not available. Search and comparison use loops instead of span operations, and number parsing (`TryExtract`, `TryToType`, `IConvertible`) creates a temporary string.
- Everything else is identical on all target frameworks.

## Pitfalls and Limits

- **Lazy collections are structs.** A copy taken before the first write, or a lazy collection in a `readonly` field, does not see the creation. Store them in non-readonly fields and pass them by `ref`; implicit conversion of an uncreated lazy collection returns a new, detached collection.
- **`BulkResult` is a mutable struct.** Adding results to a copy (e.g. after passing it by value) does not change the original.
- **Segments keep their source alive.** A small segment of a large string or array prevents its collection; use `ToString()` or `CropArray` for long-lived values.
- **Don't modify arrays under a `ByteSegment`.** The cached hash code would become stale; only the segment's indexer setter resets it. `SetCustomHashCode` changes equality: segments with different cached hash codes are never equal.
- **`StringInternCache` guarantees value equality only.** Entries can be evicted, so `ReferenceEquals` between two interned strings is not reliable.
- **`PriorityQueue<T>` enqueue is O(n).** Use it for small or medium queues.
- **`GetAllAvailable` returns an exclusive end ID.** Despite its name, `lastProvidedId` is the ID after the last returned item; continue with it directly, not with `lastProvidedId + 1`.
- **`InMemoryCache` without a scheduler** cleans up only when the size limit is exceeded or `StartCleanUp()` is called.
- **Invalid segments.** `default(TextSegment)` and `default(ByteSegment)` are invalid (`IsValid == false`). An invalid `TextSegment` behaves like an empty one in most operations (`ToString()` returns `""`); check `IsValid` to tell them apart. `default(ByteSegment).ToString()` returns null.

## Related Namespaces

- [Serialization](../Serialization/README.md) — the JSON serializer is built on segments and string caches.
- [Helpers](../Helpers/README.md) — `SlicedBuffer<T>`, `Pool<T>` and `LazyValue<T>`.
- [Scheduling](../Scheduling/README.md) — runs the periodic `InMemoryCache` cleanup.
- [MessageFlow](../MessageFlow/README.md) — `MessageLog` and `PriorityQueueReceiver` use the log buffer and the priority queue.
- [Extensions](../Extensions/README.md) — string extensions working with `TextSegment`.

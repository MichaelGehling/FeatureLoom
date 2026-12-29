# FeatureLoom.Time

Application time: current and cheap coarse UTC time, monotonic elapsed time, precise waiting, time frames (deadlines, timeouts) and `TimeSpan` literals.

Status: **Stable**. The torn read of `CoarseNow` under concurrent resynchronization is a known issue ([plan](../../plans/core-improvement/01-bugs.md), C13).

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Reading the Time](#reading-the-time)
- [Measuring with TimeKeeper](#measuring-with-timekeeper)
- [Waiting](#waiting)
- [TimeFrame](#timeframe)
- [Literals and TimeSpan Helpers](#literals-and-timespan-helpers)
- [Replacing the Time Source](#replacing-the-time-source)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Time/TimeGuideTests.cs`.

## Quick Start

```csharp
DateTime now = AppTime.Now;                  // UTC
var timer = AppTime.TimeKeeper;              // starts measuring
AppTime.WaitPrecisely(5.Milliseconds());     // more precise than Thread.Sleep
TimeSpan elapsed = timer.Elapsed;            // >= 5 ms

var timeout = new TimeFrame(2.Seconds());
while (!timeout.Elapsed()) { /* poll something */ }
```

## Core Concepts

- **One time source.** `AppTime` is a static facade over the `IAppTime` service (`Service<IAppTime>`), by default an `AppTimeService`. Use it instead of `DateTime.UtcNow`, `Stopwatch` and `Thread.Sleep`/`Task.Delay`, so that the time source can be replaced in one place.
- **UTC only.** `Now` and `CoarseNow` return UTC. Local time is available via `Service<IAppTime>.Instance.LocalNow()`.
- **Wall clock vs. monotonic time.** `Now` follows the system clock (which may jump). `Elapsed` and `TimeKeeper` are monotonic and process-wide (one shared stopwatch).
- **Min/max waiting.** Every wait has a minimum (always waited) and a maximum (tolerated end). The larger the tolerance, the more the thread can sleep; a tolerance below the timer resolution (~15 ms) needs spinning.

## Benefits and Comparison

- **One time source for the whole library**: all FeatureLoom components (locks, scheduler, logging, receivers) read and wait via `AppTime`, so replacing the time source affects them together.
- **Precise waiting** below the system timer resolution, with an explicit min/max tolerance and the same semantics for sync and async waits. `Thread.Sleep(1)` and `Task.Delay(1)` can take about 15 ms on Windows.
- **`CoarseNow`** for frequent timestamps that tolerate a small lag.
- **Allocation-free value types** for measuring (`TimeKeeper`) and timeouts/deadlines (`TimeFrame`), plus readable literals (`5.Seconds()`).

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| `DateTime.UtcNow`, `Stopwatch`, `Thread.Sleep`, `Task.Delay` | Built-in basics. | Not replaceable in one place; waits have the granularity of the system timer. |
| `TimeProvider` (.NET 8+, package `Microsoft.Bcl.TimeProvider` for older targets) | BCL abstraction that is passed explicitly; understood by BCL timers and `Task.Delay` overloads; `FakeTimeProvider` advances virtual time in tests. | `AppTime` is accessed statically and adds precise waiting, coarse time and time frames. A virtual clock for tests is not included (possible via a custom `IAppTime`). |

## Feature Catalog

| Type | Purpose | Section |
|---|---|---|
| `AppTime` | Static access: `Now`, `CoarseNow`, `Elapsed`, `TimeKeeper`, `Wait*` | [Reading the Time](#reading-the-time), [Waiting](#waiting) |
| `IAppTime`, `AppTimeService`, `AppTimeExtensions` | Time source service, its default implementation and convenience overloads | [Replacing the Time Source](#replacing-the-time-source) |
| `TimeKeeper` | Measures elapsed time from a start point (struct) | [Measuring with TimeKeeper](#measuring-with-timekeeper) |
| `TimeFrame` | UTC interval [start, end) for timeouts, deadlines and schedules (struct) | [TimeFrame](#timeframe) |
| `TimeSpanExtensions` | Literals (`5.Seconds()`), arithmetic, `Matches`, `Wait`/`WaitAsync` | [Literals and TimeSpan Helpers](#literals-and-timespan-helpers) |
| `DateTimeExtensions` | Unix time conversion, `TheEarlierOne`/`TheLaterOne` | [Literals and TimeSpan Helpers](#literals-and-timespan-helpers) |

## Reading the Time

| Member | Cost | Use for |
|---|---|---|
| `AppTime.Now` | like `DateTime.UtcNow` | timestamps that must be exact; also resynchronizes `CoarseNow` |
| `AppTime.CoarseNow` | a fraction of `DateTime.UtcNow` | hot paths that tolerate about `CoarsePrecision` (20 ms) deviation, e.g. timeouts and cache expiry |
| `AppTime.Elapsed` | like `Stopwatch.Elapsed` | monotonic time stamps and durations |
| `AppTime.UnixTimeBase` | free | 1970-01-01 UTC |

```csharp
long unixMs = AppTime.Now.ToUnixTimeInMilliseconds();
DateTime cheap = AppTime.CoarseNow;   // may lag behind Now by a few milliseconds
```

## Measuring with TimeKeeper

`TimeKeeper` is a mutable struct: keep it in a local variable or a non-readonly field.

```csharp
var timer = AppTime.TimeKeeper;
DoWork();
TimeSpan duration = timer.Elapsed;       // reads the clock and stores the value
TimeSpan same = timer.LastElapsed;       // no clock read
timer.Restart();                         // measure the next step
```

## Waiting

| Call | Minimum | Maximum |
|---|---|---|
| `AppTime.Wait(timeout)` | timeout | 2 × timeout |
| `AppTime.WaitPrecisely(timeout)` | timeout | timeout |
| `AppTime.Wait(min, max)` | min | max |
| `timeout.Wait()` | timeout | timeout |
| `timeout.Wait(tolerance)` | timeout | timeout + tolerance |

All variants exist as `...Async`, and with a `CancellationToken`. The cancellable variants return `true` if the full time was waited and `false` if cancelled; a zero timeout returns `true` unless the token is already cancelled.

```csharp
using var cts = new CancellationTokenSource();
bool completed = await AppTime.WaitAsync(100.Milliseconds(), cts.Token);
```

How it works: the service sleeps (`WaitHandle.WaitOne` / `Task.Delay`) while the remaining tolerance allows it, then yields (`Task.Yield`, `Thread.Sleep(0)` at lowest thread priority) until the minimum is reached.

## TimeFrame

A `TimeFrame` is a UTC interval [start, end). The default value is `TimeFrame.Invalid`.

```csharp
var frame = new TimeFrame(10.Seconds());                   // now .. now + 10 s
var delayed = new TimeFrame(1.Seconds(), 5.Seconds());     // starts in 1 s, lasts 5 s
var fixedFrame = new TimeFrame(start, end);                // order of the arguments does not matter

bool over = frame.Elapsed();
TimeSpan left = frame.Remaining();
bool overlaps = frame.Overlaps(delayed);
await delayed.WaitForStartAsync();
```

- Frames of at least one second read `AppTime.CoarseNow`, shorter frames `AppTime.Now`.
- Pass a time sample (`frame.Elapsed(now)`) to check several conditions against the same time and to avoid repeated clock reads.
- A negative duration creates a frame that ends at the given time. Results are clamped to the `DateTime` range.
- Invalid frames return neutral values (`TimeSpan.Zero`, `false` for relations).

## Literals and TimeSpan Helpers

```csharp
TimeSpan t = 1.Hours() + 30.Minutes() + 0.5.Seconds();
TimeSpan half = t.Divide(2);
bool close = 1.Seconds().Matches(1010.Milliseconds(), 20.Milliseconds());
DateTime first = a.TheEarlierOne(b);
```

`Years()` uses 365 days per year.

## Replacing the Time Source

Implement `IAppTime` and register it, e.g. for a controllable clock in tests. `Service<IAppTime>.CreateLocalServiceInstance(...)` limits the replacement to the current async context.

```csharp
Service<IAppTime>.CreateLocalServiceInstance(new FixedAppTime(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
Assert.Equal(2024, AppTime.Now.Year);
```

## Thread Safety and Allocations

- `AppTime`, `AppTimeService` and the extensions are thread-safe (apart from the known `CoarseNow` issue C13) and allocation-free, except `WaitAsync` (async state machine when it actually waits).
- `TimeKeeper` and `TimeFrame` are structs; a single instance must not be shared between threads that write it (`Elapsed`, `Restart`, clock reads of `TimeFrame` update internal fields).

## Target Framework Notes

Identical on all target frameworks. The system timer resolution differs per platform (~15.6 ms on Windows by default), which affects `CoarseNow` and how long a wait sleeps before it spins.

## Pitfalls and Limits

- A small wait tolerance (`WaitPrecisely`, `timeout.Wait()`) costs CPU time; prefer `Wait(timeout)` or an explicit tolerance where precision is not needed.
- `CoarseNow` can lag behind `Now` by up to about `CoarsePrecision` plus the timer resolution; do not compare it with exact timestamps.
- `Now` can jump when the system clock is adjusted; use `Elapsed`/`TimeKeeper` for durations.
- Copying a `TimeKeeper` copies its state; a `readonly` field silently discards `Restart` and the stored `LastElapsed`.

## Related Namespaces

- [Scheduling](../Scheduling) — timed and periodic actions based on `AppTime`.
- [Synchronization](../Synchronization) — locks and waiting primitives with timeouts.
- [DependencyInversion](../DependencyInversion) — `Service<T>`, used to replace the time source.

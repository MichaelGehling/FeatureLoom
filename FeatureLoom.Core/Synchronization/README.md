# FeatureLoom.Synchronization

Locks, async wait handles, task helpers, a single-thread synchronization context and shared data with change notifications.

Status: **Stable**. Open design items are listed under [Pitfalls and Limits](#pitfalls-and-limits).

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Choosing a Lock](#choosing-a-lock)
- [FeatureLock](#featurelock)
- [Locked Objects](#locked-objects)
- [MicroValueLock](#microvaluelock)
- [Async Wait Handles](#async-wait-handles)
- [Tasks and Awaiting](#tasks-and-awaiting)
- [Single-Thread Context](#single-thread-context)
- [Shared and Distributed Data](#shared-and-distributed-data)
- [Lock Order Deadlocks](#lock-order-deadlocks)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Synchronization/SynchronizationGuideTests.cs`.

## Quick Start

```csharp
var myLock = new FeatureLock();
using (myLock.Lock()) counter++;
using (await myLock.LockAsync())
{
	await SaveAsync().ConfiguredAwait();
}
using (myLock.LockReadOnly()) Console.WriteLine(counter);

// For very short critical sections without await.
var fastLock = new MicroLock();
using (fastLock.Lock()) items.Add(counter);
```

## Core Concepts

- **Locks return handles.** Every acquired lock returns a struct handle. Dispose it exactly once, preferably with `using`. Do not copy handles: disposing two copies releases the lock twice.
- **Read and write locks.** All FeatureLoom locks support shared read locks (`LockReadOnly`) besides exclusive write locks (`Lock`).
- **Lock, try, try with timeout.** `Lock*` waits, `TryLock*` without timeout never waits, `TryLock*` with timeout waits at most that long.
- **Sync and async.** `FeatureLock` can be awaited (`LockAsync`) and supports reentrancy across `await`. `MicroLock` and `MicroValueLock` are synchronous only; never hold them across an `await`.
- **`ConfiguredAwait()` instead of `ConfigureAwait(false)`.** FeatureLoom awaits with `.ConfiguredAwait()`, controlled by one global switch (`AwaitConfig.ContinueOnCapturedContextByDefault`, default `false`).

## Benefits and Comparison

- **Part of one library**: the same locks and wait handles are used throughout FeatureLoom; e.g. MessageFlow receivers are `IAsyncWaitHandle`s and can be combined with your own events in `WaitAny`.
- **One lock for all cases**: `FeatureLock` combines sync and async locking, read/write locks, reentrancy (also across `await`), priority, try/timeout and upgrade/downgrade. The BCL needs several types for this and has no async read/write lock.
- **Fast in the common, uncontended case**: an uncontended `FeatureLock` is acquired and released in under 3 ns, less than half the time of `lock`/`Monitor`. `LockAsync` completes synchronously without allocation in about 9 ns, less than half the time of `SemaphoreSlim.WaitAsync`. `MicroLock` and `MicroValueLock` are equally fast. See [Measured Performance](#measured-performance).
- **Same handle-based API for all locks** (`using (myLock.Lock())`), so switching between `MicroLock`, `FeatureLock` and `MicroValueLock` is a one-line change.
- **Small locks for many objects**: `MicroLock` for short sections, `MicroValueLock` as a struct field without an extra object.
- **Wait handles for sync and async**: `IAsyncWaitHandle` can be waited synchronously or awaited, and combined (`WaitAll`/`WaitAny`).
- **One switch for await behavior**: `.ConfiguredAwait()` follows a global default instead of repeating `ConfigureAwait(false)`.
- **Diagnostics**: lock-order deadlocks can be detected and resolved (`LockOrderDeadlockResolver`).

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| `lock` / `Monitor` / `System.Threading.Lock` (.NET 9+) | Synchronous, exclusive, reentrant lock built into the language. | Cannot be held across `await` and has no read/write mode; waiting threads block in the operating system. |
| `SemaphoreSlim(1, 1)` | Counting semaphore, often used as async mutex. | No read/write mode, reentrancy (nested use deadlocks) or priority. It allows N > 1 concurrent holders, which FeatureLoom locks don't. |
| `ReaderWriterLockSlim` | Synchronous read/write lock with upgrade. | Thread-affine: release must happen on the acquiring thread, so it fails across `await`. |
| `ManualResetEventSlim`, `TaskCompletionSource` | Synchronous event; one-time async completion. | `AsyncManualResetEvent` can be set and reset repeatedly and waited sync or async. |
| Nito.AsyncEx (`AsyncLock`, `AsyncReaderWriterLock`) | Async coordination primitives as a package. | No reentrancy; an additional dependency. |

### Measured Performance

BenchmarkDotNet results from `FeatureLoom.PerformanceTests` (`FeatureLockPerformance`: `FastPath_CompareAll`, `Queue1_1_CompareAll`, `Mixed10_CompareAll`), measured on .NET 11.0, AMD Ryzen 5 PRO 5650U (6 cores, 12 threads), Windows 11. Absolute numbers depend on hardware and runtime; the ratios are more meaningful. The contention scenarios are given as the range of two runs, because some locks vary strongly between runs, the low contention scenario in particular (it depends on how often the consumer gets the lock while the queue is empty).

| Lock | Uncontended lock + release | Low contention: 1 producer, 1 consumer, 100,000 messages | High contention: 10 threads, mixed hold times |
|---|---|---|---|
| `FeatureLock.Lock` | 2.7 ns | 3.3–7.0 ms | 84–86 ms |
| `FeatureLock.LockAsync` | 9.0 ns | 6.5–12.8 ms | 94–99 ms |
| `MicroLock.Lock` | 2.5 ns | – | – |
| `MicroValueLock.Lock` | 2.8 ns | 2.9–5.0 ms | 75–86 ms |
| `lock` / `Monitor` | 7.2 ns | 8.4–11.7 ms | 67–69 ms |
| `SpinLock` | 4.9 ns | 9.6–14.1 ms | 232–236 ms |
| `ReaderWriterLockSlim` (write lock) | 9.0 ns | 5.4–8.6 ms | – |
| `SemaphoreSlim.Wait` | 18.6 ns | 16.0–16.3 ms | – |
| `SemaphoreSlim.WaitAsync` | 19.6 ns | 45.9–72.1 ms | 157–173 ms |
| Nito.AsyncEx `AsyncLock` (sync / async) | 47.8 ns / 55.2 ns, 312 B allocated | – | – |

- **Uncontended** (the typical case): `FeatureLock` is about 2.6× faster than `Monitor`, 3.3× faster than `ReaderWriterLockSlim` and 6.8× faster than `SemaphoreSlim`. `LockAsync` is 2.2× faster than `SemaphoreSlim.WaitAsync`. Only AsyncEx allocates.
- **Low contention**: `FeatureLock` is 1.7–2.6× faster than `Monitor`. Asynchronously, it is 3.6–11× faster than `SemaphoreSlim.WaitAsync`, which also allocates about 3.5× as much per run (40–47 MB vs. 11–12 MB): a contended `WaitAsync` allocates a waiter task and continues asynchronously, while `LockAsync` waits briefly in the calling thread and adds no allocations.
- **High contention**: `Monitor` is about 20% faster than `FeatureLock`; `MicroValueLock` is on par with `FeatureLock` or up to 13% faster. Asynchronously, `FeatureLock` is about 1.7× faster than `SemaphoreSlim.WaitAsync`. The harness allocates 17.7 MB per run (measured with `Monitor`, `MicroValueLock` and `SpinLock`, which allocate nothing themselves); `FeatureLock` adds 2–3 MB, `SemaphoreSlim.WaitAsync` about 40 MB.
- In the low contention scenario, the harness allocations grow with the number of times the consumer polls the empty queue (a delegate per lock call), so only the `SemaphoreSlim.WaitAsync` allocations, which are clearly caused by the lock, are compared there.

## Feature Catalog

| Type | Purpose | Section |
|---|---|---|
| `FeatureLock` | Sync/async read-write lock with reentrancy, priority, try/timeout, upgrade/downgrade | [FeatureLock](#featurelock) |
| `MicroLock` | Minimal class-based read-write lock for short synchronous sections | [Choosing a Lock](#choosing-a-lock) |
| `MicroValueLock` | Struct version of `MicroLock` without handle, for memory-critical cases | [MicroValueLock](#microvaluelock) |
| `FeatureLocked<T>`, `MicroLocked<T>` | Object guarded by a lock, optionally lazily created | [Locked Objects](#locked-objects) |
| `AsyncManualResetEvent` | Manual reset event with sync and async waiting; message source of its state changes | [Async Wait Handles](#async-wait-handles) |
| `IAsyncWaitHandle`, `AsyncWaitHandle`, `WaitHandleCollection` | Common wait handle interface; task wrapper; `WaitAll`/`WaitAny`; `OnEvent` | [Async Wait Handles](#async-wait-handles) |
| `AwaitConfig` | `ConfiguredAwait`, `WaitConfigured`, global await/exception defaults | [Tasks and Awaiting](#tasks-and-awaiting) |
| `TaskExtensions` | `WaitFor`, `TryWaitAsync`, `SynchronizationContext.Suspend`, `CancellationToken.AsTask` | [Tasks and Awaiting](#tasks-and-awaiting) |
| `SingleThreadSynchronizationContext` | Runs posted work on one dedicated thread; optional stall watchdog | [Single-Thread Context](#single-thread-context) |
| `SharedData<T>`, `DistributedData<T>` | Locked value with change notifications; synchronized between instances | [Shared and Distributed Data](#shared-and-distributed-data) |
| `LockOrderDeadlockResolver` | Detects and resolves deadlocks from inverse lock order | [Lock Order Deadlocks](#lock-order-deadlocks) |

## Choosing a Lock

| Situation | Use |
|---|---|
| Default for synchronous code | `MicroLock` |
| `await` inside the critical section, reentrancy, priority, fairness | `FeatureLock` |
| Many instances where memory per lock matters | `MicroValueLock` (struct field) |
| An object that is only accessed while locked | `FeatureLocked<T>` / `MicroLocked<T>` |
| Long critical sections with many waiting threads | `FeatureLock` (waiters sleep) or BCL `Monitor` |

`MicroLock` and `MicroValueLock` wait by yielding the thread. That is fastest for critical sections of a few microseconds and low contention. `FeatureLock` lets long waiters sleep and wakes them in approximately the waiting order.

## FeatureLock

**Try and timeout.** `TryLock` returns `false` instead of waiting. The async variant with timeout returns a `LockAttempt`:

```csharp
if (myLock.TryLock(out var lockHandle))
{
	using (lockHandle) { /* critical section */ }
}

if (myLock.TryLock(20.Milliseconds(), out var timedHandle)) timedHandle.Dispose();

var attempt = await myLock.TryLockAsync(100.Milliseconds());
if (attempt.Succeeded(out var asyncHandle))
{
	using (asyncHandle) { /* critical section */ }
}
```

**Read locks, upgrade and downgrade.** Any number of read locks can be held at the same time. A read handle can be upgraded to a write lock (waiting until the other readers left) and downgraded again:

```csharp
var reader = myLock.LockReadOnly();
try
{
	bool atomic = reader.UpgradeToWriteMode();   // false: others may have written in between
	// ... write ...
	reader.TryDowngradeToReadOnlyMode();
}
finally
{
	reader.Dispose();
}
```

`UpgradeToWriteMode` returns `false` if two upgrades were pending at the same time and the read lock had to be released in between; validate the state read before upgrading in that case.

**Reentrancy.** Only the `*Reentrant*` methods may re-acquire a lock that the same logical flow already holds. The reentrancy context flows into awaited calls:

```csharp
using (await myLock.LockReentrantAsync())
{
	await InnerAsync();
}

async Task InnerAsync()
{
	using (await myLock.LockReentrantAsync()) { /* ... */ }
}
```

Tasks that are started inside a reentrant lock but not awaited inherit the reentrancy context and could enter the lock in parallel. Start them with `RunDeferredAsync`, `RunDeferredTask` or call `RemoveReentrancyContext()` inside them.

The outermost acquisition of a flow must already be reentrant: a lock taken with a non-reentrant method (`Lock`, `LockAsync`, ...) is not recognized by nested `*Reentrant*` calls, which then wait (`TryLock*` variants fail). Await the async reentrant methods directly in the flow that uses the lock; see [Pitfalls and Limits](#pitfalls-and-limits).

**Priority and fairness.** `Lock(prioritized: true)` is preferred over waiting non-prioritized candidates. The default settings (`FeatureLock.PerformanceSettings`) keep the waiting order approximately. `new FeatureLock(FeatureLock.FairnessSettings)` keeps it nearly strictly, at a performance cost.

**Locks for foreign objects.** `FeatureLock.GetLockFor(obj)` returns a lock tied to the lifetime of `obj`. It costs a table lookup per call, so store the lock in a field on hot paths.

```csharp
using (FeatureLock.GetLockFor(document).Lock()) { /* ... */ }
```

## Locked Objects

`FeatureLocked<T>` and `MicroLocked<T>` hold an object that should only be accessed under a lock. Pass a factory to create the object lazily on first use.

```csharp
var names = new FeatureLocked<List<string>>(new List<string>());
names.UseLocked(list => list.Add("Ann"));
using (names.UseWriteLocked(out var list)) list.Add("Bob");
await names.UseLockedAsync(async list =>
{
	await Task.Yield();
	list.Add("Cid");
});
int count = names.UseReadLocked(list => list.Count);

var cache = new MicroLocked<Dictionary<string, int>>(() => new Dictionary<string, int>());
cache.UseLocked(dict => dict["a"] = 1);
```

`GetUnlocked()` returns the object without locking; use it only where races are acceptable.

## MicroValueLock

`MicroValueLock` is a struct without handles. Store it as a **non-readonly field** and pair every `Enter` with an `Exit` in `finally`:

```csharp
class Counter
{
	// Must not be readonly: the struct would be copied on every call.
	private MicroValueLock valueLock;
	private int count;

	public void Increment()
	{
		valueLock.Enter();
		try { count++; }
		finally { valueLock.Exit(); }
	}

	public int Count
	{
		get
		{
			valueLock.EnterReadOnly();
			try { return count; }
			finally { valueLock.ExitReadOnly(); }
		}
	}
}
```

## Async Wait Handles

`AsyncManualResetEvent` works like `ManualResetEventSlim`, but can also be awaited. `Set` and `Reset` return whether the state changed. Connected message sinks receive `true` on set and `false` on reset.

```csharp
var ready = new AsyncManualResetEvent(false);
ready.ConnectTo(stateChanges);

Task<bool> asyncWaiter = ready.WaitAsync(5.Seconds());   // false on timeout
bool signalled = ready.Wait(5.Seconds());                // blocking variant
ready.Set();
ready.Reset();
```

`PulseAll()` wakes all current waiters and leaves the event reset.

`IAsyncWaitHandle` is the common interface of wait handles. `AsyncWaitHandle.FromTask(task)` wraps a task. The static `AsyncWaitHandle.WaitAny(Async)` and `WaitAll(Async)` combine handles:

```csharp
IAsyncWaitHandle downloadDone = AsyncWaitHandle.FromTask(download.Task);
var cancelClicked = new AsyncManualResetEvent();

int index = await AsyncWaitHandle.WaitAnyAsync(5.Seconds(), downloadDone, cancelClicked);
bool all = await AsyncWaitHandle.WaitAllAsync(5.Seconds(), downloadDone, cancelClicked);
```

`OnEvent` runs an action when a handle is signalled, once or (with `repeat: true`) every time until cancelled. With `repeat: true`, reset the handle inside the action, otherwise the action runs in a loop.

```csharp
Task handler = trigger.OnEvent(() => calls++);
```

## Tasks and Awaiting

```csharp
await DoWorkAsync().ConfiguredAwait();            // ConfigureAwait(AwaitConfig.ContinueOnCapturedContextByDefault)

int result = Task.Run(() => 42).WaitFor();        // blocks; rethrows the original exception, not AggregateException
bool done = slowTask.WaitFor(10.Milliseconds());  // false on timeout; a failed task still throws
bool ok = await slowTask.TryWaitAsync(10.Milliseconds()); // never throws for the task: false on timeout, fault or cancellation
```

- `AwaitConfig.UnwrapExceptionsByDefault` (default `true`) decides whether `WaitFor` and `WaitConfigured` throw the original exception or an `AggregateException`. Each call can override it.
- Set the `AwaitConfig` defaults once at startup; they are not synchronized.
- `cancellationToken.AsTask()` returns a task that completes when the token is cancelled.

**Sync over async.** Blocking on a task (`WaitFor`, `Wait`) on a thread whose synchronization context is needed by that task deadlocks. If blocking cannot be avoided, suspend the context:

```csharp
using (SynchronizationContext.Current.Suspend())
{
	value = DelayedValueAsync().WaitFor();
}
```

## Single-Thread Context

`SingleThreadSynchronizationContext` runs all posted work items sequentially on one dedicated thread, like a UI message loop. Awaits inside its work items continue on that thread.

```csharp
using var context = new SingleThreadSynchronizationContext();
context.Post(async _ =>
{
	await Task.Delay(10);
	// Still on context.Thread.
}, null);
context.Send(_ => { /* runs on context.Thread, caller waits */ }, null);
```

**Watchdog.** `EnableWatchdog` reports `StallState.Stalled` when no work item completes and no life sign arrives within the threshold, and `StallState.Recovered` afterwards. The callback runs on the scheduler thread. Long synchronous work items call `SingleThreadSynchronizationContext.ReportLifeSign()` to show progress. The watchdog only observes; it never interrupts the thread.

```csharp
context.EnableWatchdog(e =>
{
	if (e.State == SingleThreadSynchronizationContext.StallState.Stalled) Log.WARNING($"Stalled for {e.StallDuration}");
}, stallThreshold: 100.Milliseconds(), checkInterval: 20.Milliseconds());
```

## Shared and Distributed Data

`SharedData<T>` holds a value that is only accessible via a read or write handle (backed by a `FeatureLock`). Finishing a write access sends a `SharedDataUpdateNotification` with the writer's originator id, unless suppressed.

```csharp
var settings = new SharedData<int>(1);
settings.UpdateNotifications.ConnectTo(notifications);

using (var access = settings.GetWriteAccess(5))   // 5 = originator id in the notification
{
	access.SetValue(access.Value + 1);
}
settings.WithWriteAccess(access =>
{
	access.SetValue(10);
	access.SuppressPublishUpdate();                // no notification
});
using (var access = settings.GetReadAccess()) Console.WriteLine(access.Value);
```

`DistributedData<T>` keeps a `SharedData<T>` in sync between instances with the same uri, connected via message flow (in-process or e.g. over TCP). The last writer wins; instances converge also for writes in the same clock tick. The value is transferred as JSON.

```csharp
var nodeA = new DistributedData<string>("config/theme");
var nodeB = new DistributedData<string>("config/theme");
nodeA.UpdateSender.ConnectTo(nodeB.UpdateReceiver);
nodeB.UpdateSender.ConnectTo(nodeA.UpdateReceiver);

nodeA.Data.WithWriteAccess(access => access.SetValue("dark"));
nodeB.Data.WithReadAccess(access => Console.WriteLine(access.Value)); // "dark"
```

## Lock Order Deadlocks

If code cannot avoid taking two locks in inverse order on different threads, `LockWithLockOrderDeadlockResolution()` (for `FeatureLock`) or `LockOrderDeadlockResolver.Lock(obj)` (for `Monitor`) detects the cycle and lets the detecting thread borrow the lock of the blocked thread:

```csharp
using (first.LockWithLockOrderDeadlockResolution())
{
	using (second.LockWithLockOrderDeadlockResolution()) { /* ... */ }
}
```

The owner's critical section is interrupted while its lock is borrowed, so the protected state must be consistent when the second lock is requested. Synchronous code only; it costs a global lock per acquire and is meant for diagnostics and legacy code, not hot paths.

## Thread Safety and Allocations

- All locks, `AsyncManualResetEvent`, `SharedData<T>` and `DistributedData<T>` are thread-safe.
- Lock handles are structs: uncontended `Lock`/`LockReadOnly` allocate nothing, and `LockAsync` completes synchronously without allocation when the lock is free.
- `MicroValueLock` uncontended acquire/release is one compare-exchange and one write.
- `SharedData<T>` handles are structs; `DistributedData<T>` serializes the value on every local write while senders are connected.
- `AwaitConfig` defaults are plain static properties; set them once at startup.

## Target Framework Notes

- The `ValueTask` overloads of `ConfiguredAwait` and `WaitConfigured` are not available in the netstandard2.0 build (.NET Framework 4.8).
- `TryWaitAsync` uses `Task.WaitAsync` on .NET 8+, a `Task.Delay` race otherwise; the behavior is the same.
- `MicroValueLock` misuse checks (e.g. `Exit` without holding the lock) are active only in DEBUG builds.

## Pitfalls and Limits

- **Never hold `MicroLock`/`MicroValueLock` across `await`.** The compiler does not prevent it.
- **Non-reentrant locks deadlock when re-entered.** `Lock` inside `Lock` of the same `FeatureLock` (or `MicroLock`) in the same flow waits forever; `TryLock` fails. Use the `*Reentrant*` methods if nesting is needed.
- **Async reentrant handles must not come from async helpers.** An `async` helper method that acquires the lock with `LockReentrantAsync` and returns the handle leaves the caller without reentrancy context (changes of the execution context inside an async method do not flow back), so nested reentrant attempts of the caller wait for the lock it holds. Call and await the reentrant methods directly in the using flow; wrapping only the returned task (e.g. with a timeout) is fine.
- **Async lock attempts wait briefly in the calling thread.** Continuing asynchronously is expensive, so without a `SynchronizationContext` `LockAsync` and its variants first wait synchronously in the calling thread for up to `FeatureLockSettings.syncWaitThresholdAsync` wait cycles (default 200), before they return the incomplete task. Even a caller that releases the lock only after the call returns therefore gets the task back; the waiting then continues on the thread pool.
- **Handles must be disposed once, in the acquiring flow.** Reentrant handles must be disposed in the context that acquired them. `LockOrderDeadlockResolver` handles must be disposed on the acquiring thread.
- **`MicroValueLock` must not be `readonly`** and must not be copied.
- **Sync over async** deadlocks on single-threaded contexts; use `Suspend()` or async waiting.
- **`OnEvent(repeat: true)`** without resetting the handle loops continuously.
- Further open design items (C26–C29 in the improvement plan): rare races and fairness details in `FeatureLock`, best-effort priority in `MicroLock`/`MicroValueLock` (a negative timeout including `InfiniteTimeSpan` means a single attempt).

## Related Namespaces

- [Time](../Time/README.md) — `.Milliseconds()`/`.Seconds()` helpers used for timeouts, `AppTime` for `DistributedData` timestamps.
- [Scheduling](../Scheduling/README.md) — runs the `FeatureLock` wake-up checks and the watchdog.
- [MessageFlow](../MessageFlow/README.md) — sources and sinks used by `AsyncManualResetEvent`, `SharedData` and `DistributedData`.
- [Extensions](../Extensions/README.md) — general helpers.

# FeatureLoom.Scheduling

Runs timed and recurring work on one shared background thread, and invokes delegates after a delay.

Status: **Stable**.

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Recurring Actions](#recurring-actions)
- [Custom Schedules](#custom-schedules)
- [Delayed Invocation](#delayed-invocation)
- [Thread Safety and Allocations](#thread-safety-and-allocations)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/Scheduling/SchedulingGuideTests.cs`.

## Quick Start

```csharp
Action heartbeat = () => SendHeartbeat();
// Keep the reference: the scheduler holds schedules only weakly.
ActionSchedule heartbeatSchedule = heartbeat.ScheduleForRecurringExecution("heartbeat", 1.Seconds());

Action greet = () => Console.WriteLine("Hello later");
await greet.InvokeDelayed(500.Milliseconds());
```

## Core Concepts

- **One thread, many schedules.** A `SchedulerService` triggers all its schedules on one background thread. The shared instance is `Service<SchedulerService>.Instance`. The thread starts with the first schedule and ends after 10 seconds without schedules.
- **A schedule decides its next trigger.** `ISchedule.Trigger(now)` does the work and returns a `ScheduleStatus`: the time frame for the next trigger, or `ScheduleStatus.Terminated`. A new schedule is triggered immediately.
- **Time frames instead of exact times.** The scheduler sleeps until the earliest start of all time frames and tries not to exceed their earliest end. A wide frame lets it sleep, a zero-width frame (`WaitExactly...`) makes it spin.
- **Weak references.** The scheduler does not keep schedules alive. Keep a reference as long as a schedule should run; an unreferenced schedule stops after the next garbage collection.
- **Failure isolation.** A trigger that throws ends its own schedule; the exception is logged and the other schedules continue.

## Benefits and Comparison

- **Part of one library**: schedules use `AppTime` time frames, the shared scheduler is a `Service<T>`, and FeatureLoom's locks use the same mechanism for their timeouts.
- **One thread for all schedules** instead of one timer per job. Triggers never overlap, so trigger code needs no protection against itself.
- **The schedule decides its next trigger** with a tolerance window: adaptive or irregular intervals need no re-arming of timers, and wide windows let the thread sleep.
- **Automatic cleanup**: unreferenced schedules end after a garbage collection; a throwing trigger ends only its own schedule.
- **Precision when needed**: zero-width time frames are triggered more precisely than the system timer resolution (at the cost of CPU).

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| `System.Threading.Timer`, `System.Timers.Timer` | One timer per callback, run on thread-pool threads. | Callbacks can overlap and each timer is armed separately with the system timer resolution. FeatureLoom triggers all schedules one after another on one thread, so long work must be offloaded there. |
| `PeriodicTimer` (.NET 6+) | One async loop with a fixed period. | One loop per job; FeatureLoom schedules decide their next trigger and share a thread. |
| Quartz.NET, Hangfire | Cron calendars, persistent jobs, retries, distributed execution, dashboards. | FeatureLoom has no persistence, cron expressions or distribution; it runs in-process without dependencies. |

## Feature Catalog

| Type | Purpose | Section |
|---|---|---|
| `SchedulerService` | Triggers schedules on a dedicated thread; `AddSchedule`, `InterruptWaiting`, `ClearAllSchedulesAndStop` | [Custom Schedules](#custom-schedules) |
| `ISchedule`, `ActionSchedule` | A schedule; `ActionSchedule` wraps a delegate | [Custom Schedules](#custom-schedules) |
| `ScheduleStatus` | Next trigger time frame or `Terminated`; `WaitFor`, `WaitUntil`, `WaitExactlyFor`, `WaitExactlyUntil` | [Custom Schedules](#custom-schedules) |
| `SchedulingExtensions` | `ScheduleAction`, `ScheduleForRecurringExecution`, `InvokeDelayed` | [Recurring Actions](#recurring-actions), [Delayed Invocation](#delayed-invocation) |

## Recurring Actions

`ScheduleAction` and `ScheduleForRecurringExecution` run an action immediately and then every interval (with a tolerance of +15 ms). A cancellation token ends the schedule at its next trigger.

```csharp
using var cts = new CancellationTokenSource();
var scheduler = Service<SchedulerService>.Instance;
ActionSchedule cleanup = scheduler.ScheduleAction("cleanup", now => RemoveExpired(now), 10.Seconds(), cts.Token);
// ...
cts.Cancel();
```

## Custom Schedules

Return the next time frame from the trigger. The `now` argument is the UTC time of the current scheduler round.

```csharp
int remaining = 3;
var countdown = new ActionSchedule("countdown", now =>
{
	if (--remaining == 0) return ScheduleStatus.Terminated;
	return ScheduleStatus.WaitFor(100.Milliseconds());   // or WaitUntil(now + ...), new ScheduleStatus(minDelay, maxDelay), a TimeFrame
});
scheduler.AddSchedule(countdown);
```

Implement `ISchedule` directly for schedules with own state. Call `scheduler.InterruptWaiting()` when a state change makes a schedule due earlier than its returned time frame; the scheduler then triggers all schedules whose frames have started. Separate `SchedulerService` instances have separate threads, e.g. to isolate time-critical schedules.

## Delayed Invocation

`InvokeDelayed` waits with `AppTime.WaitAsync` and then invokes the delegate. It does not use the scheduler thread.

```csharp
Func<int> compute = () => 42;
int result = await compute.InvokeDelayed(50.Milliseconds());
int fallback = await compute.InvokeDelayed(50.Milliseconds(), cancelledToken, -1);   // -1 if cancelled
```

Overloads exist for `Action`, `Func<Task>`, `Func<T>` and `Func<Task<T>>`, with a delay or a min/max delay pair.

## Thread Safety and Allocations

- `SchedulerService` members are thread-safe; `AddSchedule` and `InterruptWaiting` may be called from any thread, including triggers.
- Triggers always run on the scheduler thread, never concurrently with each other.
- Steady-state scheduling does not allocate per trigger, except for a new cancellation token source (and its wait handle) after each interruption or newly added schedule.

## Target Framework Notes

Identical on all target frameworks.

## Pitfalls and Limits

- **Keep schedules referenced.** `ScheduleForRecurringExecution(...)` without storing the result stops silently after a garbage collection.
- **Short triggers only.** A blocking or slow trigger delays all other schedules of the same scheduler. Offload long work, e.g. with `Task.Run`.
- **Precision costs CPU.** `WaitExactlyFor`/`WaitExactlyUntil` make the scheduler thread spin; prefer the default 15 ms tolerance.
- **Priority.** The scheduler thread runs with `ThreadPriority.Highest`.
- `ClearAllSchedulesAndStop()` on the shared instance also stops schedules of other components.

## Related Namespaces

- [Time](../Time/README.md) — `AppTime`, `TimeFrame` and the wait semantics used by the scheduler.
- [Synchronization](../Synchronization) — `FeatureLock` uses a private scheduler for timeouts.
- [DependencyInversion](../DependencyInversion) — `Service<SchedulerService>` for the shared instance.

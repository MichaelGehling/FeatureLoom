using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Scheduling;

public class SchedulingExtensionsTests
{
    [Fact]
    public async Task InvokeDelayed_InvokesAfterTheDelay()
    {
        using var testContext = TestHelper.PrepareTestContext();

        int calls = 0;
        Action action = () => calls++;
        Func<Task> asyncAction = () => { calls++; return Task.CompletedTask; };
        Func<int> func = () => 42;
        Func<Task<int>> asyncFunc = () => Task.FromResult(43);

        var timer = AppTime.TimeKeeper;
        await action.InvokeDelayed(10.Milliseconds());
        Assert.True(timer.Elapsed >= 10.Milliseconds());
        await asyncAction.InvokeDelayed(1.Milliseconds());
        await action.InvokeDelayed(1.Milliseconds(), 20.Milliseconds());
        await asyncAction.InvokeDelayed(1.Milliseconds(), 20.Milliseconds());

        Assert.Equal(4, calls);
        Assert.Equal(42, await func.InvokeDelayed(1.Milliseconds()));
        Assert.Equal(43, await asyncFunc.InvokeDelayed(1.Milliseconds()));
        Assert.Equal(42, await func.InvokeDelayed(1.Milliseconds(), 20.Milliseconds()));
        Assert.Equal(43, await asyncFunc.InvokeDelayed(1.Milliseconds(), 20.Milliseconds()));
    }

    [Fact]
    public async Task InvokeDelayed_Cancelled_DoesNotInvokeAndReturnsTheCancellationValue()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var cancelled = new CancellationToken(true);
        int calls = 0;
        Action action = () => calls++;
        Func<Task> asyncAction = () => { calls++; return Task.CompletedTask; };
        Func<int> func = () => { calls++; return 42; };
        Func<Task<int>> asyncFunc = () => { calls++; return Task.FromResult(43); };

        await action.InvokeDelayed(10.Milliseconds(), cancelled);
        await asyncAction.InvokeDelayed(10.Milliseconds(), cancelled);
        await action.InvokeDelayed(10.Milliseconds(), 20.Milliseconds(), cancelled);
        await asyncAction.InvokeDelayed(10.Milliseconds(), 20.Milliseconds(), cancelled);
        Assert.Equal(-1, await func.InvokeDelayed(10.Milliseconds(), cancelled, -1));
        Assert.Equal(-1, await asyncFunc.InvokeDelayed(10.Milliseconds(), cancelled, -1));
        Assert.Equal(-1, await func.InvokeDelayed(10.Milliseconds(), 20.Milliseconds(), cancelled, -1));
        Assert.Equal(-1, await asyncFunc.InvokeDelayed(10.Milliseconds(), 20.Milliseconds(), cancelled, -1));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ScheduleAction_WithTriggerFunction_RunsUntilTerminated()
    {
        var scheduler = new SchedulerService();
        int calls = 0;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var schedule = scheduler.ScheduleAction("countToThree", now =>
        {
            if (++calls < 3) return ScheduleStatus.WaitFor(1.Milliseconds());
            done.TrySetResult(true);
            return ScheduleStatus.Terminated;
        });

        Assert.Equal("countToThree", schedule.Name);
        Assert.Same(done.Task, await Task.WhenAny(done.Task, Task.Delay(5000)));
        await AppTime.WaitAsync(50.Milliseconds());
        Assert.Equal(3, calls);

        await scheduler.ClearAllSchedulesAndStop();
        GC.KeepAlive(schedule);
    }

    [Fact]
    public async Task ScheduleAction_CancelledToken_EndsTheSchedule()
    {
        var scheduler = new SchedulerService();
        using var cts = new CancellationTokenSource();
        int funcCalls = 0, actionCalls = 0, timedCalls = 0;

        var funcSchedule = scheduler.ScheduleAction("func", now => { Interlocked.Increment(ref funcCalls); return ScheduleStatus.WaitFor(1.Milliseconds()); }, cts.Token);
        var actionSchedule = scheduler.ScheduleAction("action", () => Interlocked.Increment(ref actionCalls), 1.Milliseconds(), cts.Token);
        var timedSchedule = scheduler.ScheduleAction("timed", now => { Assert.Equal(DateTimeKind.Utc, now.Kind); Interlocked.Increment(ref timedCalls); }, 1.Milliseconds(), cts.Token);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref funcCalls) > 1 && Volatile.Read(ref actionCalls) > 1 && Volatile.Read(ref timedCalls) > 1, 5000));

        cts.Cancel();
        await AppTime.WaitAsync(100.Milliseconds());
        int funcAfterCancel = Volatile.Read(ref funcCalls), actionAfterCancel = Volatile.Read(ref actionCalls), timedAfterCancel = Volatile.Read(ref timedCalls);
        await AppTime.WaitAsync(100.Milliseconds());

        Assert.Equal(funcAfterCancel, Volatile.Read(ref funcCalls));
        Assert.Equal(actionAfterCancel, Volatile.Read(ref actionCalls));
        Assert.Equal(timedAfterCancel, Volatile.Read(ref timedCalls));

        await scheduler.ClearAllSchedulesAndStop();
        GC.KeepAlive(funcSchedule);
        GC.KeepAlive(actionSchedule);
        GC.KeepAlive(timedSchedule);
    }

    [Fact]
    public void ScheduleForRecurringExecution_UsesTheSharedScheduler()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var cts = new CancellationTokenSource();
        int actionCalls = 0, timedCalls = 0;

        Action action = () => Interlocked.Increment(ref actionCalls);
        Action<DateTime> timedAction = now => Interlocked.Increment(ref timedCalls);
        var s1 = action.ScheduleForRecurringExecution("recurring", 10.Milliseconds(), cts.Token);
        var s2 = timedAction.ScheduleForRecurringExecution("recurringTimed", 10.Milliseconds(), cts.Token);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref actionCalls) >= 3 && Volatile.Read(ref timedCalls) >= 3, 5000));

        // The shared scheduler may serve other tests, so the schedules are only ended via the token.
        cts.Cancel();
        GC.KeepAlive(s1);
        GC.KeepAlive(s2);
    }

    [Fact]
    public async Task UnreferencedSchedule_IsDroppedAfterGarbageCollection()
    {
        var scheduler = new SchedulerService();
        int calls = 0;
        AddUnreferencedSchedule(scheduler, () => Interlocked.Increment(ref calls));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref calls) > 0, 5000));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await AppTime.WaitAsync(50.Milliseconds());
        int callsAfterCollect = Volatile.Read(ref calls);
        await AppTime.WaitAsync(100.Milliseconds());

        Assert.Equal(callsAfterCollect, Volatile.Read(ref calls));
        await scheduler.ClearAllSchedulesAndStop();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AddUnreferencedSchedule(SchedulerService scheduler, Action action)
    {
        scheduler.ScheduleAction("unreferenced", action, 1.Milliseconds());
    }
}

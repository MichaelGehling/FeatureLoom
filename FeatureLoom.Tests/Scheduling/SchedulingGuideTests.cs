using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Scheduling;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Scheduling/README.md.</summary>
public class SchedulingGuideTests
{
    [Fact]
    public async Task QuickStart_RecurringAndDelayed()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var cts = new CancellationTokenSource();

        int heartbeats = 0;
        Action heartbeat = () => Interlocked.Increment(ref heartbeats);
        ActionSchedule heartbeatSchedule = heartbeat.ScheduleForRecurringExecution("heartbeat", 10.Milliseconds(), cts.Token);

        bool greeted = false;
        Action greet = () => greeted = true;
        await greet.InvokeDelayed(20.Milliseconds());

        Assert.True(greeted);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref heartbeats) >= 2, 5000));
        cts.Cancel();
        GC.KeepAlive(heartbeatSchedule);
    }

    [Fact]
    public async Task RecurringActions_ScheduleActionOnAScheduler()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var cts = new CancellationTokenSource();
        var scheduler = new SchedulerService();

        int cleanups = 0;
        ActionSchedule cleanup = scheduler.ScheduleAction("cleanup", now => Interlocked.Increment(ref cleanups), 10.Milliseconds(), cts.Token);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref cleanups) >= 2, 5000));
        cts.Cancel();

        await scheduler.ClearAllSchedulesAndStop();
        GC.KeepAlive(cleanup);
    }

    [Fact]
    public async Task CustomSchedules_CountdownEndsWithTerminated()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var scheduler = new SchedulerService();
        var finished = new ManualResetEventSlim();

        int remaining = 3;
        var countdown = new ActionSchedule("countdown", now =>
        {
            if (--remaining == 0)
            {
                finished.Set();
                return ScheduleStatus.Terminated;
            }
            return ScheduleStatus.WaitFor(10.Milliseconds());
        });
        scheduler.AddSchedule(countdown);

        Assert.True(finished.Wait(5.Seconds()));
        Assert.Equal(0, remaining);
        await scheduler.ClearAllSchedulesAndStop();
        GC.KeepAlive(countdown);
    }

    [Fact]
    public async Task DelayedInvocation_ReturnsResultOrFallback()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var cancelledToken = new CancellationToken(true);

        Func<int> compute = () => 42;
        int result = await compute.InvokeDelayed(50.Milliseconds());
        int fallback = await compute.InvokeDelayed(50.Milliseconds(), cancelledToken, -1);

        Assert.Equal(42, result);
        Assert.Equal(-1, fallback);
    }
}

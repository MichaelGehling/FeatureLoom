using FeatureLoom.DependencyInversion;
using FeatureLoom.Helpers;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Time;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Time/README.md.</summary>
public class TimeGuideTests
{
    [Fact]
    public void QuickStart_MeasuresWaitsAndPollsATimeout()
    {
        using var testContext = TestHelper.PrepareTestContext();

        DateTime now = AppTime.Now;
        var timer = AppTime.TimeKeeper;
        AppTime.WaitPrecisely(5.Milliseconds());
        TimeSpan elapsed = timer.Elapsed;

        Assert.Equal(DateTimeKind.Utc, now.Kind);
        Assert.True(elapsed >= 5.Milliseconds());

        var timeout = new TimeFrame(50.Milliseconds());
        int polls = 0;
        while (!timeout.Elapsed()) polls++;
        Assert.True(polls > 0);
    }

    [Fact]
    public void ReadingTheTime_UnixAndCoarseTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        long unixMs = AppTime.Now.ToUnixTimeInMilliseconds();
        DateTime cheap = AppTime.CoarseNow;

        Assert.True(unixMs > new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToUnixTimeInMilliseconds());
        Assert.True((AppTime.Now - cheap).Duration() < 1.Seconds());
    }

    [Fact]
    public void TimeKeeper_MeasuresAndRestarts()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var timer = AppTime.TimeKeeper;
        AppTime.WaitPrecisely(2.Milliseconds());
        TimeSpan duration = timer.Elapsed;
        TimeSpan same = timer.LastElapsed;
        timer.Restart();

        Assert.Equal(duration, same);
        Assert.True(timer.LastElapsed == TimeSpan.Zero);
        Assert.True(timer.Elapsed < duration + 1.Seconds());
    }

    [Fact]
    public async Task Waiting_CancellableWaitReportsCompletionAndCancellation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var cts = new CancellationTokenSource();
        bool completed = await AppTime.WaitAsync(20.Milliseconds(), cts.Token);
        Assert.True(completed);

        cts.Cancel();
        Assert.False(await AppTime.WaitAsync(20.Milliseconds(), cts.Token));
        Assert.True(AppTime.Wait(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task TimeFrame_RelationsAndWaiting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(10.Seconds());
        var delayed = new TimeFrame(20.Milliseconds(), 5.Seconds());
        var start = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fixedFrame = new TimeFrame(start, end);

        Assert.False(frame.Elapsed());
        Assert.True(frame.Remaining() > 9.Seconds());
        Assert.True(frame.Overlaps(delayed));
        Assert.Equal(end, fixedFrame.utcStartTime);
        Assert.Equal(1.Days(), fixedFrame.Duration);

        await delayed.WaitForStartAsync();
        Assert.True(delayed.Started(AppTime.Now + 16.Milliseconds()));
        Assert.True(TimeFrame.Invalid.IsInvalid);
    }

    [Fact]
    public void Literals_AndHelpers()
    {
        using var testContext = TestHelper.PrepareTestContext();

        TimeSpan t = 1.Hours() + 30.Minutes() + 0.5.Seconds();
        TimeSpan half = t.Divide(2);
        bool close = 1.Seconds().Matches(1010.Milliseconds(), 20.Milliseconds());
        var a = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var b = a.AddDays(1);
        DateTime first = b.TheEarlierOne(a);

        Assert.Equal(new TimeSpan(0, 45, 0) + 250.Milliseconds(), half);
        Assert.True(close);
        Assert.Equal(a, first);
        Assert.Equal(365.Days(), 1.Years());
    }

    [Fact]
    public void ReplacingTheTimeSource_UsesTheLocalInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<IAppTime>.CreateLocalServiceInstance(new FixedAppTime(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(2024, AppTime.Now.Year);
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), AppTime.CoarseNow);
    }

    private sealed class FixedAppTime : IAppTime
    {
        private readonly DateTime now;
        public FixedAppTime(DateTime now) => this.now = now;

        public DateTime UnixTimeBase => new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public TimeSpan Elapsed => TimeSpan.Zero;
        public TimeKeeper TimeKeeper => new TimeKeeper(Elapsed);
        public TimeSpan CoarsePrecision => TimeSpan.Zero;
        public DateTime Now => now;
        public DateTime CoarseNow => now;
        public bool Wait(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken) => !cancellationToken.IsCancellationRequested;
        public Task<bool> WaitAsync(TimeSpan minTimeout, TimeSpan maxTimeout, CancellationToken cancellationToken) => Task.FromResult(!cancellationToken.IsCancellationRequested);
    }
}

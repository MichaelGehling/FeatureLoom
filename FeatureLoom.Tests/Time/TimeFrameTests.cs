using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using System;
using Xunit;

namespace FeatureLoom.Time;

public class TimeFrameTests
{
    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    // Waits are measured with the Stopwatch, frames with the system clock, whose resolution can be ~15.6 ms (e.g. .NET Framework).
    private static readonly TimeSpan ClockTolerance = 16.Milliseconds();

    [Fact]
    public void Overlaps_DetectsAllOverlapKinds()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var outer = new TimeFrame(T0, 10.Seconds());
        var inner = new TimeFrame(T0 + 2.Seconds(), 3.Seconds());
        var startOverlap = new TimeFrame(T0 - 5.Seconds(), 6.Seconds());
        var endOverlap = new TimeFrame(T0 + 9.Seconds(), 5.Seconds());
        var adjacent = new TimeFrame(T0 + 10.Seconds(), 5.Seconds());
        var before = new TimeFrame(T0 - 5.Seconds(), 2.Seconds());

        Assert.True(outer.Overlaps(inner));
        Assert.True(inner.Overlaps(outer));
        Assert.True(outer.Overlaps(outer));
        Assert.True(outer.Overlaps(startOverlap));
        Assert.True(startOverlap.Overlaps(outer));
        Assert.True(outer.Overlaps(endOverlap));
        Assert.True(endOverlap.Overlaps(outer));
        Assert.False(outer.Overlaps(adjacent));
        Assert.False(adjacent.Overlaps(outer));
        Assert.False(outer.Overlaps(before));
        Assert.False(TimeFrame.Invalid.Overlaps(outer));
    }

    [Fact]
    public void StartAndDuration_DefinesFrame()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(T0, 10.Seconds());

        Assert.Equal(T0, frame.utcStartTime);
        Assert.Equal(T0 + 10.Seconds(), frame.utcEndTime);
        Assert.Equal(10.Seconds(), frame.Duration);
        Assert.True(frame.IsValid);
        Assert.False(frame.Elapsed(T0 + 9.Seconds()));
        Assert.True(frame.Elapsed(T0 + 10.Seconds()));
        Assert.Equal(4.Seconds(), frame.Remaining(T0 + 6.Seconds()));
    }

    [Fact]
    public void NegativeDuration_EndsAtGivenTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(T0, -10.Seconds());

        Assert.Equal(T0 - 10.Seconds(), frame.utcStartTime);
        Assert.Equal(T0, frame.utcEndTime);
    }

    [Fact]
    public void ExtremeDurations_AreClampedInsteadOfOverflowing()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var maxFrame = new TimeFrame(T0, TimeSpan.MaxValue);
        Assert.Equal(DateTime.MaxValue, maxFrame.utcEndTime);
        Assert.True(maxFrame.IsValid);

        var minFrame = new TimeFrame(T0, TimeSpan.MinValue);
        Assert.Equal(T0, minFrame.utcEndTime);
        Assert.True(minFrame.utcStartTime < minFrame.utcEndTime);
        Assert.True(minFrame.IsValid);

        var delayed = new TimeFrame(TimeSpan.MaxValue, TimeSpan.MaxValue);
        Assert.Equal(DateTime.MaxValue, delayed.utcStartTime);
        Assert.Equal(DateTime.MaxValue, delayed.utcEndTime);
    }

    [Fact]
    public void DurationOnlyConstructor_ClampsNegativeExtremeBeforeEnd()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var maxFrame = new TimeFrame(TimeSpan.MaxValue);
        Assert.Equal(DateTime.MaxValue, maxFrame.utcEndTime);

        var minFrame = new TimeFrame(TimeSpan.MinValue);
        Assert.True(minFrame.utcStartTime < minFrame.utcEndTime);
        Assert.True(minFrame.IsValid);
    }

    [Fact]
    public void StartAndEnd_AreOrdered()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(T0 + 5.Seconds(), T0);

        Assert.Equal(T0, frame.utcStartTime);
        Assert.Equal(T0 + 5.Seconds(), frame.utcEndTime);
    }

    [Fact]
    public void RelationsBetweenFrames()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var outer = new TimeFrame(T0, 10.Seconds());
        var inner = new TimeFrame(T0 + 2.Seconds(), 3.Seconds());
        var overlapping = new TimeFrame(T0 + 8.Seconds(), 5.Seconds());
        var separate = new TimeFrame(T0 + 20.Seconds(), 1.Seconds());

        Assert.True(outer.Contains(inner));
        Assert.True(inner.IsWithin(outer));
        Assert.True(outer.Overlaps(overlapping));
        Assert.False(outer.Overlaps(separate));
        Assert.True(TimeFrame.Invalid.IsInvalid);
    }

    [Fact]
    public void StartRelatedQueries_UseGivenTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(T0, 10.Seconds());

        Assert.False(frame.Started(T0 - 1.Seconds()));
        Assert.True(frame.Started(T0));
        Assert.Equal(3.Seconds(), frame.TimeUntilStart(T0 - 3.Seconds()));
        Assert.Equal(-2.Seconds(), frame.TimeUntilStart(T0 + 2.Seconds()));
        Assert.Equal(4.Seconds(), frame.TimeSinceStart(T0 + 4.Seconds()));
        Assert.Equal(-6.Seconds(), frame.Remaining(T0 + 16.Seconds()));
    }

    [Fact]
    public void InvalidFrame_ReturnsNeutralValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var invalid = TimeFrame.Invalid;

        Assert.False(invalid.IsValid);
        Assert.True(invalid.IsZero);
        Assert.Equal(TimeSpan.Zero, invalid.Duration);
        Assert.Equal(TimeSpan.Zero, invalid.Remaining(T0));
        Assert.Equal(TimeSpan.Zero, invalid.TimeUntilStart(T0));
        Assert.Equal(TimeSpan.Zero, invalid.TimeSinceStart(T0));
        Assert.False(invalid.Contains(new TimeFrame(T0, 1.Seconds())));
        Assert.False(invalid.IsWithin(new TimeFrame(T0, 1.Seconds())));
    }

    [Fact]
    public void DelayAndDuration_StartsAfterDelay()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Frames of at least one second are based on AppTime.CoarseNow.
        var tolerance = AppTime.CoarsePrecision + ClockTolerance;
        var before = AppTime.Now - tolerance;
        var frame = new TimeFrame(1.Hours(), 10.Minutes());
        var after = AppTime.Now + tolerance;

        Assert.InRange(frame.utcStartTime, before + 1.Hours(), after + 1.Hours());
        Assert.Equal(10.Minutes(), frame.Duration);
        Assert.False(frame.Started());
        Assert.False(frame.Elapsed());

        var backwards = new TimeFrame(1.Hours(), -10.Minutes());
        Assert.InRange(backwards.utcEndTime, before + 1.Hours(), after + 1.Hours());
        Assert.Equal(10.Minutes(), backwards.Duration);
    }

    [Fact]
    public void DurationFromNow_ElapsesAfterDuration()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(30.Milliseconds());

        Assert.True(frame.Started());
        Assert.False(frame.Elapsed());
        Assert.Equal(DateTimeKind.Utc, frame.LastTimeSample.Kind);

        frame.WaitForEnd();

        Assert.True(frame.Elapsed(AppTime.Now + ClockTolerance));
        Assert.True(frame.Remaining() <= ClockTolerance);
    }

    [Fact]
    public async System.Threading.Tasks.Task WaitForStartAndEndAsync_WaitUntilTheFrameBoundaries()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var frame = new TimeFrame(20.Milliseconds(), 20.Milliseconds());

        await frame.WaitForStartAsync(precisely: true);
        Assert.True(frame.Started(AppTime.Now + ClockTolerance));

        await frame.WaitForEndAsync();
        Assert.True(frame.Elapsed(AppTime.Now + ClockTolerance));

        // Already reached: returns immediately.
        var tk = AppTime.TimeKeeper;
        await frame.WaitForEndAsync(AppTime.Now);
        frame.WaitForStart(AppTime.Now);
        Assert.True(tk.Elapsed < 1.Seconds());
    }
}

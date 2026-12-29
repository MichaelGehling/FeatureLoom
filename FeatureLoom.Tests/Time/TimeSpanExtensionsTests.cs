using FeatureLoom.Helpers;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Time;

public class TimeSpanExtensionsTests
{
    [Fact]
    public void Literals_MatchTimeSpanFactories()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(TimeSpan.FromDays(365 * 2), 2.Years());
        Assert.Equal(TimeSpan.FromDays(365 * 2), 2L.Years());
        Assert.Equal(TimeSpan.FromDays(365 / 2.0), 0.5.Years());
        Assert.Equal(TimeSpan.FromDays(3), 3.Days());
        Assert.Equal(TimeSpan.FromDays(3), 3L.Days());
        Assert.Equal(TimeSpan.FromHours(36), 1.5.Days());
        Assert.Equal(TimeSpan.FromHours(4), 4.Hours());
        Assert.Equal(TimeSpan.FromHours(4), 4L.Hours());
        Assert.Equal(TimeSpan.FromMinutes(90), 1.5.Hours());
        Assert.Equal(TimeSpan.FromMinutes(5), 5.Minutes());
        Assert.Equal(TimeSpan.FromMinutes(5), 5L.Minutes());
        Assert.Equal(TimeSpan.FromSeconds(30), 0.5.Minutes());
        Assert.Equal(TimeSpan.FromSeconds(6), 6.Seconds());
        Assert.Equal(TimeSpan.FromSeconds(6), 6L.Seconds());
        Assert.Equal(TimeSpan.FromMilliseconds(250), 0.25.Seconds());
        Assert.Equal(TimeSpan.FromMilliseconds(7), 7.Milliseconds());
        Assert.Equal(TimeSpan.FromMilliseconds(7), 7L.Milliseconds());
        Assert.Equal(TimeSpan.FromTicks(5_000), 0.5.Milliseconds());
        Assert.Equal(TimeSpan.FromTicks(42), 42L.Ticks());
    }

    [Fact]
    public void Literals_HandleLargeIntValuesWithoutIntOverflow()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(TimeSpan.FromMilliseconds(int.MaxValue), int.MaxValue.Milliseconds());
        Assert.Equal(TimeSpan.FromSeconds(int.MaxValue), int.MaxValue.Seconds());
        Assert.Equal(TimeSpan.FromDays(-1000), (-1000).Days());
    }

    [Fact]
    public void Arithmetic_MultiplyDivideAndMatch()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(30.Seconds(), 10.Seconds().Multiply(3));
        Assert.Equal(15.Seconds(), 10.Seconds().Multiply(1.5));
        Assert.Equal(2.5.Seconds(), 10.Seconds().Divide(4));
        Assert.Equal(4.Seconds(), 10.Seconds().Divide(2.5));
        // Divide by zero throws, but the type differs: on .NET Core TimeSpan's own Divide(double) takes precedence over the extension.
        Assert.ThrowsAny<ArithmeticException>(() => 10.Seconds().Divide(0));

        Assert.True(100.Milliseconds().Matches(105.Milliseconds(), 10.Milliseconds()));
        Assert.True(105.Milliseconds().Matches(100.Milliseconds(), 10.Milliseconds()));
        Assert.False(100.Milliseconds().Matches(110.Milliseconds(), 10.Milliseconds()));
    }

    [Fact]
    public void Wait_WaitsAtLeastTheGivenTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tk = AppTime.TimeKeeper;
        5.Milliseconds().Wait();
        Assert.True(tk.Elapsed >= 5.Milliseconds());

        tk = AppTime.TimeKeeper;
        20.Milliseconds().Wait(20.Milliseconds());
        Assert.True(tk.Elapsed >= 20.Milliseconds());

        tk = AppTime.TimeKeeper;
        Assert.True(5.Milliseconds().Wait(CancellationToken.None));
        Assert.True(5.Milliseconds().Wait(5.Milliseconds(), CancellationToken.None));
        Assert.True(tk.Elapsed >= 10.Milliseconds());
    }

    [Fact]
    public async Task WaitAsync_WaitsAtLeastTheGivenTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var tk = AppTime.TimeKeeper;
        await 5.Milliseconds().WaitAsync();
        await 20.Milliseconds().WaitAsync(20.Milliseconds());
        Assert.True(await 5.Milliseconds().WaitAsync(CancellationToken.None));
        Assert.True(await 5.Milliseconds().WaitAsync(5.Milliseconds(), CancellationToken.None));
        Assert.True(tk.Elapsed >= 35.Milliseconds());
    }

    [Fact]
    public async Task Wait_WithCancelledToken_ReturnsFalseImmediately()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var cancelled = new CancellationToken(true);

        var tk = AppTime.TimeKeeper;
        Assert.False(5.Seconds().Wait(cancelled));
        Assert.False(5.Seconds().Wait(1.Seconds(), cancelled));
        Assert.False(await 5.Seconds().WaitAsync(cancelled));
        Assert.False(await 5.Seconds().WaitAsync(1.Seconds(), cancelled));
        Assert.True(tk.Elapsed < 1.Seconds());
    }

    [Fact]
    public void AppTimeExtensions_LocalTimes()
    {
        using var testContext = TestHelper.PrepareTestContext();
        IAppTime appTime = new AppTimeService();

        Assert.Equal(DateTimeKind.Local, appTime.LocalNow().Kind);
        Assert.Equal(DateTimeKind.Local, appTime.LocalCoarseNow().Kind);
        Assert.True((appTime.LocalNow() - DateTime.Now).Duration() < 1.Seconds());
    }
}

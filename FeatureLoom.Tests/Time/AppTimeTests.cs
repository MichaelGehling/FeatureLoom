using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Threading;
using Xunit;

namespace FeatureLoom.Time
{
    public class AppTimeTests
    {
        [Fact]
        public void CoarseTimeIsInLimits()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True((DateTime.UtcNow - AppTime.CoarseNow).Duration() < 20.Milliseconds());
        }
        
        [Fact]
        public void WaitTimeIsCorrect()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var tk = AppTime.TimeKeeper;
            AppTime.WaitPrecisely(5.Milliseconds());            
            Assert.True(tk.Elapsed >= 5.Milliseconds());
            Assert.True(tk.LastElapsed < 8.Milliseconds());
            

            tk = AppTime.TimeKeeper;
            AppTime.WaitPrecisely(20.Milliseconds());            
            Assert.True(tk.Elapsed >= 20.Milliseconds());
            Assert.True(tk.LastElapsed < 25.Milliseconds());
        }

        [Fact]
        public void WaitAsyncTimeIsCorrect()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // Upper bounds are generous because async continuations depend on thread pool scheduling under load.
            var tk = AppTime.TimeKeeper;
            AppTime.WaitPreciselyAsync(5.Milliseconds()).WaitFor();
            Assert.True(tk.Elapsed > 5.Milliseconds());
            Assert.True(tk.LastElapsed < 20.Milliseconds());

            tk = AppTime.TimeKeeper;
            AppTime.WaitPreciselyAsync(20.Milliseconds()).WaitFor();
            Assert.True(tk.Elapsed > 20.Milliseconds());
            Assert.True(tk.LastElapsed < 40.Milliseconds());
        }

        [Fact]
        public void Wait_WithZeroTimeout_ReturnsTrueUnlessCancelled()
        {
            using var testContext = TestHelper.PrepareTestContext();
            IAppTime appTime = new AppTimeService();

            Assert.True(appTime.Wait(TimeSpan.Zero, CancellationToken.None));
            Assert.True(appTime.WaitAsync(TimeSpan.Zero, CancellationToken.None).WaitFor());
            Assert.False(appTime.Wait(TimeSpan.Zero, new CancellationToken(true)));
            Assert.False(appTime.WaitAsync(TimeSpan.Zero, new CancellationToken(true)).WaitFor());
        }

        [Fact]
        public void Wait_WithCancelledToken_ReturnsFalse()
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(20.Milliseconds());

            var tk = AppTime.TimeKeeper;
            bool completed = AppTime.Wait(5.Seconds(), cts.Token);

            Assert.False(completed);
            Assert.True(tk.Elapsed < 4.Seconds());
            Assert.True(AppTime.Wait(1.Milliseconds(), CancellationToken.None));
        }

        [Fact]
        public void TimeKeeper_OfSeparateServiceInstance_StartsAtZero()
        {
            using var testContext = TestHelper.PrepareTestContext();
            _ = AppTime.Elapsed;
            Thread.Sleep(100);

            // The time keeper of a service that is not the registered one must use the same clock as its own waits.
            var appTime = new AppTimeService();
            var tk = appTime.TimeKeeper;
            Assert.True(tk.Elapsed < 50.Milliseconds());

            tk = appTime.TimeKeeper;
            appTime.WaitPrecisely(10.Milliseconds());
            Assert.True(tk.Elapsed >= 10.Milliseconds());
        }

        [Fact]
        public void TimeKeeper_Restart_ResetsLastElapsed()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var tk = AppTime.TimeKeeper;
            Thread.Sleep(5);
            Assert.True(tk.Elapsed > TimeSpan.Zero);

            tk.Restart();

            Assert.Equal(TimeSpan.Zero, tk.LastElapsed);
            Assert.True(tk.Elapsed < 1.Seconds());
        }

        [Fact]
        public void TimeKeeper_RestartWithStartTime_MeasuresFromThatTime()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var tk = AppTime.TimeKeeper;

            tk.Restart(AppTime.Elapsed - 1.Seconds());

            Assert.Equal(TimeSpan.Zero, tk.LastElapsed);
            Assert.True(tk.Elapsed >= 1.Seconds());
        }

        [Fact]
        public void UnixTimeBase_IsUtcEpoch()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(DateTimeKind.Utc, AppTime.UnixTimeBase.Kind);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(0).UtcDateTime, AppTime.UnixTimeBase);
            Assert.Equal(AppTime.UnixTimeBase, AppTime.UnixTimeBase.ToUniversalTime());
        }

        [Fact]
        public void Now_IsUtc_AndCoarseNowFollowsIt()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var now = AppTime.Now;

            Assert.Equal(DateTimeKind.Utc, now.Kind);
            Assert.True((now - AppTime.CoarseNow).Duration() <= AppTime.CoarsePrecision);
            Assert.True((AppTime.Now - DateTime.UtcNow).Duration() < 1.Seconds());
        }

    }
}
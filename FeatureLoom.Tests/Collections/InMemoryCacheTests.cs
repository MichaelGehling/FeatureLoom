using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using FeatureLoom.Scheduling;
using FeatureLoom.Time;
using Xunit;

namespace FeatureLoom.Collections;

public class InMemoryCacheTests
{
    private static int SizeOfInt(int value) => sizeof(int);

    [Fact]
    public void Add_And_Contains_Works()
    {
        var cache = new InMemoryCache<string, int>(SizeOfInt);

        cache.Add("a", 1);
        Assert.True(cache.Contains("a"));

        cache.Add("b", 2);
        Assert.True(cache.Contains("b"));
        Assert.False(cache.Contains("c"));
    }

    [Fact]
    public void TryGet_Returns_Expected_Value_And_Updates_Stats()
    {
        var cache = new InMemoryCache<string, int>(SizeOfInt);
        cache.Add("x", 42);

        Assert.True(cache.TryGet("x", out int value));
        Assert.Equal(42, value);

        Assert.False(cache.TryGet("y", out _));
    }

    [Fact]
    public void Remove_Removes_Item()
    {
        var cache = new InMemoryCache<string, int>(SizeOfInt);
        cache.Add("a", 1);
        Assert.True(cache.Contains("a"));

        cache.Remove("a");
        Assert.False(cache.Contains("a"));
    }

    [Fact]
    public void TryGetInfo_Returns_Info_And_Updates_Stats()
    {
        var cache = new InMemoryCache<string, int>(SizeOfInt);
        cache.Add("info", 99, priorityFactor: 2.5f);

        Assert.True(cache.TryGetInfo("info", out var info));
        Assert.Equal("info", info.key);
        Assert.Equal(99, info.value);
        Assert.Equal(sizeof(int), info.size);
        Assert.True(info.accessCount > 0);
        Assert.Equal(2.5f, info.priorityFactor);
    }

    [Fact]
    public void Add_Updates_Existing_Item_And_Size()
    {
        var cache = new InMemoryCache<string, int>(SizeOfInt);
        cache.Add("dup", 1);
        cache.Add("dup", 2);

        Assert.True(cache.TryGet("dup", out int value));
        Assert.Equal(2, value);
    }

    [Fact]
    public async Task Evicts_Least_Valuable_When_OverCapacity()
    {
        var settings = new InMemoryCache<string, int>.CacheSettings
        {
            targetCacheSizeInByte = sizeof(int) * 2,
            cacheSizeMarginInByte = 0,
            maxUnusedTimeInSeconds = 1000,
            cleanUpPeriodeInSeconds = 1000
        };
        var cache = new InMemoryCache<string, int>(SizeOfInt, settings);

        cache.Add("a", 1);
        cache.Add("b", 2);
        cache.Add("c", 3); // Should trigger eviction

        // Wait for cleanup to complete (polling)
        int count = 0;
        for (int i = 0; i < 20; i++)
        {
            count = 0;
            if (cache.Contains("a")) count++;
            if (cache.Contains("b")) count++;
            if (cache.Contains("c")) count++;
            if (count == 2) break;
            await Task.Delay(10);
        }
        Assert.Equal(2, count); // Only two items should remain
    }

    [Fact]
    public async Task Evicts_Expired_Items_On_Cleanup()
    {
        var settings = new InMemoryCache<string, int>.CacheSettings
        {
            targetCacheSizeInByte = sizeof(int) * 10,
            cacheSizeMarginInByte = 0,
            maxUnusedTimeInSeconds = 0, // Expire immediately
            cleanUpPeriodeInSeconds = 1
        };
        var cache = new InMemoryCache<string, int>(SizeOfInt, settings);

        cache.Add("old", 1);
        await Task.Delay(50); // Ensure time passes
        await cache.StartCleanUp();        

        Assert.False(cache.Contains("old"));
    }

    [Fact]
    public async Task PriorityFactor_Affects_Eviction()
    {
        var settings = new InMemoryCache<string, int>.CacheSettings
        {
            targetCacheSizeInByte = sizeof(int) * 2,
            cacheSizeMarginInByte = 0,
            maxUnusedTimeInSeconds = 1000,
            cleanUpPeriodeInSeconds = 1000
        };
        var cache = new InMemoryCache<string, int>(SizeOfInt, settings);

        cache.Add("low", 1, priorityFactor: 0.1f);
        cache.Add("high", 2, priorityFactor: 10f);
        cache.Add("new", 3); // Should evict "low" due to low priority

        // Wait for cleanup to complete (polling)
        for (int i = 0; i < 20; i++)
        {
            bool lowPresent = cache.Contains("low");
            bool highPresent = cache.Contains("high");
            bool newPresent = cache.Contains("new");
            if (!lowPresent && highPresent && newPresent) break;
            await Task.Delay(10);
        }

        Assert.False(cache.Contains("low"));
        Assert.True(cache.Contains("high"));
        Assert.True(cache.Contains("new"));
    }

    [Fact]
    public async Task CleanUp_WhileConcurrentlyAdding_DoesNotThrow()
    {
        var settings = new InMemoryCache<int, int>.CacheSettings
        {
            targetCacheSizeInByte = 400,
            cacheSizeMarginInByte = 0
        };
        var cache = new InMemoryCache<int, int>(SizeOfInt, settings);
        for (int i = 0; i < 200; i++) cache.Add(i, i);

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 20000; i++) cache.Add(i % 1000, i);
        });
        // Before the snapshot fix, enumerating the live dictionary failed with "Collection was modified".
        for (int i = 0; i < 50 && !writer.IsCompleted; i++)
        {
            await cache.StartCleanUp();
        }
        await writer;
    }

    [Fact]
    public void Ctor_NullSizeCalculator_Throws()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Throws<ArgumentNullException>(() => new InMemoryCache<string, int>(null));
    }

    [Fact]
    public void Trigger_BeforeDueTime_DoesNotCleanUpAndSchedulesForDueTime()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var settings = new InMemoryCache<string, int>.CacheSettings() { targetCacheSizeInByte = 4, cacheSizeMarginInByte = 1000, cleanUpPeriodeInSeconds = 60 };
        var cache = new InMemoryCache<string, int>(SizeOfInt, settings);
        cache.Add("a", 1);
        cache.Add("b", 2);
        cache.Add("c", 3);

        DateTime now = AppTime.Now;
        var status = ((ISchedule)cache).Trigger(now);

        Assert.True(status.ExecutionTimeFrame.utcStartTime >= now + 30.Seconds());
        AppTime.Wait(50.Milliseconds());
        Assert.True(cache.Contains("a") && cache.Contains("b") && cache.Contains("c"));
    }

    [Fact]
    public void Trigger_AfterDueTime_CleansUpAndSchedulesNextPeriod()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var settings = new InMemoryCache<string, int>.CacheSettings() { targetCacheSizeInByte = 4, cacheSizeMarginInByte = 1000, cleanUpPeriodeInSeconds = 60 };
        var cache = new InMemoryCache<string, int>(SizeOfInt, settings);
        cache.Add("a", 1);
        cache.Add("b", 2);
        cache.Add("c", 3);

        DateTime later = AppTime.Now + 120.Seconds();
        var status = ((ISchedule)cache).Trigger(later);

        Assert.True(status.ExecutionTimeFrame.utcStartTime >= later + 59.Seconds());
        Assert.True(status.ExecutionTimeFrame.utcStartTime <= later + 61.Seconds());
        Assert.True(WaitUntil(() => CountContained(cache, "a", "b", "c") <= 1, 5.Seconds()));
    }

    [Fact]
    public void TryGetInfo_ReturnsInfoOrFalse()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var cache = new InMemoryCache<string, int>(SizeOfInt);
        Assert.Equal("InMemoryCache", cache.Name);
        Assert.NotNull(cache.Settings);
        Assert.False(cache.TryGetInfo("x", out _));

        cache.Add("x", 5, 2f);
        cache.TryGet("x", out _);
        Assert.True(cache.TryGetInfo("x", out var info));
        Assert.Equal("x", info.key);
        Assert.Equal(5, info.value);
        Assert.Equal(sizeof(int), info.size);
        Assert.Equal(2f, info.priorityFactor);
        Assert.True(info.accessCount >= 1);
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = AppTime.Now + timeout;
        while (!condition())
        {
            if (AppTime.Now > deadline) return false;
            AppTime.Wait(10.Milliseconds());
        }
        return true;
    }

    private static int CountContained(InMemoryCache<string, int> cache, params string[] keys)
    {
        int count = 0;
        foreach (var key in keys) if (cache.Contains(key)) count++;
        return count;
    }
}
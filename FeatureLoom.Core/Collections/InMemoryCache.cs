using FeatureLoom.Scheduling;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using FeatureLoom.Extensions;
using System.Data;

namespace FeatureLoom.Collections;

/// <summary>
/// Thread-safe, in-memory cache with size-based, time-based, and usage-based eviction.
/// 
/// This cache stores key-value pairs and automatically evicts items based on a hybrid policy
/// that considers least-recently-used (LRU), least-frequently-used (LFU), item size, and a user-defined priority factor.
/// Items that have not been accessed for a configurable maximum time are always evicted first.
/// The cache supports concurrent access with efficient read/write locking and periodic or on-demand cleanup.
/// 
/// Eviction is triggered when the total cache size exceeds the configured target plus margin, or on schedule.
/// The eviction rating formula is tunable and combines access frequency, recency, item size, and priority.
/// </summary>
/// <remarks>
/// Periodic cleanup only happens if the cache is added to a scheduler, e.g.
/// <c>Service&lt;SchedulerService&gt;.Instance.AddSchedule(cache)</c> (held weakly). Without it, cleanup runs only when the size limit is exceeded
/// or <see cref="StartCleanUp"/> is called.
/// </remarks>
public sealed class InMemoryCache<K,V> : ISchedule
{
    /// <summary>
    /// A snapshot of a cached item and its usage statistics, as returned by <see cref="TryGetInfo"/>.
    /// </summary>
    public readonly struct CacheItemInfo
    {
        /// <summary>The key of the item.</summary>
        public readonly K key;
        /// <summary>The cached value.</summary>
        public readonly V value;

        /// <summary>The size of the value in bytes, as calculated by the size function passed to the cache.</summary>
        public readonly int size;
        /// <summary>The time (UTC) the item was first added.</summary>
        public readonly DateTime creationTime;
        /// <summary>The time (UTC) of the last access or update.</summary>
        public readonly DateTime lastAccessTime;
        /// <summary>The number of read accesses (<see cref="TryGet"/>/<see cref="TryGetInfo"/>).</summary>
        public readonly int accessCount;
        /// <summary>The user-defined priority factor; higher values make eviction less likely.</summary>
        public readonly float priorityFactor;

        /// <summary>Creates a new item info snapshot.</summary>
        public CacheItemInfo(K key, V value, int size, DateTime creationTime, DateTime lastAccessTime, int accessCount, float priorityFactor)
        {
            this.key = key;
            this.value = value;
            this.size = size;
            this.creationTime = creationTime;
            this.lastAccessTime = lastAccessTime;
            this.accessCount = accessCount;
            this.priorityFactor = priorityFactor;
        }
    }

    class CacheItem
    {
        public K key;
        public V value;

        public int size;
        public DateTime creationTime;
        public DateTime lastAccessTime;
        public int accessCount;
        public float priorityFactor;

        public CacheItemInfo Info => new CacheItemInfo(            
            key,
            value,
            size,
            creationTime,
            lastAccessTime,
            accessCount,
            priorityFactor
        );
    }

    /// <summary>
    /// Configuration of an <see cref="InMemoryCache{K, V}"/>. Changes take effect with the next add or cleanup.
    /// </summary>
    public class CacheSettings
    {
        /// <summary>The total size (in bytes) the cache is reduced to by a cleanup. Default: 1 MB.</summary>
        public int targetCacheSizeInByte = 1024 * 1024;
        /// <summary>The size (in bytes) the cache may exceed <see cref="targetCacheSizeInByte"/> before an add triggers a cleanup. Default: 0.5 MB.</summary>
        public int cacheSizeMarginInByte = (1024 * 1024) / 2;
        /// <summary>Items not accessed for longer than this are always evicted by the next cleanup. Default: 24 hours.</summary>
        public int maxUnusedTimeInSeconds = 60 * 60 * 24;
        /// <summary>The interval of the periodic cleanup if the cache is added to a scheduler. Default: 60 seconds.</summary>
        public int cleanUpPeriodeInSeconds = 60;
    }

    CacheSettings settings;
    Func<V, int> calculateSize;
    Dictionary<K, CacheItem> storage = new Dictionary<K, CacheItem>();
    MicroLock storageLock = new MicroLock();
    long totalSize = 0;
    MicroLock cleanUpLock = new MicroLock();
    DateTime lastCleanUp = AppTime.CoarseNow;

    /// <summary>The settings of this cache.</summary>
    public CacheSettings Settings => settings;

    /// <summary>The schedule name (<see cref="ISchedule.Name"/>).</summary>
    public string Name => "InMemoryCache";

    /// <summary>
    /// Creates a new cache.
    /// </summary>
    /// <param name="calculateSize">Calculates the (approximate) size of a value in bytes; used for the size-based eviction.</param>
    /// <param name="settings">The cache settings; if null, default settings are used.</param>
    public InMemoryCache(Func<V, int> calculateSize, CacheSettings settings = null)
    {
        this.calculateSize = calculateSize ?? throw new ArgumentNullException(nameof(calculateSize));
        this.settings = settings ?? new CacheSettings();
    }

    /// <summary>
    /// Checks if the cache contains an item with the specified key.
    /// </summary>
    /// <param name="key">The key to check for existence.</param>
    /// <returns>True if the key exists in the cache; otherwise, false.</returns>
    public bool Contains(K key)
    {
        using (storageLock.LockReadOnly())
        {
            return storage.ContainsKey(key);
        }
    }

    /// <summary>
    /// Adds a new item to the cache or updates an existing one.
    /// Triggers cleanup if the cache size exceeds the configured target plus margin.
    /// </summary>
    /// <param name="key">The key of the item to add or update.</param>
    /// <param name="value">The value to cache.</param>
    /// <param name="priorityFactor">A user-defined factor to influence eviction priority (default: 1).</param>
    public void Add(K key, V value, float priorityFactor = 1)
    {
        int newSize = calculateSize(value);

        using (storageLock.Lock())
        {
            DateTime now = AppTime.CoarseNow;

            CacheItem item = storage.GetOrCreate(key, init => new CacheItem()
            {
                key = init.key,
                value = init.value,
                size = init.newSize,
                creationTime = init.now,
                lastAccessTime = init.now,
                accessCount = 0,
                priorityFactor = init.priorityFactor
            }, (key, value, newSize, now, priorityFactor), out bool existed);

            if (!existed)
            {                                        
                totalSize += item.size;
            }
            else
            {
                int oldSize = item.size;                    

                item.value = value;
                item.size = newSize;
                item.lastAccessTime = now;
                item.priorityFactor = priorityFactor;

                totalSize += newSize - oldSize;
            }
        }

        if (totalSize > settings.targetCacheSizeInByte + settings.cacheSizeMarginInByte) _ = StartCleanUp();
    }

    /// <summary>
    /// Removes the item with the specified key from the cache, if it exists.
    /// </summary>
    /// <param name="key">The key of the item to remove.</param>
    public void Remove(K key)
    {
        using(storageLock.Lock())
        {
            if (storage.TryGetValue(key, out CacheItem item))
            {
                storage.Remove(key);
                totalSize -= item.size;
            }
        }
    }

    /// <summary>
    /// Attempts to retrieve the value associated with the specified key.
    /// Updates the item's last access time and access count if found.
    /// </summary>
    /// <param name="key">The key of the item to retrieve.</param>
    /// <param name="value">The value associated with the key, if found.</param>
    /// <returns>True if the item was found; otherwise, false.</returns>
    public bool TryGet(K key, out V value)
    {
        using(storageLock.LockReadOnly())
        {
            if (storage.TryGetValue(key, out var item))
            {
                // Only a shared (read-only) lock is held, so concurrent readers may update the same item.
                item.lastAccessTime = AppTime.CoarseNow;
                Interlocked.Increment(ref item.accessCount);
                value = item.value;
                return true;
            }
            else
            {
                value = default;
                return false;
            }                
        }
    }

    /// <summary>
    /// Attempts to retrieve detailed information about the item with the specified key.
    /// Updates the item's last access time and access count if found.
    /// </summary>
    /// <param name="key">The key of the item to retrieve info for.</param>
    /// <param name="info">The detailed info about the item, if found.</param>
    /// <returns>True if the item was found; otherwise, false.</returns>
    public bool TryGetInfo(K key, out CacheItemInfo info)
    {
        using (storageLock.LockReadOnly())
        {
            if (storage.TryGetValue(key, out var item))
            {
                item.lastAccessTime = AppTime.CoarseNow;
                Interlocked.Increment(ref item.accessCount);
                info = item.Info;
                return true;
            }
            else
            {
                info = default;
                return false;
            }
        }
    }

    /// <summary>
    /// Starts the cleanup process to evict items from the cache based on the eviction policy.
    /// Only one cleanup can run at a time.
    /// </summary>
    public Task StartCleanUp()
    {
        if (!cleanUpLock.TryLock(out var lockHandle)) return Task.CompletedTask;
         
        return Task.Run(() =>
        {
            using (lockHandle)
            {
                DateTime now = AppTime.CoarseNow;
                lastCleanUp = now;

                CacheItem[] items;
                using (storageLock.LockReadOnly())
                {
                    // Snapshot, because the dictionary may be modified while the items are evaluated outside the lock.
                    items = storage.Values.ToArray();
                }

                var orderedItems = items.OrderBy(item =>
                {
                    DateTime now = AppTime.CoarseNow;
                    if ((now - item.lastAccessTime).TotalSeconds > settings.maxUnusedTimeInSeconds)
                        return double.MinValue; // Expired: evict first

                    const double ACCESS_WEIGHT = 0.4;
                    const double RECENCY_WEIGHT = 0.4;
                    const double SIZE_WEIGHT = 0.1;
                    const double PRIORITY_WEIGHT = 0.1;
                    const double EPSILON = 1.0;

                    double normalizedAccess = Math.Log(item.accessCount + 1);
                    double normalizedRecency = 1.0 / ((now - item.lastAccessTime).TotalSeconds + EPSILON);
                    double normalizedSize = 1.0 / (item.size + EPSILON);
                    double normalizedPriority = item.priorityFactor;

                    double rating =
                        ACCESS_WEIGHT * normalizedAccess +
                        RECENCY_WEIGHT * normalizedRecency +
                        SIZE_WEIGHT * normalizedSize +
                        PRIORITY_WEIGHT * normalizedPriority;

                    return rating;
                });

                foreach (var item in orderedItems)
                {
                    if (totalSize > settings.targetCacheSizeInByte ||
                        (now - item.lastAccessTime).TotalSeconds > settings.maxUnusedTimeInSeconds)
                    {
                        RemoveIfUnchanged(item);
                    }
                    else break;
                }
            }
        });
    }

    // The cleanup works on a snapshot: an item removed and re-added in the meantime is a new instance and must not be evicted.
    void RemoveIfUnchanged(CacheItem item)
    {
        using (storageLock.Lock())
        {
            if (storage.TryGetValue(item.key, out CacheItem current) && ReferenceEquals(current, item))
            {
                storage.Remove(item.key);
                totalSize -= item.size;
            }
        }
    }

    /// <summary>
    /// Called by the scheduler to trigger periodic cleanup based on the configured schedule.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <returns>The time frame for the next trigger: from the next due time to one second later.</returns>
    ScheduleStatus ISchedule.Trigger(DateTime now)
    {
        TimeSpan period = settings.cleanUpPeriodeInSeconds.Seconds();
        DateTime dueTime = lastCleanUp + period;
        // A tolerance of one second avoids an extra trigger shortly before the due time.
        if (dueTime - now < 1.Seconds())
        {
            _ = StartCleanUp();
            // lastCleanUp is updated asynchronously by the cleanup task, so the next due time is based on now.
            dueTime = now + period;
        }
        return new ScheduleStatus(dueTime, dueTime + 1.Seconds());
    }
}

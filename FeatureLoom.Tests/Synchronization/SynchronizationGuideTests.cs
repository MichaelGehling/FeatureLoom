using FeatureLoom.Diagnostics;
using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow;
using FeatureLoom.Time;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Compiles and runs the code of FeatureLoom.Core/Synchronization/README.md.
    /// </summary>
    public class SynchronizationGuideTests
    {
        [Fact]
        public async Task QuickStart_LocksAndAwaiting()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new FeatureLock();
            int counter = 0;
            using (myLock.Lock()) counter++;
            using (await myLock.LockAsync())
            {
                await Task.Delay(1).ConfiguredAwait();
                counter++;
            }
            using (myLock.LockReadOnly()) Assert.Equal(2, counter);

            var fastLock = new MicroLock();
            var items = new List<int>();
            using (fastLock.Lock()) items.Add(counter);

            Assert.Equal(new[] { 2 }, items);
            Assert.False(myLock.IsLocked);
            Assert.False(TestHelper.HasAnyLogError());
        }

        [Fact]
        public async Task FeatureLock_TryLockAndTimeout()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new FeatureLock();
            using (myLock.Lock())
            {
                bool acquired = await Task.Run(() =>
                {
                    if (!myLock.TryLock(out var handle)) return false;
                    handle.Dispose();
                    return true;
                });
                Assert.False(acquired);

                bool acquiredWithTimeout = await Task.Run(() =>
                {
                    if (!myLock.TryLock(20.Milliseconds(), out var handle)) return false;
                    handle.Dispose();
                    return true;
                });
                Assert.False(acquiredWithTimeout);
            }

            Assert.True(myLock.TryLock(out var lockHandle));
            using (lockHandle)
            {
                Assert.True(myLock.IsWriteLocked);
            }

            var attempt = await myLock.TryLockAsync(100.Milliseconds());
            Assert.True(attempt.Succeeded(out var asyncHandle));
            using (asyncHandle)
            {
                Assert.True(myLock.IsLocked);
            }
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void FeatureLock_ParallelReadersAndUpgrade()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new FeatureLock();
            var reader = myLock.LockReadOnly();
            try
            {
                Assert.True(myLock.TryLockReadOnly(out var secondReader));
                Assert.Equal(2, myLock.CountParallelReadLocks);
                secondReader.Dispose();

                Assert.True(reader.UpgradeToWriteMode());
                Assert.True(myLock.IsWriteLocked);
                Assert.True(reader.TryDowngradeToReadOnlyMode());
                Assert.True(myLock.IsReadOnlyLocked);
            }
            finally
            {
                reader.Dispose();
            }
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public async Task FeatureLock_ReentrancyAndObjectLocks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new FeatureLock();
            int depth = 0;
            using (await myLock.LockReentrantAsync())
            {
                depth++;
                await InnerAsync();
            }
            Assert.Equal(2, depth);
            Assert.False(myLock.IsLocked);

            async Task InnerAsync()
            {
                using (await myLock.LockReentrantAsync())
                {
                    await Task.Yield();
                    depth++;
                }
            }

            var document = new object();
            Assert.Same(FeatureLock.GetLockFor(document), FeatureLock.GetLockFor(document));
            using (FeatureLock.GetLockFor(document).Lock())
            {
                Assert.True(FeatureLock.GetLockFor(document).IsLocked);
            }

            var fairLock = new FeatureLock(FeatureLock.FairnessSettings);
            using (fairLock.Lock(prioritized: true)) Assert.True(fairLock.IsLocked);
        }

        [Fact]
        public async Task LockedObjects()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var names = new FeatureLocked<List<string>>(new List<string>());
            names.UseLocked(list => list.Add("Ann"));
            using (names.UseWriteLocked(out var list)) list.Add("Bob");
            await names.UseLockedAsync(async list =>
            {
                await Task.Yield();
                list.Add("Cid");
            });
            int count = names.UseReadLocked(list => list.Count);
            Assert.Equal(3, count);

            var cache = new MicroLocked<Dictionary<string, int>>(() => new Dictionary<string, int>());
            cache.UseLocked(dict => dict["a"] = 1);
            Assert.Equal(1, cache.UseReadLocked(dict => dict["a"]));
        }

        private class Counter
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

        [Fact]
        public void MicroValueLock_AsField()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var counter = new Counter();
            Parallel.For(0, 1000, _ => counter.Increment());
            Assert.Equal(1000, counter.Count);
        }

        [Fact]
        public async Task AsyncManualResetEvent_SignalsSyncAndAsyncWaiters()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var ready = new AsyncManualResetEvent(false);
            var stateChanges = new QueueReceiver<bool>();
            ready.ConnectTo(stateChanges);

            Task<bool> asyncWaiter = ready.WaitAsync(5.Seconds());
            Task<bool> syncWaiter = Task.Run(() => ready.Wait(5.Seconds()));
            Assert.False(asyncWaiter.IsCompleted);

            Assert.True(ready.Set());
            Assert.False(ready.Set());
            Assert.True(await asyncWaiter);
            Assert.True(await syncWaiter);

            Assert.True(ready.Reset());
            Assert.False(await ready.WaitAsync(10.Milliseconds()));

            Assert.Equal(new[] { true, false }, stateChanges.ReceiveAll().ToArray());
        }

        [Fact]
        public async Task AsyncWaitHandles_CombineEventsAndTasks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var download = new TaskCompletionSource<bool>();
            IAsyncWaitHandle downloadDone = AsyncWaitHandle.FromTask(download.Task);
            var cancelClicked = new AsyncManualResetEvent();

            Task<int> first = AsyncWaitHandle.WaitAnyAsync(5.Seconds(), downloadDone, cancelClicked);
            cancelClicked.Set();
            Assert.Equal(1, await first);

            download.SetResult(true);
            Assert.True(await AsyncWaitHandle.WaitAllAsync(5.Seconds(), downloadDone, cancelClicked));

            var trigger = new AsyncManualResetEvent();
            int calls = 0;
            Task handler = trigger.OnEvent(() => calls++);
            trigger.Set();
            Assert.True(await handler.TryWaitAsync(5.Seconds()));
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task TaskHelpers()
        {
            using var testContext = TestHelper.PrepareTestContext();

            await Task.Delay(1).ConfiguredAwait();
            Assert.False(AwaitConfig.ContinueOnCapturedContextByDefault);

            int result = Task.Run(() => 42).WaitFor();
            Assert.Equal(42, result);

            var slow = Task.Delay(10.Seconds());
            Assert.False(slow.WaitFor(10.Milliseconds()));
            Assert.False(await slow.TryWaitAsync(10.Milliseconds()));

            var failing = Task.FromException(new InvalidOperationException("broken"));
            Assert.Throws<InvalidOperationException>(() => failing.WaitFor());
            Assert.False(await failing.TryWaitAsync());
        }

        [Fact]
        public void SingleThreadSynchronizationContext_RunsWorkOnOneThread()
        {
            using var testContext = TestHelper.PrepareTestContext();

            using var context = new SingleThreadSynchronizationContext();
            var threadIds = new ConcurrentQueue<int>();
            var done = new ManualResetEventSlim();
            context.Post(async _ =>
            {
                threadIds.Enqueue(Environment.CurrentManagedThreadId);
                await Task.Delay(10);
                threadIds.Enqueue(Environment.CurrentManagedThreadId);
                done.Set();
            }, null);
            Assert.True(done.Wait(5.Seconds()));
            Assert.All(threadIds, id => Assert.Equal(context.Thread.ManagedThreadId, id));

            int value = 0;
            context.Send(_ =>
            {
                using (SynchronizationContext.Current.Suspend())
                {
                    // Without Suspend, this blocks forever: the continuation is queued to this blocked thread.
                    value = DelayedValueAsync().WaitFor();
                }
            }, null);
            Assert.Equal(7, value);

            static async Task<int> DelayedValueAsync()
            {
                await Task.Delay(10);
                return 7;
            }
        }

        [Fact]
        public void SingleThreadSynchronizationContext_Watchdog()
        {
            using var testContext = TestHelper.PrepareTestContext();

            using var context = new SingleThreadSynchronizationContext();
            var stalled = new ManualResetEventSlim();
            context.EnableWatchdog(e =>
            {
                if (e.State == SingleThreadSynchronizationContext.StallState.Stalled) stalled.Set();
            }, stallThreshold: 100.Milliseconds(), checkInterval: 20.Milliseconds());

            context.Post(_ => stalled.Wait(5.Seconds()), null);
            Assert.True(stalled.Wait(5.Seconds()));
        }

        [Fact]
        public void SharedData_AccessAndNotifications()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var settings = new SharedData<int>(1);
            var notifications = new QueueReceiver<SharedDataUpdateNotification>();
            settings.UpdateNotifications.ConnectTo(notifications);

            using (var access = settings.GetWriteAccess(5))
            {
                access.SetValue(access.Value + 1);
            }
            settings.WithWriteAccess(access =>
            {
                access.SetValue(10);
                access.SuppressPublishUpdate();
            });
            using (var access = settings.GetReadAccess())
            {
                Assert.Equal(10, access.Value);
            }

            var received = notifications.ReceiveAll().ToArray();
            Assert.Single(received);
            Assert.Equal(5, received[0].originatorId);
            Assert.Same(settings, received[0].sharedData);
        }

        [Fact]
        public void DistributedData_KeepsInstancesInSync()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var nodeA = new DistributedData<string>("config/theme");
            var nodeB = new DistributedData<string>("config/theme");
            nodeA.UpdateSender.ConnectTo(nodeB.UpdateReceiver);
            nodeB.UpdateSender.ConnectTo(nodeA.UpdateReceiver);

            nodeA.Data.WithWriteAccess(access => access.SetValue("dark"));
            nodeB.Data.WithReadAccess(access => Assert.Equal("dark", access.Value));

            nodeB.Data.WithWriteAccess(access => access.SetValue("light"));
            nodeA.Data.WithReadAccess(access => Assert.Equal("light", access.Value));
            Assert.Equal(nodeA.Timestamp, nodeB.Timestamp);
        }

        [Fact]
        public void LockOrderDeadlockResolver_ResolvesInverseLockOrder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var lockA = new FeatureLock();
            var lockB = new FeatureLock();
            using var bothHoldFirstLock = new Barrier(2);

            void LockBoth(FeatureLock first, FeatureLock second)
            {
                using (first.LockWithLockOrderDeadlockResolution())
                {
                    bothHoldFirstLock.SignalAndWait();
                    using (second.LockWithLockOrderDeadlockResolution())
                    {
                        // Protected work.
                    }
                }
            }

            var thread1 = new Thread(() => LockBoth(lockA, lockB));
            var thread2 = new Thread(() => LockBoth(lockB, lockA));
            thread1.Start();
            thread2.Start();
            Assert.True(thread1.Join(5.Seconds()));
            Assert.True(thread2.Join(5.Seconds()));
        }
    }
}

using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization
{
    public class FeatureLockTests
    {
        [Fact]
        public async Task AsyncWaiters_complete_even_if_lock_is_unreferenced_and_GC_runs()
        {
            var tasks = StartUnreferencedLockContention(20);
            using var cts = new CancellationTokenSource();
            var gcTask = Task.Run(() => { while (!cts.IsCancellationRequested) { GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(1); } });
            var all = Task.WhenAll(tasks);
            var finished = await Task.WhenAny(all, Task.Delay(10000));
            cts.Cancel();
            await gcTask;
            Assert.Same(all, finished);
        }

        [Fact]
        public async Task Lock_becomes_collectable_after_waiters_completed()
        {
            var weakLock = await RunContentionAndReturnWeakRef();
            await Task.Delay(100);
            for (int i = 0; i < 10 && weakLock.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20);
            }
            Assert.False(weakLock.IsAlive);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static Task[] StartUnreferencedLockContention(int waiters)
        {
            var myLock = new FeatureLock();
            var tasks = new Task[waiters + 1];
            var holder = myLock.Lock();
            for (int i = 0; i < waiters; i++)
            {
                tasks[i] = Task.Run(async () => { using (await myLock.LockAsync()) { await Task.Yield(); } });
            }
            tasks[waiters] = Task.Run(async () => { await Task.Delay(50); holder.Exit(); });
            return tasks;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static async Task<WeakReference> RunContentionAndReturnWeakRef()
        {
            var tasks = StartUnreferencedLockContentionWithRef(5, out var weakLock);
            await Task.WhenAll(tasks);
            return weakLock;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static Task[] StartUnreferencedLockContentionWithRef(int waiters, out WeakReference weakLock)
        {
            var myLock = new FeatureLock();
            weakLock = new WeakReference(myLock);
            var tasks = new Task[waiters + 1];
            var holder = myLock.Lock();
            for (int i = 0; i < waiters; i++)
            {
                tasks[i] = Task.Run(async () => { using (await myLock.LockAsync()) { await Task.Yield(); } });
            }
            tasks[waiters] = Task.Run(async () => { await Task.Delay(50); holder.Exit(); });
            return tasks;
        }

        [Fact]
        public void LockAttemptBlocksWhileLockInUse()
        {
            var myLock = new FeatureLock();
            bool secondLockEntered = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Task task;
            using (myLock.Lock())
            {
                Assert.False(myLock.TryLock(out var writeLock));
                Assert.False(writeLock.IsActive);

                task = Task.Run(() =>
                {
                    waiter.Set();
                    using (myLock.Lock())
                    {
                        secondLockEntered = true;
                    }
                });
                waiter.Wait();
                Thread.Sleep(10);
                Assert.False(secondLockEntered);
            }
            task.WaitFor();
            Assert.True(secondLockEntered);
            Assert.True(myLock.TryLock(out _));
        }

        [Fact]
        public async Task LockAttemptBlocksWhileLockInUseAsync()
        {
            var myLock = new FeatureLock();
            bool secondLockEntered = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Task task;
            using (await myLock.LockAsync())
            {
                task = Task.Run(async () =>
                 {
                     waiter.Set();
                     using (await myLock.LockAsync())
                     {
                         secondLockEntered = true;
                     }
                 });
                waiter.Wait();
                Thread.Sleep(10);
                Assert.False(secondLockEntered);
            }
            task.WaitFor();
            Assert.True(secondLockEntered);
        }

        [Fact]
        public void ReadLockAttemptBlocksWhileLockInWriteUse()
        {
            var myLock = new FeatureLock();
            bool secondLockEntered = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Task task;
            using (myLock.Lock())
            {
                Assert.False(myLock.TryLockReadOnly(out _));

                task = Task.Run(() =>
                {
                    waiter.Set();
                    using (myLock.LockReadOnly())
                    {
                        secondLockEntered = true;
                    }
                });
                waiter.Wait();
                Thread.Sleep(10);
                Assert.False(secondLockEntered);
            }
            task.WaitFor();
            Assert.True(secondLockEntered);
            Assert.True(myLock.TryLockReadOnly(out _));
        }

        [Fact]
        public async Task ReadLockAttemptBlocksWhileLockInWriteUseAsync()
        {
            var myLock = new FeatureLock();
            bool secondLockEntered = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Task task;
            using (await myLock.LockAsync())
            {
                task = Task.Run(async () =>
                {
                    waiter.Set();
                    using (await myLock.LockReadOnlyAsync())
                    {
                        secondLockEntered = true;
                    }
                });
                waiter.Wait();
                Thread.Sleep(10);
                Assert.False(secondLockEntered);
            }
            task.WaitFor();
            Assert.True(secondLockEntered);
        }

        [Fact]
        public void ReadLockEntersWhileLockInReadUse()
        {
            var myLock = new FeatureLock();
            bool secondLockEntered = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Task task;
            using (myLock.LockReadOnly())
            {
                Assert.True(myLock.TryLockReadOnly(out var readLock));
                readLock.Exit();

                task = Task.Run(() =>
                {
                    using (myLock.LockReadOnly())
                    {
                        secondLockEntered = true;
                        waiter.Set();
                    }
                });
                waiter.Wait(1000);
                Assert.True(secondLockEntered);
            }
        }

        [Fact]
        public async Task ReadLockEntersWhileLockInReadUseAsync()
        {
            var myLock = new FeatureLock();
            bool secondLockEntered = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Task task;
            using (await myLock.LockReadOnlyAsync())
            {
                task = Task.Run(async () =>
                {
                    waiter.Set();
                    using (await myLock.LockReadOnlyAsync())
                    {
                        secondLockEntered = true;
                    }
                });
                waiter.Wait();
                Thread.Sleep(10);
                Assert.True(secondLockEntered);
            }
        }

        [Fact]
        public async Task CanTryLockAsync()
        {
            FeatureLock myLock = new FeatureLock();

            using (myLock.Lock())
            {
                Assert.False((await myLock.TryLockAsync(10.Milliseconds())).Succeeded(out var notAcquiredLock));
                Assert.False(notAcquiredLock.IsActive);
            }

            Assert.True((await myLock.TryLockAsync(10.Milliseconds())).Succeeded(out var acquiredLock));
            Assert.True(acquiredLock.IsActive);
            acquiredLock.Exit();
        }

        [Fact]
        public async Task CanTryLockReentrantAsync()
        {
            FeatureLock myLock = new FeatureLock();

            if ((await myLock.TryLockReentrantAsync(TimeSpan.Zero)).Succeeded(out var outerLock))
                using (outerLock)
                {
                    Assert.True(outerLock.IsActive);
                    Assert.True((await myLock.TryLockReentrantAsync(TimeSpan.Zero)).Succeeded(out var innerLock));
                    Assert.True(innerLock.IsActive);
                    Assert.True(myLock.IsWriteLocked);
                    innerLock.Exit();
                    Assert.True(myLock.IsWriteLocked);
                }
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.HasValidReentrancyContext);
        }

        [Fact]
        public async Task CanLockReentrantAsync()
        {
            FeatureLock myLock = new FeatureLock();

            using (var outerLockHandle = await myLock.LockReentrantAsync())
            {
                Assert.True(outerLockHandle.IsActive);
                using (var innerLockHandle = await myLock.LockReentrantAsync())
                {
                    Assert.True(innerLockHandle.IsActive);
                    Assert.True(myLock.IsWriteLocked);
                }
                Assert.True(myLock.IsWriteLocked);
            }
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.HasValidReentrancyContext);
        }

        [Fact]
        public async Task CanTryLockReadOnlyReentrantAsync()
        {
            FeatureLock myLock = new FeatureLock();

            if ((await myLock.TryLockReentrantReadOnlyAsync(TimeSpan.Zero)).Succeeded(out var outerLock))
                using (outerLock)
                {
                    Assert.True(outerLock.IsActive);
                    Assert.True((await myLock.TryLockReentrantReadOnlyAsync(TimeSpan.Zero)).Succeeded(out var innerLock));
                    Assert.True(innerLock.IsActive);
                    Assert.True(myLock.IsReadOnlyLocked);
                    innerLock.Exit();
                    Assert.True(myLock.IsReadOnlyLocked);

                    Assert.True((await myLock.TryLockReentrantAsync(TimeSpan.Zero)).Succeeded(out var upgradedLock));
                    Assert.True(upgradedLock.IsActive);
                    Assert.True(myLock.IsWriteLocked);
                    upgradedLock.Exit();
                    Assert.False(myLock.IsWriteLocked);
                }
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.HasValidReentrancyContext);
        }

        [Fact]
        public async Task CanTryLockReadOnlyAsync()
        {
            FeatureLock myLock = new FeatureLock();

            using (myLock.Lock())
            {
                Assert.False((await myLock.TryLockReadOnlyAsync(10.Milliseconds())).Succeeded(out var notAcquiredLock));
                Assert.False(notAcquiredLock.IsActive);
            }

            Assert.True((await myLock.TryLockReadOnlyAsync(10.Milliseconds())).Succeeded(out var acquiredLock));
            Assert.True(acquiredLock.IsActive);
            acquiredLock.Exit();
        }

        [Fact]
        public void PrioritizedAttemptSucceedsFirst()
        {
            var myLock = new FeatureLock();
            int counter = 0;
            bool rightOrder = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Thread thread1;
            Thread thread2;
            using (myLock.Lock())
            {
                thread1 = new Thread(() =>
                {
                    waiter.Set();
                    using (myLock.Lock())
                    {
                        rightOrder = 1 == counter++;
                    }
                });
                thread1.Start();
                waiter.Wait();
                thread2 = new Thread(() =>
                {
                    waiter.Set();
                    using (myLock.Lock(true))
                    {
                        rightOrder = 0 == counter++;
                    }
                });
                waiter.Reset();
                thread2.Start();
                waiter.Wait();
                Thread.Sleep(10);
            }
            Assert.True(thread1.Join(1.Seconds()));
            Assert.True(thread2.Join(1.Seconds()));
            Assert.True(rightOrder);
        }

        [Fact]
        public void FirstAttemptSucceedsFirst()
        {
            var myLock = new FeatureLock(FeatureLock.FairnessSettings);
            int counter = 0;
            bool rightOrder = false;
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Thread thread1;
            Thread thread2;
            bool task1Started = false;
            bool task2Started = false;
            using (myLock.Lock())
            {
                thread1 = new Thread(() =>
                {
                    task1Started = true;
                    waiter.Set();
                    using (myLock.Lock())
                    {
                        rightOrder = 0 == counter++;
                    }
                });
                thread1.Start();
                waiter.Wait();
                Thread.Sleep(100);
                thread2 = new Thread(() =>
                {
                    task2Started = true;
                    waiter.Set();
                    using (myLock.Lock())
                    {
                        rightOrder = 1 == counter++;
                    }
                });
                thread2.Start();
                while (!task1Started || !task2Started) waiter.Wait();
                Thread.Sleep(100);
            }
            Assert.True(thread1.Join(1.Seconds()));
            Assert.True(thread2.Join(1.Seconds()));
            Assert.True(rightOrder);
        }

        [Fact]
        public void FirstAttemptSucceedsFirstAsync()
        {
            var myLock = new FeatureLock(FeatureLock.FairnessSettings);
            int counter = 0;
            bool rightOrder1 = false;
            bool rightOrder2 = false;
            // The async continuations may run after their threads ended, so completion is signalled separately.
            var done1 = new ManualResetEventSlim(false);
            var done2 = new ManualResetEventSlim(false);
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Thread thread1;
            Thread thread2;
            bool task1Started = false;
            bool task2Started = false;
            using (myLock.Lock())
            {
                thread1 = new Thread(async () =>
                {
                    task1Started = true;
                    waiter.Set();
                    using (await myLock.LockAsync())
                    {
                        rightOrder1 = 0 == counter++;
                    }
                    done1.Set();
                });
                thread1.Start();
                waiter.Wait();
                Thread.Sleep(100);
                thread2 = new Thread(async () =>
                {
                    task2Started = true;
                    waiter.Set();
                    using (await myLock.LockAsync())
                    {
                        rightOrder2 = 1 == counter++;
                    }
                    done2.Set();
                });
                thread2.Start();
                while (!task1Started || !task2Started) waiter.Wait();
                Thread.Sleep(100);
            }
            Assert.True(done1.Wait(1.Seconds()));
            Assert.True(done2.Wait(1.Seconds()));
            Assert.True(rightOrder1);
            Assert.True(rightOrder2);
        }

        [Fact]
        public void FirstAttemptSucceedsFirstMixed()
        {
            var myLock = new FeatureLock(FeatureLock.FairnessSettings);
            int counter = 0;
            bool rightOrder1 = false;
            bool rightOrder2 = false;
            // The async continuations may run after their threads ended, so completion is signalled separately.
            var done1 = new ManualResetEventSlim(false);
            var done2 = new ManualResetEventSlim(false);
            ManualResetEventSlim waiter = new ManualResetEventSlim(false);
            Thread thread1;
            Thread thread2;
            bool task1Started = false;
            bool task2Started = false;
            using (myLock.Lock())
            {
                thread1 = new Thread(async () =>
                {
                    task1Started = true;
                    waiter.Set();
                    using (await myLock.LockAsync())
                    {
                        rightOrder1 = 0 == counter++;
                    }
                    done1.Set();
                });
                thread1.Start();
                waiter.Wait();
                Thread.Sleep(100);
                thread2 = new Thread(() =>
                {
                    task2Started = true;
                    waiter.Set();
                    using (myLock.Lock())
                    {
                        rightOrder2 = 1 == counter++;
                    }
                    done2.Set();
                });
                thread2.Start();
                while (!task1Started || !task2Started) waiter.Wait();
                Thread.Sleep(100);
            }
            Assert.True(done1.Wait(1.Seconds()));
            Assert.True(done2.Wait(1.Seconds()));
            Assert.True(rightOrder1);
            Assert.True(rightOrder2);
        }

        [Fact]
        public void ManyParallelLockAttemptsWillAllFinish()
        {
            var myLock = new FeatureLock();
            List<Task> tasks = new List<Task>();
            TimeFrame executionTime = new TimeFrame(1.Seconds());

            AsyncManualResetEvent starter = new AsyncManualResetEvent();

            for (int i = 0; i < 5; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    starter.Wait();
                    while (!executionTime.Elapsed())
                    {
                        using (myLock.Lock())
                        {
                        }
                    }
                }));
            }

            for (int i = 0; i < 5; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    starter.Wait();
                    while (!executionTime.Elapsed())
                    {
                        using (await myLock.LockAsync())
                        {
                        }
                    }
                }));
            }
            
            for (int i = 0; i < 5; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    starter.Wait();
                    while (!executionTime.Elapsed())
                    {
                        using (myLock.LockReadOnly())
                        {
                        }
                    }
                }));
            }

            for (int i = 0; i < 5; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    starter.Wait();
                    while (!executionTime.Elapsed())
                    {
                        using (await myLock.LockReadOnlyAsync())
                        {
                        }
                    }
                }));
            }
            

            starter.Set();
            bool allFinished = Task.WaitAll(tasks.ToArray(), executionTime.Remaining() + 10.Seconds());
            Assert.True(allFinished);
        }

        [Fact]
        public void ReadOnlyAccessIsAllowedSimultaneously()
        {
            FeatureLock myLock = new FeatureLock();

            using (myLock.LockReadOnly())
            {
                Assert.True(myLock.TryLockReadOnly(out var readLock));
                Assert.True(readLock.IsActive);
                readLock.Exit();
                Assert.False(readLock.IsActive);

                Assert.False(myLock.TryLock(out var writeLock));
                Assert.False(writeLock.IsActive);
            }
        }

        [Fact]
        public void AllowsForWriteLockReentrance()
        {
            FeatureLock myLock = new FeatureLock();

            using (myLock.LockReentrant())
            {
                Assert.True(myLock.TryLockReentrant(out var writeLock));
                Assert.True(writeLock.IsActive);
                writeLock.Exit();

                Assert.True(myLock.HasValidReentrancyContext);
                Assert.True(myLock.IsLocked);
            }
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.HasValidReentrancyContext);
        }

        [Fact]
        public void AllowsForReadLockReentrance()
        {
            FeatureLock myLock = new FeatureLock();

            using (myLock.LockReentrantReadOnly())
            {
                Assert.True(myLock.TryLockReentrantReadOnly(out var readLock));
                Assert.Equal(1, myLock.CountParallelReadLocks);
                Assert.True(readLock.IsActive);
                readLock.Exit();
                Assert.Equal(1, myLock.CountParallelReadLocks);

                Assert.True(myLock.HasValidReentrancyContext);
                Assert.True(myLock.IsLocked);
            }
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.HasValidReentrancyContext);
        }

        [Fact]
        public void AllowsForUpgradeSingleReadLockToWriteLockViaReentrance()
        {
            FeatureLock myLock = new FeatureLock();

            using (myLock.LockReentrantReadOnly())
            {
                Assert.Equal(1, myLock.CountParallelReadLocks);
                Assert.False(myLock.IsWriteLocked);

                Assert.True(myLock.TryLockReentrant(out var writeLock));
                Assert.Equal(0, myLock.CountParallelReadLocks);
                Assert.True(myLock.IsWriteLocked);
                Assert.True(writeLock.IsActive);

                writeLock.Exit();

                Assert.Equal(1, myLock.CountParallelReadLocks);
                Assert.False(myLock.IsWriteLocked);
                Assert.True(myLock.IsLocked);
            }
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void MultipleReadLocksCannotBeUpgradedToWriteLockViaReentrance()
        {
            FeatureLock myLock = new FeatureLock();
            TimeFrame timer = new TimeFrame(1.Seconds());
            AsyncManualResetEvent signal = new AsyncManualResetEvent(false);
            Task task = Task.Run(() =>
            {
                using (myLock.LockReentrantReadOnly())
                {
                    while (myLock.CountParallelReadLocks < 2 && !timer.Elapsed()) ;
                    Assert.False(timer.Elapsed());

                    signal.Wait(timer.Remaining());
                    Assert.False(timer.Elapsed());
                    Thread.Sleep(10);
                }
            });

            using (myLock.LockReentrantReadOnly())
            {
                while (myLock.CountParallelReadLocks < 2 && !timer.Elapsed()) ;
                Assert.False(timer.Elapsed());
                Assert.Equal(2, myLock.CountParallelReadLocks);

                Assert.False(myLock.TryLockReentrant(out _));
                Assert.Equal(2, myLock.CountParallelReadLocks);

                signal.Set();
                // The other readlock will be exited in 10 ms. So long TryLock will wait and then perform the upgrade.
                Assert.True(myLock.TryLockReentrant(timer.Remaining(), out var writeLock));
                Assert.False(timer.Elapsed());
                Assert.Equal(0, myLock.CountParallelReadLocks);
                Assert.True(myLock.IsWriteLocked);
                Assert.True(writeLock.IsActive);

                writeLock.Exit();

                Assert.Equal(1, myLock.CountParallelReadLocks);
                Assert.False(myLock.IsWriteLocked);
                Assert.True(myLock.IsLocked);
            }
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public async Task DeferredTasksMayNotUseReentrancy()
        {
            // Check first for sync call
            TimeFrame timer = new TimeFrame(1000.Seconds());
            FeatureLock myLock = new FeatureLock();
            AsyncManualResetEvent signal1 = new AsyncManualResetEvent(false);
            bool exited = false;
            Task task;
            using (myLock.LockReentrant())
            {
                task = myLock.RunDeferredTask(() =>
                {
                    Assert.False(myLock.TryLockReentrant(out _));
                    Assert.False(exited);

                    signal1.Set();
                    Assert.True(myLock.TryLockReentrant(timer.Remaining(), out var deferredLock));
                    Assert.True(exited);
                    deferredLock.Exit();
                });

                Assert.True(myLock.TryLockReentrant(out var innerLock));
                innerLock.Exit();

                signal1.Wait(timer.Remaining());
                Assert.False(timer.Elapsed());
                exited = true;
            }
            await task.WaitAsync(timer.Remaining());
            Assert.False(timer.Elapsed());

            // Check again for async call
            signal1.Reset();
            exited = false;
            task = null;
            using (myLock.LockReentrant())
            {
                task = myLock.RunDeferredAsync(async () =>
                {
                    await Task.Yield(); // ensure not to run synchronously

                    Assert.False(myLock.TryLockReentrant(out _)); // TODO TryLockAsync needed
                    Assert.False(exited);

                    signal1.Set();
                    Assert.True(myLock.TryLockReentrant(timer.Remaining(), out var deferredLock));  // TODO TryLockAsync needed
                    Assert.True(exited);
                    deferredLock.Exit();
                });

                Assert.True(myLock.TryLockReentrant(out var innerLock));
                innerLock.Exit();

                signal1.Wait(timer.Remaining());
                Assert.False(timer.Elapsed());
                exited = true;
            }
            await task.WaitAsync(timer.Remaining());
            Assert.False(timer.Elapsed());

            // Check again for removing context from within the task
            signal1.Reset();
            exited = false;
            task = null;
            using (myLock.LockReentrant())
            {
                task = Task.Run(() =>
                {
                    myLock.RemoveReentrancyContext();

                    Assert.False(myLock.TryLockReentrant(out _));
                    Assert.False(exited);

                    signal1.Set();
                    Assert.True(myLock.TryLockReentrant(timer.Remaining(), out var deferredLock));
                    Assert.True(exited);
                    deferredLock.Exit();
                });

                Assert.True(myLock.TryLockReentrant(out var innerLock));
                innerLock.Exit();

                signal1.Wait(timer.Remaining());
                Assert.False(timer.Elapsed());
                exited = true;
            }
            await task.WaitAsync(timer.Remaining());
            Assert.False(timer.Elapsed());
        }

        [Fact]
        public void CanUpgradeAndDowngradeLocks()
        {
            FeatureLock myLock = new FeatureLock();

            using (var acquiredLock = myLock.LockReadOnly())
            {
                Assert.False(myLock.IsWriteLocked);
                Assert.True(acquiredLock.TryUpgradeToWriteMode());
                Assert.True(myLock.IsWriteLocked);
                Assert.True(acquiredLock.TryDowngradeToReadOnlyMode());
                Assert.False(myLock.IsWriteLocked);
            }

            using (var acquiredLock = myLock.Lock())
            {
                Assert.True(myLock.IsWriteLocked);
                Assert.True(acquiredLock.TryDowngradeToReadOnlyMode());
                Assert.False(myLock.IsWriteLocked);
                Assert.True(acquiredLock.TryUpgradeToWriteMode());
                Assert.True(myLock.IsWriteLocked);
            }
            Assert.False(myLock.IsLocked);

            using (var outerLock = myLock.LockReentrantReadOnly())
            {
                Assert.False(myLock.IsWriteLocked);
                using (var innerLock = myLock.LockReentrant())
                {
                    Assert.True(myLock.IsWriteLocked);
                    Assert.False(outerLock.TryDowngradeToReadOnlyMode());
                    Assert.True(innerLock.TryDowngradeToReadOnlyMode());
                    Assert.False(myLock.IsWriteLocked);
                }
                Assert.False(myLock.IsWriteLocked);
            }
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void TryUpgradeToWriteMode_FailsAndKeepsReadLock_WhenOtherReaderIsActive()
        {
            FeatureLock myLock = new FeatureLock();

            var otherReader = myLock.LockReadOnly();
            var acquiredLock = myLock.LockReadOnly();

            Assert.False(acquiredLock.TryUpgradeToWriteMode());
            Assert.True(myLock.IsReadOnlyLocked);
            Assert.Equal(2, myLock.CountParallelReadLocks);

            otherReader.Exit();
            Assert.True(acquiredLock.TryUpgradeToWriteMode());
            Assert.True(myLock.IsWriteLocked);

            acquiredLock.Exit();
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public async Task TryUpgradeToWriteMode_NeverOverlapsWithConcurrentReader()
        {
            FeatureLock myLock = new FeatureLock();
            int writerInside = 0;
            int readersInside = 0;
            int violations = 0;
            TimeFrame duration = new TimeFrame(300.Milliseconds());

            var upgrader = Task.Run(() =>
            {
                while (!duration.Elapsed())
                {
                    var handle = myLock.LockReadOnly();
                    if (handle.TryUpgradeToWriteMode())
                    {
                        // Dekker-style check: with full fences on both sides, at least one side sees the other if they overlap.
                        Interlocked.Exchange(ref writerInside, 1);
                        if (Volatile.Read(ref readersInside) != 0) Interlocked.Increment(ref violations);
                        Interlocked.Exchange(ref writerInside, 0);
                    }
                    handle.Exit();
                }
            });

            var reader = Task.Run(() =>
            {
                while (!duration.Elapsed())
                {
                    var handle = myLock.LockReadOnly();
                    Interlocked.Increment(ref readersInside);
                    if (Volatile.Read(ref writerInside) != 0) Interlocked.Increment(ref violations);
                    Interlocked.Decrement(ref readersInside);
                    handle.Exit();
                }
            });

            await Task.WhenAll(upgrader, reader).WaitAsync(10.Seconds());
            Assert.Equal(0, violations);
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public async Task UpgradeToWriteMode_KeepsReadLockWhileWaiting_SoOtherWritersCannotJumpAhead()
        {
            FeatureLock myLock = new FeatureLock();
            TimeFrame timer = new TimeFrame(10.Seconds());
            var order = new System.Collections.Concurrent.ConcurrentQueue<string>();

            var otherReader = myLock.LockReadOnly();
            var upgradingLock = myLock.LockReadOnly();

            bool atomic = false;
            var upgradeTask = Task.Run(() =>
            {
                atomic = upgradingLock.UpgradeToWriteMode();
                order.Enqueue("upgrader");
                upgradingLock.Exit();
            });
            while (!myLock.IsWriteLockWaitingForUpgrade && !timer.Elapsed()) Thread.Yield();
            Assert.True(myLock.IsWriteLockWaitingForUpgrade);
            Assert.Equal(2, myLock.CountParallelReadLocks);

            // Even a prioritized writer must not get the lock before the pending upgrade.
            var writerTask = Task.Run(() =>
            {
                using (myLock.Lock(true)) order.Enqueue("writer");
            });
            while (!myLock.IsAnyWaiting && !timer.Elapsed()) Thread.Yield();
            Assert.True(myLock.IsAnyWaiting);
            Assert.False(upgradeTask.IsCompleted);
            Assert.False(writerTask.IsCompleted);

            otherReader.Exit();
            await Task.WhenAll(upgradeTask, writerTask).WaitAsync(timer.Remaining());

            Assert.True(atomic);
            Assert.Equal(new[] { "upgrader", "writer" }, order.ToArray());
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.IsWriteLockWaitingForUpgrade);
        }

        [Fact]
        public async Task UpgradeToWriteMode_OfReentrantReadLock_WaitsForOtherReaders()
        {
            FeatureLock myLock = new FeatureLock();
            TimeFrame timer = new TimeFrame(10.Seconds());

            var otherReader = myLock.LockReadOnly();
            var upgradingLock = myLock.LockReentrantReadOnly();

            var upgradeTask = Task.Run(() => upgradingLock.UpgradeToWriteMode());
            while (!myLock.IsWriteLockWaitingForUpgrade && !timer.Elapsed()) Thread.Yield();
            Assert.True(myLock.IsWriteLockWaitingForUpgrade);
            Assert.False(upgradeTask.IsCompleted);

            otherReader.Exit();
            Assert.True(await upgradeTask.WaitAsync(timer.Remaining()));
            Assert.True(myLock.IsWriteLocked);

            upgradingLock.Exit();
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void UpgradeToWriteMode_ReturnsTrue_WhenUpgradedImmediately()
        {
            FeatureLock myLock = new FeatureLock();

            using (var acquiredLock = myLock.LockReadOnly())
            {
                Assert.True(acquiredLock.UpgradeToWriteMode());
                Assert.True(myLock.IsWriteLocked);
                // Already in write mode
                Assert.True(acquiredLock.UpgradeToWriteMode());
            }
            Assert.False(myLock.IsLocked);

            Assert.False(new FeatureLock.LockHandle().UpgradeToWriteMode());
        }

        [Fact]
        public async Task UpgradeToWriteMode_ReturnsFalse_WhenReadLockHadToBeReleasedDueToConcurrentUpgrade()
        {
            FeatureLock myLock = new FeatureLock();
            TimeFrame timer = new TimeFrame(10.Seconds());

            var firstLock = myLock.LockReadOnly();
            var secondLock = myLock.LockReadOnly();

            var firstTask = Task.Run(() =>
            {
                bool atomic = firstLock.UpgradeToWriteMode();
                firstLock.Exit();
                return atomic;
            });
            while (!myLock.IsWriteLockWaitingForUpgrade && !timer.Elapsed()) Thread.Yield();
            Assert.True(myLock.IsWriteLockWaitingForUpgrade);

            // Upgrade is already pending, so the second upgrader must release its read lock to avoid a deadlock.
            var secondTask = Task.Run(() =>
            {
                bool atomic = secondLock.UpgradeToWriteMode();
                Assert.True(myLock.IsWriteLocked);
                secondLock.Exit();
                return atomic;
            });

            Assert.True(await firstTask.WaitAsync(timer.Remaining()));
            Assert.False(await secondTask.WaitAsync(timer.Remaining()));
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.IsWriteLockWaitingForUpgrade);
        }

        [Fact]
        public async Task UpgradeToWriteMode_ConcurrentUpgradersDoNotDeadlockAndStayExclusive()
        {
            FeatureLock myLock = new FeatureLock();
            int writersInside = 0;
            int violations = 0;
            TimeFrame duration = new TimeFrame(300.Milliseconds());

            var tasks = new Task[4];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(() =>
                {
                    while (!duration.Elapsed())
                    {
                        using (var handle = myLock.LockReadOnly())
                        {
                            handle.UpgradeToWriteMode();
                            if (Interlocked.Increment(ref writersInside) != 1) Interlocked.Increment(ref violations);
                            Interlocked.Decrement(ref writersInside);
                        }
                    }
                });
            }

            await Task.WhenAll(tasks).WaitAsync(10.Seconds());
            Assert.Equal(0, violations);
            Assert.False(myLock.IsLocked);
            Assert.False(myLock.IsWriteLockWaitingForUpgrade);
        }

        [Fact]
        public void SleepingWaiterIsWokenUp_WhenFirstRankCandidateStalls()
        {
            // Simulates a first rank candidate that never proceeds (e.g. an async waiter whose continuation cannot run,
            // because all ThreadPool threads are blocked by sleeping waiters) by setting a ghost firstRankTicket via reflection.
            // The real waiter gets a far higher rank and goes to sleep, so it is only woken up by the stall detection.
            var disabledDetectionSettings = FeatureLock.DefaultSettings.Clone();
            disabledDetectionSettings.firstRankStallTimeout = ushort.MaxValue;
            var controlLock = new FeatureLock(disabledDetectionSettings);
            var myLock = new FeatureLock();

            var controlAcquired = StartSleepingWaiterBehindGhostFirstRank(controlLock);
            var acquired = StartSleepingWaiterBehindGhostFirstRank(myLock);

            Assert.True(acquired.Wait(5.Seconds()));
            Assert.False(controlAcquired.Wait(300.Milliseconds()));

            // Remove the ghost, so the control waiter can finish
            SetPrivateField(controlLock, "firstRankTicket", (ushort)0);
            using (controlLock.Lock(prioritized: true)) { }
            Assert.True(controlAcquired.Wait(5.Seconds()));
        }

        private static ManualResetEventSlim StartSleepingWaiterBehindGhostFirstRank(FeatureLock myLock)
        {
            var acquired = new ManualResetEventSlim();
            var handle = myLock.Lock();
            SetPrivateField(myLock, "nextTicket", (ushort)1000);
            SetPrivateField(myLock, "firstRankTicket", (ushort)900);
            var thread = new Thread(() => { using (myLock.Lock()) acquired.Set(); }) { IsBackground = true };
            thread.Start();
            TimeFrame timeout = new TimeFrame(5.Seconds());
            while (GetPrivateField(myLock, "queueHead") == null && !timeout.Elapsed()) Thread.Sleep(1);
            Assert.NotNull(GetPrivateField(myLock, "queueHead"));
            handle.Dispose();
            return acquired;
        }

        [Fact]
        public void GetLockFor_ConcurrentFirstCalls_ReturnSameLockWithoutThrowing()
        {
            for (int round = 0; round < 200; round++)
            {
                var obj = new object();
                var locks = new FeatureLock[8];
                using var barrier = new Barrier(locks.Length);

                var errors = new Exception[locks.Length];
                var threads = new Thread[locks.Length];
                for (int i = 0; i < threads.Length; i++)
                {
                    int index = i;
                    threads[i] = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        try { locks[index] = FeatureLock.GetLockFor(obj); }
                        catch (Exception e) { errors[index] = e; }
                    });
                    threads[i].Start();
                }
                foreach (var thread in threads) thread.Join();

                Assert.All(errors, Assert.Null);
                foreach (var featureLock in locks) Assert.Same(locks[0], featureLock);
            }
        }

        private static object GetPrivateField(FeatureLock obj, string name) => typeof(FeatureLock).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(obj);
        private static void SetPrivateField(FeatureLock obj, string name, object value) => typeof(FeatureLock).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(obj, value);
    }
}
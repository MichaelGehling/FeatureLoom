using FeatureLoom.Helpers;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Synchronization
{
    public class MicroLockTests
    {
        [Fact]
        public void LockAttemptBlocksWhileLockInUse()
        {            
            var myLock = new MicroLock();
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
        public void ReadLockAttemptBlocksWhileLockInWriteUse()
        {
            var myLock = new MicroLock();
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
        public void ReadLockEntersWhileLockInReadUse()
        {
            var myLock = new MicroLock();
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
        public void PrioritizedAttemptSucceedsFirst()
        {
            var myLock = new MicroLock();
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
        public void ManyParallelLockAttemptsWillAllFinish()
        {
            var myLock = new MicroLock();
            List<Task> tasks = new List<Task>();
            TimeFrame executionTime = new TimeFrame(1.Seconds());

            AsyncManualResetEvent starter = new AsyncManualResetEvent();

            for (int i = 0; i < 10; i++)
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

            for (int i = 0; i < 10; i++)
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

            starter.Set();
            bool allFinished = Task.WaitAll(tasks.ToArray(), executionTime.Remaining() + 10.Seconds());
            Assert.True(allFinished);
        }

        [Fact]
        public void ReadOnlyAccessIsAllowedSimultaneously()
        {
            var myLock = new MicroLock();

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
        public void IsLockedReflectsReadAndWriteLocks()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            Assert.False(myLock.IsLocked);
            using (myLock.Lock()) Assert.True(myLock.IsLocked);
            Assert.False(myLock.IsLocked);
            using (myLock.LockReadOnly()) Assert.True(myLock.IsLocked);
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void HandleExitIsIdempotentAndDefaultHandleIsInactive()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            var handle = myLock.Lock();
            Assert.True(handle.IsActive);
            handle.Exit();
            Assert.False(handle.IsActive);
            handle.Exit();
            handle.Dispose();
            Assert.False(myLock.IsLocked);

            var readHandle = myLock.LockReadOnly();
            readHandle.Dispose();
            readHandle.Dispose();
            Assert.False(myLock.IsLocked);

            var defaultHandle = default(MicroLock.LockHandle);
            Assert.False(defaultHandle.IsActive);
            defaultHandle.Exit();
            defaultHandle.Dispose();
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void ExplicitExitInsideUsingDoesNotReleaseTwice()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            using (var handle = myLock.Lock())
            {
                handle.Exit();
                Assert.False(handle.IsActive);
                Assert.False(myLock.IsLocked);
                // Another lock taken here must survive the dispose at the end of the using block.
                Assert.True(myLock.TryLockReadOnly(out var other));
                other.Exit();
            }
            Assert.False(myLock.IsLocked);
        }

#if DEBUG
        [Fact]
        public void ReleasingACopiedHandleTwiceIsDetectedInDebug()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            var handle = myLock.Lock();
            var copy = handle;
            handle.Exit();
            // The copy is independent and still considers itself active.
            Assert.True(copy.IsActive);
            Assert.Throws<MicroValueLock.MicroValueLockException>(() => copy.Exit());
        }
#endif

        [Fact]
        public void TimedTryLockFailsAfterTimeoutAndLeavesLockUnchanged()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            using (myLock.Lock())
            {
                Assert.False(myLock.TryLock(out var writeHandle, 30.Milliseconds()));
                Assert.False(writeHandle.IsActive);
                Assert.False(myLock.TryLockReadOnly(out var readHandle, 30.Milliseconds()));
                Assert.False(readHandle.IsActive);
                Assert.False(myLock.TryLock(out _, 30.Milliseconds(), prioritized: true));
                Assert.False(myLock.TryLockReadOnly(out _, 30.Milliseconds(), prioritized: true));
                Assert.True(myLock.IsLocked);
            }
            Assert.False(myLock.IsLocked);

            // Free lock: succeeds immediately even with zero timeout.
            Assert.True(myLock.TryLock(out var handle, TimeSpan.Zero));
            handle.Exit();
            Assert.True(myLock.TryLockReadOnly(out handle, TimeSpan.Zero));
            handle.Exit();
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void TimedTryLockSucceedsWhenReleasedByOtherThread()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            foreach (bool readOnly in new[] { false, true })
            {
                using var acquired = new ManualResetEventSlim(false);
                var holder = Task.Run(() =>
                {
                    using (myLock.Lock())
                    {
                        acquired.Set();
                        Thread.Sleep(50);
                    }
                });
                Assert.True(acquired.Wait(10.Seconds()));
                MicroLock.LockHandle handle;
                bool success = readOnly ? myLock.TryLockReadOnly(out handle, 10.Seconds()) : myLock.TryLock(out handle, 10.Seconds());
                Assert.True(success);
                Assert.True(handle.IsActive);
                handle.Exit();
                Assert.True(holder.Wait(10.Seconds()));
            }
            Assert.False(myLock.IsLocked);
        }

        [Fact]
        public void ConcurrentWritersAreMutuallyExclusive()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var myLock = new MicroLock();
            int counter = 0;
            int inside = 0;
            bool overlapDetected = false;
            var tasks = new Task[4];
            for (int t = 0; t < tasks.Length; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < 10_000; i++)
                    {
                        using (myLock.Lock())
                        {
                            if (Interlocked.Increment(ref inside) != 1) overlapDetected = true;
                            counter++;
                            Interlocked.Decrement(ref inside);
                        }
                        using (myLock.LockReadOnly())
                        {
                            if (Volatile.Read(ref inside) != 0) overlapDetected = true;
                        }
                    }
                });
            }
            Assert.True(Task.WaitAll(tasks, 30.Seconds()));
            Assert.False(overlapDetected);
            Assert.Equal(40_000, counter);
            Assert.False(myLock.IsLocked);
        }
    }
}
using FeatureLoom.Synchronization;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Provides lock methods for <see cref="FeatureLock"/> and <see cref="Monitor"/> locks that detect deadlocks caused by inverse lock order
    /// (thread A holds X and waits for Y, while thread B holds Y and waits for X, also across longer chains) and resolve them
    /// by letting the detecting thread "borrow" the lock that is held by the blocked thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Borrowing means the detecting thread enters the critical section without actually acquiring the lock, while the real owner
    /// is blocked within its own critical section (waiting for a lock the detecting thread holds). This resolves the deadlock, but the
    /// owner's critical section is interrupted, so the protected state must be consistent at the point where the owner requests the second lock.
    /// A borrowed lock must be released (disposed) before the locks that caused the deadlock are released, i.e. locks must be properly nested.
    /// </para>
    /// <para>
    /// Deadlocks can only be detected if all involved threads acquire the involved locks through this class.
    /// Bookkeeping is per thread, so the methods are meant for synchronous code only: a handle must be disposed on the thread that acquired it
    /// (do not await while holding it). Lock objects are tracked by reference identity.
    /// The bookkeeping costs a global lock per acquire/release, so this is meant for diagnostics or legacy code with unavoidable lock order inversions,
    /// not for hot paths.
    /// </para>
    /// </remarks>
    public static class LockOrderDeadlockResolver
    {
        // Maps the lockObject to the thread that it holds it.
        // Lock objects are compared by reference (like Monitor does), so equal but distinct objects are tracked separately.
        static Dictionary<object, Thread> holdingThreads = new Dictionary<object, Thread>(ReferenceComparer.Instance);
        static MicroValueLock holdingThreadsLock = new MicroValueLock();

        // ConditionalWeakTable is used to ensure that the thread is not kept alive after it finished.
        // The alternative would be to remove it from the table each time it does not hold any lock and add it again when it enters a lock,
        // but that would be quite costly.
        static ConditionalWeakTable<Thread, ThreadLockInfo> threadLockInfos = new ConditionalWeakTable<Thread, ThreadLockInfo>();

        [ThreadStatic]
        static ThreadLockInfo myThreadLockInfo;

        private class ThreadLockInfo
        {            
            public List<object> heldLocks = new List<object>();
            public object waitingForLock = null;

            static public ThreadLockInfo Create(Thread thread) => new ThreadLockInfo();
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private static bool ContainsReference(List<object> heldLocks, object lockObject)
        {
            for (int i = 0; i < heldLocks.Count; i++)
            {
                if (ReferenceEquals(heldLocks[i], lockObject)) return true;
            }
            return false;
        }

        // Removes one entry of the lock from the current thread's held locks.
        // Returns true if the thread still holds the lock afterwards (reentrant Monitor lock), so it must stay registered as holder.
        private static bool RemoveHeldLock(object lockObject)
        {
            var heldLocks = myThreadLockInfo?.heldLocks;
            if (heldLocks == null) return false;

            bool removed = false;
            for (int i = heldLocks.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(heldLocks[i], lockObject)) continue;
                if (removed) return true;
                heldLocks.RemoveAt(i);
                removed = true;
            }
            return false;
        }

        private static bool IsDeadlock(object lockObject, List<object> heldLocks)
        {
            if (heldLocks.Count == 0) return false;

            if (holdingThreads.TryGetValue(lockObject, out Thread holdingThread))
            {
                if (threadLockInfos.TryGetValue(holdingThread, out ThreadLockInfo holdingThreadInfo) &&
                    holdingThreadInfo.waitingForLock != null)
                {
                    if (ContainsReference(heldLocks, holdingThreadInfo.waitingForLock))
                    {
                        // Current Thread A holds a lock that Thread B waits for. But Thread B holds the lock that Thread A wants to get right now. That is a deadlock.
                        return true;
                    }
                    else
                    {
                        // Thread B holds the lock that Thread A wants to get right now, but it waits for a lock that Thread C holds.
                        // We need to check if Thread C waits for the lock that Thread A holds, because that would be a deadlock, too.
                        // The recursion can detect a deadlock chain of any length.
                        return IsDeadlock(holdingThreadInfo.waitingForLock, heldLocks);
                    }
                }
            }
            return false;
        }        

        #region FeatureLock

        /// <summary>
        /// Enters the write lock of a <see cref="FeatureLock"/> (not reentrant) and returns a handle that releases it on dispose.
        /// If a deadlock caused by inverse lock order is detected, the blocked lock is "borrowed" to resolve the deadlock
        /// (see <see cref="LockOrderDeadlockResolver"/>).
        /// Usage: <c>using (featureLock.LockWithLockOrderDeadlockResolution()) { ... }</c>
        /// </summary>
        /// <remarks>
        /// Deadlocks can only be detected if all involved threads use <see cref="LockWithLockOrderDeadlockResolution"/> instead of
        /// <see cref="FeatureLock.Lock(bool)"/>, <see cref="FeatureLock.LockAsync(bool)"/> etc., but it can be mixed with them for mutual exclusion.
        /// The calling thread blocks; for async code use the regular <see cref="FeatureLock"/> methods.
        /// </remarks>
        /// <param name="featureLock">The lock to enter.</param>
        /// <param name="prioritized">If true, the lock attempt is prioritized over non-prioritized waiters.</param>
        /// <returns>A handle that must be disposed on the same thread to release the lock. For a borrowed lock, disposing does nothing.</returns>
        /// <exception cref="NullReferenceException"><paramref name="featureLock"/> is <see langword="null"/>.</exception>
        public static FeatureLockHandle LockWithLockOrderDeadlockResolution(this FeatureLock featureLock, bool prioritized = false)
        {
            Thread thread = Thread.CurrentThread;

            ThreadLockInfo threadLockInfo = myThreadLockInfo;
            if (threadLockInfo == null)
            {
                threadLockInfo = threadLockInfos.GetValue(thread, ThreadLockInfo.Create);
                myThreadLockInfo = threadLockInfo;
            }

            if (featureLock.TryLock(out var lockHandle, prioritized))
            {
                // heldLocks does not have any concurrent access, because only the own thread will access it.
                threadLockInfo.heldLocks.Add(featureLock);
                holdingThreadsLock.Enter();
                holdingThreads[featureLock] = thread;
                holdingThreadsLock.Exit();
            }
            else
            {
                holdingThreadsLock.Enter();
                if (IsDeadlock(featureLock, threadLockInfo.heldLocks))
                {
                    holdingThreadsLock.Exit();
                    // That would normally be a deadlock. But, we know that the owner of the lock is blocked until the current thread finishes,
                    // so we let it "borrow" the lock from the actual owner, in order to resolve the deadlock.
                    return new FeatureLockHandle(null, new FeatureLock.LockHandle());
                }

                threadLockInfo.waitingForLock = featureLock;
                holdingThreadsLock.Exit();

                try
                {
                    lockHandle = featureLock.Lock(prioritized);
                }
                catch
                {
                    // A stale waitingForLock would let other threads detect a deadlock that does not exist and enter the lock without holding it.
                    holdingThreadsLock.Enter();
                    threadLockInfo.waitingForLock = null;
                    holdingThreadsLock.Exit();
                    throw;
                }

                holdingThreadsLock.Enter();
                threadLockInfo.waitingForLock = null;
                threadLockInfo.heldLocks.Add(featureLock);
                holdingThreads[featureLock] = thread;
                holdingThreadsLock.Exit();
            }

            return new FeatureLockHandle(featureLock, lockHandle);
        }

        private static void ReleaseFeatureLock(FeatureLock featureLock, FeatureLock.LockHandle lockHandle)
        {
            if (!RemoveHeldLock(featureLock))
            {
                holdingThreadsLock.Enter();
                holdingThreads.Remove(featureLock);
                holdingThreadsLock.Exit();
            }

            lockHandle.Exit();
        }

        /// <summary>
        /// Handle returned by <see cref="LockWithLockOrderDeadlockResolution"/>. Releases the lock on <see cref="Dispose"/>.
        /// </summary>
        /// <remarks>Mutable struct: dispose it exactly once and do not copy it; disposing a copy again releases the lock twice.</remarks>
        public struct FeatureLockHandle : IDisposable
        {
            FeatureLock featureLock;
            FeatureLock.LockHandle lockHandle;

            /// <summary>
            /// Creates a handle. Intended for internal use; a handle with a <see langword="null"/> <paramref name="featureLock"/> represents a borrowed lock and releases nothing.
            /// </summary>
            /// <param name="featureLock">The lock that was acquired, or <see langword="null"/> for a borrowed lock.</param>
            /// <param name="lockHandle">The handle of the acquired lock.</param>
            public FeatureLockHandle(FeatureLock featureLock, FeatureLock.LockHandle lockHandle)
            {
                this.featureLock = featureLock;
                this.lockHandle = lockHandle;
            }

            /// <summary>
            /// Releases the lock and removes it from the deadlock bookkeeping. Must be called on the thread that acquired the lock.
            /// Does nothing for a borrowed lock.
            /// </summary>
            public void Dispose()
            {
                // If no lockObject was set, the lock was "borrowed", due to a deadlock.
                if (featureLock != null) ReleaseFeatureLock(featureLock, lockHandle);
            }
        }
        #endregion FeatureLock


        #region Monitor
        /// <summary>
        /// Enters the <see cref="Monitor"/> lock of <paramref name="lockObject"/> and returns a handle that releases it on dispose.
        /// If a deadlock caused by inverse lock order is detected, the blocked lock is "borrowed" to resolve the deadlock
        /// (see <see cref="LockOrderDeadlockResolver"/>).
        /// Usage, similar to the lock statement: <c>using (LockOrderDeadlockResolver.Lock(lockObject)) { ... }</c>
        /// </summary>
        /// <remarks>
        /// Like <see cref="Monitor"/>, the lock is reentrant for the same thread.
        /// Deadlocks can only be detected if all involved threads use this method instead of the lock statement or <see cref="Monitor.Enter(object)"/>,
        /// but it can be mixed with them for mutual exclusion.
        /// A borrowed lock is not actually entered, so <see cref="Monitor.Wait(object)"/>/<see cref="Monitor.Pulse(object)"/> must not be used within it.
        /// </remarks>
        /// <param name="lockObject">The object to lock.</param>
        /// <returns>A handle that must be disposed on the same thread to release the lock. For a borrowed lock, disposing does nothing.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="lockObject"/> is <see langword="null"/>.</exception>
        public static MonitorLockHandle Lock(object lockObject)
        {
            Thread thread = Thread.CurrentThread;
            ThreadLockInfo threadLockInfo = myThreadLockInfo;
            if (threadLockInfo == null)
            {
                threadLockInfo = threadLockInfos.GetValue(thread, ThreadLockInfo.Create);
                myThreadLockInfo = threadLockInfo;
            }

            if (Monitor.TryEnter(lockObject))
            {                       
                // heldLocks does not have any concurrent access, because only the own thread will access it.
                threadLockInfo.heldLocks.Add(lockObject);
                holdingThreadsLock.Enter();
                holdingThreads[lockObject] = thread;
                holdingThreadsLock.Exit();
            }
            else
            {
                holdingThreadsLock.Enter();
                if (IsDeadlock(lockObject, threadLockInfo.heldLocks))
                {
                    holdingThreadsLock.Exit();
                    // That would normally be a deadlock. But, we know that the owner of the lock is blocked until the current thread finishes,
                    // so we let it "borrow" the lock from the actual owner, in order to resolve the deadlock.
                    return new MonitorLockHandle(null);
                }

                threadLockInfo.waitingForLock = lockObject;
                holdingThreadsLock.Exit();

                try
                {
                    Monitor.Enter(lockObject);
                }
                catch
                {
                    // A stale waitingForLock would let other threads detect a deadlock that does not exist and enter the lock without holding it.
                    holdingThreadsLock.Enter();
                    threadLockInfo.waitingForLock = null;
                    holdingThreadsLock.Exit();
                    throw;
                }

                holdingThreadsLock.Enter();
                threadLockInfo.waitingForLock = null;
                threadLockInfo.heldLocks.Add(lockObject);
                holdingThreads[lockObject] = thread;
                holdingThreadsLock.Exit();
            }

            return new MonitorLockHandle(lockObject);
        }

        private static void ReleaseMonitorLock(object lockObject)
        {
            // A reentrantly entered Monitor is still held after the inner release, so the thread must stay registered as its holder.
            if (!RemoveHeldLock(lockObject))
            {
                holdingThreadsLock.Enter();
                holdingThreads.Remove(lockObject);
                holdingThreadsLock.Exit();
            }

            Monitor.Exit(lockObject);
        }

        /// <summary>
        /// Handle returned by <see cref="Lock(object)"/>, to be used in a using statement to ensure the release of the lock.
        /// </summary>
        /// <remarks>Do not copy and dispose it more than once; each dispose exits the <see cref="Monitor"/> once.</remarks>
        public struct MonitorLockHandle :IDisposable
        {
            object lockObject;

            /// <summary>
            /// Creates a handle. Intended for internal use; a handle with a <see langword="null"/> <paramref name="lockObject"/> represents a borrowed lock and releases nothing.
            /// </summary>
            /// <param name="lockObject">The entered lock object, or <see langword="null"/> for a borrowed lock.</param>
            public MonitorLockHandle(object lockObject)
            {
                this.lockObject = lockObject;
            }

            /// <summary>
            /// Exits the <see cref="Monitor"/> and removes the lock from the deadlock bookkeeping. Must be called on the thread that acquired the lock.
            /// Does nothing for a borrowed lock.
            /// </summary>
            public void Dispose()
            {
                // If no lockObject was set, the lock was "borrowed", due to a deadlock.
                if (lockObject != null) ReleaseMonitorLock(lockObject);
            }
        }
        #endregion Montor

    }
}

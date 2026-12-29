using FeatureLoom.Helpers;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Thread-safe wrapper for a reference type, providing advanced locking semantics using <see cref="FeatureLock"/>.
    /// <para>
    /// Supports both eager and lazy initialization. Use the constructor with a factory delegate to enable lazy creation of the wrapped object.
    /// </para>
    /// <para>
    /// <b>Features:</b>
    /// <list type="bullet">
    /// <item>Read/write locks</item>
    /// <item>Upgradeable locks (upgrade/downgrade via handle)</item>
    /// <item>Async/await support</item>
    /// <item>Timeouts and try-based lock acquisition</item>
    /// </list>
    /// <b>Examples:</b>
    /// <code>
    /// // Try to acquire a write lock with timeout
    /// if (lockedObj.TryUseWriteLocked(TimeSpan.FromMilliseconds(100), out var handle, out var obj))
    /// using (handle)
    /// {
    ///     obj.SomeProperty = 42;
    /// }
    /// </code>
    /// </para>
    /// <b>Warning:</b> When using LINQ or deferred-execution queries on the protected object (e.g., collections), always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the lock scope. Do not enumerate or use the query outside the lock, as this is not thread-safe.
    /// <para>
    /// <b>Note:</b> Upgrading and downgrading between read and write lock is only possible when using the handle-based API (see <c>UseReadLocked</c> and <c>UseWriteLocked</c>).
    /// </para>
    /// </summary>
    /// <remarks>
    /// Only the <c>UseReentrant*</c>/<c>TryUseReentrant*</c> methods may be nested within each other in the same (async) execution context;
    /// nesting any other method on the same instance deadlocks (or fails for the try variants), see <see cref="FeatureLock"/> for reentrancy rules.
    /// Handle-based methods return a <see cref="FeatureLock.LockHandle"/> that must be disposed exactly once to release the lock;
    /// the returned object must not be used after disposing the handle.
    /// </remarks>
    /// <typeparam name="T">Reference type to be protected by the lock.</typeparam>
    public class FeatureLocked<T> where T : class
    {
        FeatureLock objLock = new FeatureLock();

        // The wrapped object. Not a LazyFactoryValue: its implicit conversion works on a copy of the struct,
        // so the created object was never stored and the factory ran on every access.
        T obj;
        // Cleared after the object was created or set.
        Func<T> lazyFactory;
        // Serializes the lazy creation, because it may happen under a shared read lock or without any lock (GetUnlocked).
        MicroValueLock creationLock;

        /// <summary>
        /// Initializes a new instance of <see cref="FeatureLocked{T}"/> with the specified object (eager initialization).
        /// </summary>
        /// <param name="obj">The object to be protected by the lock.</param>
        public FeatureLocked(T obj)
        {
            this.obj = obj;
        }

        /// <summary>
        /// Initializes a new instance of <see cref="FeatureLocked{T}"/> with a factory delegate for lazy initialization.
        /// </summary>
        /// <param name="lazyFactory">A delegate that creates the object when first needed.</param>
        /// <remarks>
        /// The factory is called at most once successfully, on the first access to the object (including <see cref="GetUnlocked"/>).
        /// Creation is serialized by an internal creation lock, so concurrent first accesses (e.g. multiple readers) get the same instance.
        /// If the factory throws, the exception is propagated, any lock acquired by the calling method is released and the next access retries.
        /// If the factory returns <see langword="null"/>, the wrapped object stays <see langword="null"/> and the factory is not called again.
        /// Calling <see cref="Set"/> before the first access discards the factory.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="lazyFactory"/> is <see langword="null"/>.</exception>
        public FeatureLocked(Func<T> lazyFactory)
        {
            this.lazyFactory = lazyFactory ?? throw new ArgumentNullException(nameof(lazyFactory));
        }

        // Hot path is a single null check; only a missing (or null) object takes the locked slow path.
        private T Obj
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => obj ?? GetOrCreateObj();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private T GetOrCreateObj()
        {
            creationLock.Enter();
            try
            {
                if (obj == null && lazyFactory != null)
                {
                    // If the factory throws, it is kept, so the next access retries.
                    obj = lazyFactory();
                    lazyFactory = null;
                }
                return obj;
            }
            finally
            {
                creationLock.Exit();
            }
        }

        // For handle-based methods: the caller never receives the handle if the lazy factory throws, so it must be released here.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T ObjOrRelease(FeatureLock.LockHandle handle) => obj ?? GetOrCreateObj(handle);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private T GetOrCreateObj(FeatureLock.LockHandle handle)
        {
            try
            {
                return GetOrCreateObj();
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        // --- Handle-based Lock Methods ---

        /// <summary>
        /// Acquires a write lock and returns the locked object and a lock handle.
        /// </summary>
        /// <param name="lockedObj">The object protected by the write lock.</param>
        /// <returns>A lock handle that must be disposed to release the lock.</returns>
        public FeatureLock.LockHandle UseWriteLocked(out T lockedObj)
        {
            var handle = objLock.Lock();
            lockedObj = ObjOrRelease(handle);
            return handle;
        }

        /// <summary>
        /// Acquires a read-only lock and returns the locked object and a lock handle.
        /// </summary>
        /// <param name="readLockedObj">The object protected by the read lock.</param>
        /// <returns>A lock handle that must be disposed to release the lock.</returns>
        public FeatureLock.LockHandle UseReadLocked(out T readLockedObj)
        {
            var handle = objLock.LockReadOnly();
            readLockedObj = ObjOrRelease(handle);
            return handle;
        }

        /// <summary>
        /// Asynchronously acquires a write lock and returns the locked object and a lock handle.
        /// </summary>
        /// <returns>A tuple containing the lock handle and the locked object.</returns>
        public async Task<(FeatureLock.LockHandle Handle, T LockedObj)> UseWriteLockedAsync()
        {
            var handle = await objLock.LockAsync().ConfiguredAwait();
            return (handle, ObjOrRelease(handle));
        }

        /// <summary>
        /// Asynchronously acquires a read-only lock and returns the locked object and a lock handle.
        /// </summary>
        /// <returns>A tuple containing the lock handle and the locked object.</returns>
        public async Task<(FeatureLock.LockHandle Handle, T LockedObj)> UseReadLockedAsync()
        {
            var handle = await objLock.LockReadOnlyAsync().ConfiguredAwait();
            return (handle, ObjOrRelease(handle));
        }

        // --- Try-based Lock Methods (immediate) ---

        /// <summary>
        /// Attempts to acquire a write lock immediately.
        /// </summary>
        /// <param name="handle">The lock handle if acquired.</param>
        /// <param name="lockedObj">The object if lock was acquired, otherwise null.</param>
        /// <returns>True if lock was acquired, otherwise false.</returns>
        public bool TryUseWriteLocked(out FeatureLock.LockHandle handle, out T lockedObj)
        {
            if (objLock.TryLock(out handle))
            {
                lockedObj = ObjOrRelease(handle);
                return true;
            }
            lockedObj = null;
            return false;
        }

        /// <summary>
        /// Attempts to acquire a read-only lock immediately.
        /// </summary>
        /// <param name="handle">The lock handle if acquired.</param>
        /// <param name="readLockedObj">The object if lock was acquired, otherwise null.</param>
        /// <returns>True if lock was acquired, otherwise false.</returns>
        public bool TryUseReadLocked(out FeatureLock.LockHandle handle, out T readLockedObj)
        {
            if (objLock.TryLockReadOnly(out handle))
            {
                readLockedObj = ObjOrRelease(handle);
                return true;
            }
            readLockedObj = null;
            return false;
        }

        // --- Try-based Lock Methods (with timeout) ---

        /// <summary>
        /// Attempts to acquire a write lock within the specified timeout period.
        /// </summary>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <param name="handle">The lock handle if acquired.</param>
        /// <param name="lockedObj">The object if lock was acquired, otherwise null.</param>
        /// <returns>True if lock was acquired, otherwise false.</returns>
        public bool TryUseWriteLocked(TimeSpan timeout, out FeatureLock.LockHandle handle, out T lockedObj)
        {
            if (objLock.TryLock(timeout, out handle))
            {
                lockedObj = ObjOrRelease(handle);
                return true;
            }
            lockedObj = null;
            return false;
        }

        /// <summary>
        /// Attempts to acquire a read-only lock within the specified timeout period.
        /// </summary>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <param name="handle">The lock handle if acquired.</param>
        /// <param name="readLockedObj">The object if lock was acquired, otherwise null.</param>
        /// <returns>True if lock was acquired, otherwise false.</returns>
        public bool TryUseReadLocked(TimeSpan timeout, out FeatureLock.LockHandle handle, out T readLockedObj)
        {
            if (objLock.TryLockReadOnly(timeout, out handle))
            {
                readLockedObj = ObjOrRelease(handle);
                return true;
            }
            readLockedObj = null;
            return false;
        }

        // --- Async Try-based Lock Methods (with timeout) ---

        /// <summary>
        /// Asynchronously attempts to acquire a write lock within the specified timeout period.
        /// </summary>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>A tuple indicating success, the lock handle, and the locked object.</returns>
        public async Task<(bool Success, FeatureLock.LockHandle Handle, T LockedObj)> TryUseWriteLockedAsync(TimeSpan timeout)
        {
            var attempt = await objLock.TryLockAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                return (true, handle, ObjOrRelease(handle));
            }
            return (false, default, null);
        }

        /// <summary>
        /// Asynchronously attempts to acquire a read-only lock within the specified timeout period.
        /// </summary>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>A tuple indicating success, the lock handle, and the locked object.</returns>
        public async Task<(bool Success, FeatureLock.LockHandle Handle, T LockedObj)> TryUseReadLockedAsync(TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReadOnlyAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                return (true, handle, ObjOrRelease(handle));
            }
            return (false, default, null);
        }

        // --- Set and Get ---

        /// <summary>
        /// Sets the wrapped object under a write lock.
        /// </summary>
        /// <param name="obj">The new object to set. May be <see langword="null"/>.</param>
        /// <remarks>
        /// Blocks until the write lock is acquired. A pending lazy factory is discarded.
        /// Not reentrant: calling it while the current context holds a lock of this instance deadlocks.
        /// </remarks>
        public void Set(T obj)
        {
            using (objLock.Lock())
            {
                // Under the creation lock, so a concurrent lazy creation via GetUnlocked cannot overwrite the new object.
                creationLock.Enter();
                this.obj = obj;
                lazyFactory = null;
                creationLock.Exit();
            }
        }

        /// <summary>
        /// Gets the wrapped object without acquiring any lock.
        /// </summary>
        /// <returns>The wrapped object (may be <see langword="null"/>).</returns>
        /// <remarks>
        /// Accessing the object without lock is not thread-safe if other threads modify it.
        /// If the object was not created yet, the lazy factory is invoked (serialized by the internal creation lock, but without the <see cref="FeatureLock"/>).
        /// </remarks>
        public T GetUnlocked() => Obj;

        // --- Delegate-based Lock Methods (no upgradability) ---

        /// <summary>
        /// Executes an action under a write lock.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        public void UseLocked(Action<T> action)
        {
            using (objLock.Lock())
            {
                action(Obj);
            }
        }

        /// <summary>
        /// Executes a function under a write lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public TResult UseLocked<TResult>(Func<T, TResult> func)
        {
            using (objLock.Lock())
            {
                return func(Obj);
            }
        }

        /// <summary>
        /// Executes an action under a read-only lock.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        public void UseReadLocked(Action<T> action)
        {
            using (objLock.LockReadOnly())
            {
                action(Obj);
            }
        }

        /// <summary>
        /// Executes a function under a read-only lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public TResult UseReadLocked<TResult>(Func<T, TResult> func)
        {
            using (objLock.LockReadOnly())
            {
                return func(Obj);
            }
        }

        /// <summary>
        /// Executes an action under a reentrant read-only lock.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        public void UseReentrantReadLocked(Action<T> action)
        {
            using (objLock.LockReentrantReadOnly())
            {
                action(Obj);
            }
        }

        /// <summary>
        /// Executes a function under a reentrant read-only lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public TResult UseReentrantReadLocked<TResult>(Func<T, TResult> func)
        {
            using (objLock.LockReentrantReadOnly())
            {
                return func(Obj);
            }
        }

        /// <summary>
        /// Executes an action under a reentrant write lock.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        public void UseReentrantWriteLocked(Action<T> action)
        {
            using (objLock.LockReentrant())
            {
                action(Obj);
            }
        }

        /// <summary>
        /// Executes a function under a reentrant write lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public TResult UseReentrantWriteLocked<TResult>(Func<T, TResult> func)
        {
            using (objLock.LockReentrant())
            {
                return func(Obj);
            }
        }

        // --- Try-based Delegate Lock Methods (immediate) ---

        /// <summary>
        /// Attempts to execute an action under a write lock without waiting.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseLocked(Action<T> action)
        {
            if (objLock.TryLock(out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a write lock without waiting and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseLocked<TResult>(Func<T, TResult> func, out TResult result)
        {
            if (objLock.TryLock(out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a read-only lock without waiting.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseReadLocked(Action<T> action)
        {
            if (objLock.TryLockReadOnly(out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a read-only lock without waiting and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseReadLocked<TResult>(Func<T, TResult> func, out TResult result)
        {
            if (objLock.TryLockReadOnly(out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a reentrant read-only lock without waiting.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseReentrantReadLocked(Action<T> action)
        {
            if (objLock.TryLockReentrantReadOnly(out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a reentrant read-only lock without waiting and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseReentrantReadLocked<TResult>(Func<T, TResult> func, out TResult result)
        {
            if (objLock.TryLockReentrantReadOnly(out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a reentrant write lock without waiting.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseReentrantWriteLocked(Action<T> action)
        {
            if (objLock.TryLockReentrant(out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a reentrant write lock without waiting and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseReentrantWriteLocked<TResult>(Func<T, TResult> func, out TResult result)
        {
            if (objLock.TryLockReentrant(out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        // --- Try-based Delegate Lock Methods (with timeout) ---

        /// <summary>
        /// Attempts to execute an action under a write lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseLocked(Action<T> action, TimeSpan timeout)
        {
            if (objLock.TryLock(timeout, out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a write lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseLocked<TResult>(Func<T, TResult> func, TimeSpan timeout, out TResult result)
        {
            if (objLock.TryLock(timeout, out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a read-only lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseReadLocked(Action<T> action, TimeSpan timeout)
        {
            if (objLock.TryLockReadOnly(timeout, out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a read-only lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseReadLocked<TResult>(Func<T, TResult> func, TimeSpan timeout, out TResult result)
        {
            if (objLock.TryLockReadOnly(timeout, out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a reentrant read-only lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseReentrantReadLocked(Action<T> action, TimeSpan timeout)
        {
            if (objLock.TryLockReentrantReadOnly(timeout, out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a reentrant read-only lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseReentrantReadLocked<TResult>(Func<T, TResult> func, TimeSpan timeout, out TResult result)
        {
            if (objLock.TryLockReentrantReadOnly(timeout, out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a reentrant write lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public bool TryUseReentrantWriteLocked(Action<T> action, TimeSpan timeout)
        {
            if (objLock.TryLockReentrant(timeout, out var handle))
            {
                using (handle) action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a reentrant write lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <param name="result">The result of the function if the lock was acquired, or the default value if not.</param>
        /// <returns>True if the lock was acquired and the function was executed; otherwise, false.</returns>
        public bool TryUseReentrantWriteLocked<TResult>(Func<T, TResult> func, TimeSpan timeout, out TResult result)
        {
            if (objLock.TryLockReentrant(timeout, out var handle))
            {
                using (handle) result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        // --- Async Delegate-based Try Lock Methods (with timeout) ---

        /// <summary>
        /// Asynchronously attempts to execute an action under a write lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public async Task<bool> TryUseLockedAsync(Func<T, Task> action, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) await action(Obj).ConfiguredAwait();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Asynchronously attempts to execute a function under a write lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>A tuple indicating success and the result of the function.</returns>
        public async Task<(bool Success, TResult Result)> TryUseLockedAsync<TResult>(Func<T, Task<TResult>> func, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) return (true, await func(Obj).ConfiguredAwait());
            }
            return (false, default);
        }

        /// <summary>
        /// Asynchronously attempts to execute an action under a read-only lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public async Task<bool> TryUseReadLockedAsync(Func<T, Task> action, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReadOnlyAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) await action(Obj).ConfiguredAwait();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Asynchronously attempts to execute a function under a read-only lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>A tuple indicating success and the result of the function.</returns>
        public async Task<(bool Success, TResult Result)> TryUseReadLockedAsync<TResult>(Func<T, Task<TResult>> func, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReadOnlyAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) return (true, await func(Obj).ConfiguredAwait());
            }
            return (false, default);
        }

        /// <summary>
        /// Asynchronously attempts to execute an action under a reentrant read-only lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public async Task<bool> TryUseReentrantReadLockedAsync(Func<T, Task> action, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReentrantReadOnlyAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) await action(Obj).ConfiguredAwait();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Asynchronously attempts to execute a function under a reentrant read-only lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>A tuple indicating success and the result of the function.</returns>
        public async Task<(bool Success, TResult Result)> TryUseReentrantReadLockedAsync<TResult>(Func<T, Task<TResult>> func, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReentrantReadOnlyAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) return (true, await func(Obj).ConfiguredAwait());
            }
            return (false, default);
        }

        /// <summary>
        /// Asynchronously attempts to execute an action under a reentrant write lock within the specified timeout period.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>True if the lock was acquired and the action was executed; otherwise, false.</returns>
        public async Task<bool> TryUseReentrantWriteLockedAsync(Func<T, Task> action, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReentrantAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) await action(Obj).ConfiguredAwait();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Asynchronously attempts to execute a function under a reentrant write lock within the specified timeout period and returns its result if successful.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the lock.</param>
        /// <returns>A tuple indicating success and the result of the function.</returns>
        public async Task<(bool Success, TResult Result)> TryUseReentrantWriteLockedAsync<TResult>(Func<T, Task<TResult>> func, TimeSpan timeout)
        {
            var attempt = await objLock.TryLockReentrantAsync(timeout).ConfiguredAwait();
            if (attempt.Succeeded(out var handle))
            {
                using (handle) return (true, await func(Obj).ConfiguredAwait());
            }
            return (false, default);
        }

        // --- Async Delegate-based Lock Methods (no upgradability) ---

        /// <summary>
        /// Asynchronously executes an action under a write lock.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        public async Task UseLockedAsync(Func<T, Task> action)
        {
            using (await objLock.LockAsync().ConfiguredAwait())
            {
                await action(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes a function under a write lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public async Task<TResult> UseLockedAsync<TResult>(Func<T, Task<TResult>> func)
        {
            using (await objLock.LockAsync().ConfiguredAwait())
            {
                return await func(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes an action under a read-only lock.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        public async Task UseReadLockedAsync(Func<T, Task> action)
        {
            using (await objLock.LockReadOnlyAsync().ConfiguredAwait())
            {
                await action(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes a function under a read-only lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public async Task<TResult> UseReadLockedAsync<TResult>(Func<T, Task<TResult>> func)
        {
            using (await objLock.LockReadOnlyAsync().ConfiguredAwait())
            {
                return await func(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes an action under a write lock.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        public async Task UseWriteLockedAsync(Func<T, Task> action)
        {
            using (await objLock.LockAsync().ConfiguredAwait())
            {
                await action(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes a function under a write lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public async Task<TResult> UseWriteLockedAsync<TResult>(Func<T, Task<TResult>> func)
        {
            using (await objLock.LockAsync().ConfiguredAwait())
            {
                return await func(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes an action under a reentrant read-only lock.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        public async Task UseReentrantReadLockedAsync(Func<T, Task> action)
        {
            using (await objLock.LockReentrantReadOnlyAsync().ConfiguredAwait())
            {
                await action(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes a function under a reentrant read-only lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public async Task<TResult> UseReentrantReadLockedAsync<TResult>(Func<T, Task<TResult>> func)
        {
            using (await objLock.LockReentrantReadOnlyAsync().ConfiguredAwait())
            {
                return await func(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes an action under a reentrant write lock.
        /// </summary>
        /// <param name="action">The async action to execute with the locked object.</param>
        public async Task UseReentrantWriteLockedAsync(Func<T, Task> action)
        {
            using (await objLock.LockReentrantAsync().ConfiguredAwait())
            {
                await action(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Asynchronously executes a function under a reentrant write lock and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="func">The async function to execute with the locked object.</param>
        /// <returns>The result of the function.</returns>
        public async Task<TResult> UseReentrantWriteLockedAsync<TResult>(Func<T, Task<TResult>> func)
        {
            using (await objLock.LockReentrantAsync().ConfiguredAwait())
            {
                return await func(Obj).ConfiguredAwait();
            }
        }

        /// <summary>
        /// Indicates whether the object is currently locked (read or write).
        /// </summary>
        public bool IsLocked => objLock.IsLocked;
    }
}
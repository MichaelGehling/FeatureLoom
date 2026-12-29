using System;
using System.Runtime.CompilerServices;

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Thread-safe wrapper for a reference type, providing read and write locking semantics via
    /// <see cref="MicroLock"/>.
    /// <para>
    /// Supports both eager and lazy initialization. Use the constructor with a factory delegate to
    /// enable lazy creation of the wrapped object.
    /// </para>
    /// <para>
    /// <b>Examples:</b>
    /// <code>
    /// // Eager initialization
    /// var lockedObj = new MicroLocked&lt;MyClass&gt;(new MyClass());
    ///
    /// // Lazy initialization
    /// var lockedLazy = new MicroLocked&lt;MyClass&gt;(() =&gt; new MyClass());
    /// </code>
    /// </para>
    /// <para>
    /// <b>Warning:</b> When using LINQ or deferred-execution queries on the protected object
    /// (e.g., collections), always materialize the result (e.g., with <c>.ToList()</c> or
    /// <c>.ToArray()</c>) inside the lock scope. Do not enumerate or use the query outside the
    /// lock, as this is not thread-safe.
    /// </para>
    /// </summary>
    /// <typeparam name="T">Reference type to be protected by the lock.</typeparam>
    /// <remarks>
    /// <para>
    /// Locking is based on <see cref="MicroLock"/>: waiting threads yield instead of being suspended, so it is intended for
    /// short critical sections. Multiple readers may hold the read lock at the same time; the write lock is exclusive.
    /// </para>
    /// <para>
    /// <b>Not reentrant:</b> calling any locking method of the same instance while the current thread already holds a lock
    /// of it (including a nested read lock while a writer is waiting) deadlocks or, for the try variants, fails.
    /// Do not hold a lock across <c>await</c> points.
    /// </para>
    /// <para>
    /// Handle-based methods return a <see cref="MicroLock.LockHandle"/> that must be disposed exactly once to release the lock;
    /// the returned object must not be used after disposing the handle.
    /// </para>
    /// </remarks>
    public class MicroLocked<T> where T : class
    {
        MicroLock objLock = new MicroLock();

        // The wrapped object. Not a LazyFactoryValue: its implicit conversion works on a copy of the struct,
        // so the created object was never stored and the factory ran on every access.
        T obj;
        // Cleared after the object was created or set.
        Func<T> lazyFactory;
        // Serializes the lazy creation, because it may happen under a shared read lock or without any lock (GetUnlocked).
        MicroValueLock creationLock;

        /// <summary>
        /// Initializes a new instance of <see cref="MicroLocked{T}"/> with the specified object (eager initialization).
        /// </summary>
        /// <param name="obj">The object to be protected by the lock. May be <see langword="null"/>.</param>
        public MicroLocked(T obj)
        {
            this.obj = obj;
        }

        /// <summary>
        /// Initializes a new instance of <see cref="MicroLocked{T}"/> with a factory delegate for lazy initialization.
        /// The wrapped object will be created on first access.
        /// </summary>
        /// <param name="lazyFactory">A delegate that creates the object when first needed.</param>
        /// <remarks>
        /// The factory is called at most once successfully, on the first access to the object (including <see cref="GetUnlocked"/>).
        /// Creation is serialized by an internal creation lock, so concurrent first accesses (e.g. multiple readers) get the same instance.
        /// If the factory throws, the exception is propagated, any lock acquired by the calling method is released and the next access retries.
        /// If the factory returns <see langword="null"/>, the wrapped object stays <see langword="null"/> and the factory is not called again.
        /// Calling <see cref="Set"/> before the first access discards the factory.
        /// </remarks>
        /// <example>
        /// <code>
        /// var lockedLazy = new MicroLocked&lt;MyClass&gt;(() =&gt; new MyClass());
        /// using (lockedLazy.UseWriteLocked(out var obj))
        /// {
        ///     obj.SomeProperty = 42;
        /// }
        /// </code>
        /// </example>
        /// <exception cref="ArgumentNullException"><paramref name="lazyFactory"/> is <see langword="null"/>.</exception>
        public MicroLocked(Func<T> lazyFactory)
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
        // Passed by ref, so a handle that was already handed out via an out parameter is deactivated, too, and cannot release twice.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T ObjOrRelease(ref MicroLock.LockHandle handle) => obj ?? GetOrCreateObj(ref handle);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private T GetOrCreateObj(ref MicroLock.LockHandle handle)
        {
            try
            {
                return GetOrCreateObj();
            }
            catch
            {
                handle.Exit();
                throw;
            }
        }

        /// <summary>
        /// Acquires a write lock and returns the locked object and a lock handle.
        /// <para>
        /// <b>Usage:</b> Use the returned <see cref="MicroLock.LockHandle"/> in a <c>using</c> statement.
        /// The <paramref name="lockedObj"/> must <b>not</b> be used outside the <c>using</c> block.
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the using block. Do not enumerate or use the query outside the lock.
        /// </para>
        /// <example>
        /// <code>
        /// using (lockedObj.UseWriteLocked(out var obj))
        /// {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// }
        /// // Do NOT use obj or a deferred query here!
        /// </code>
        /// </example>
        /// </summary>
        /// <param name="lockedObj">The object protected by the write lock. Only valid within the using block.</param>
        /// <returns>A <see cref="MicroLock.LockHandle"/> that must be disposed to release the lock.</returns>
        public MicroLock.LockHandle UseWriteLocked(out T lockedObj)
        {
            MicroLock.LockHandle handle = objLock.Lock();
            lockedObj = ObjOrRelease(ref handle);
            return handle;
        }

        /// <summary>
        /// Acquires a read-only lock and returns the locked object and a lock handle.
        /// <para>
        /// <b>Usage:</b> Use the returned <see cref="MicroLock.LockHandle"/> in a <c>using</c> statement.
        /// The <paramref name="readLockedObj"/> must <b>not</b> be used outside the <c>using</c> block.
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the using block. Do not enumerate or use the query outside the lock.
        /// </para>
        /// <example>
        /// <code>
        /// using (lockedObj.UseReadLocked(out var obj))
        /// {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// }
        /// // Do NOT use obj or a deferred query here!
        /// </code>
        /// </example>
        /// </summary>
        /// <param name="readLockedObj">The object protected by the read lock. Only valid within the using block.</param>
        /// <returns>A <see cref="MicroLock.LockHandle"/> that must be disposed to release the lock.</returns>
        public MicroLock.LockHandle UseReadLocked(out T readLockedObj)
        {
            MicroLock.LockHandle handle = objLock.LockReadOnly();
            readLockedObj = ObjOrRelease(ref handle);
            return handle;
        }

        /// <summary>
        /// Sets the wrapped object under a write lock.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// lockedObj.Set(newObj);
        /// </code>
        /// </para>
        /// </summary>
        /// <param name="obj">The new object to set. May be <see langword="null"/>.</param>
        /// <remarks>
        /// Blocks until the write lock is acquired. A pending lazy factory is discarded.
        /// Not reentrant: calling it while the current thread holds a lock of this instance deadlocks.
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
        /// <para>
        /// <b>Warning:</b> This method is not thread-safe. Only use if you can guarantee external synchronization.
        /// </para>
        /// </summary>
        /// <returns>The wrapped object (may be <see langword="null"/>).</returns>
        /// <remarks>
        /// If the object was not created yet, the lazy factory is invoked (serialized by the internal creation lock, but without the <see cref="MicroLock"/>).
        /// </remarks>
        public T GetUnlocked() => Obj;

        /// <summary>
        /// Attempts to acquire a write lock and returns the locked object and lock handle if successful.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// if (lockedObj.TryUseLocked(out var handle, out var obj))
        /// using (handle)
        /// {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// }
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the using block. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <param name="lockHandle">The lock handle to be disposed if lock is acquired.</param>
        /// <param name="lockedObj">The object protected by the write lock. Only valid within the using block.</param>
        /// <returns>True if the lock was acquired, otherwise false.</returns>
        public bool TryUseLocked(out MicroLock.LockHandle lockHandle, out T lockedObj)
        {
            if (objLock.TryLock(out lockHandle))
            {
                lockedObj = ObjOrRelease(ref lockHandle);
                return true;
            }
            else
            {
                lockedObj = null;
                return false;
            }
        }

        /// <summary>
        /// Attempts to acquire a read-only lock and returns the locked object and lock handle if successful.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// if (lockedObj.TryUseReadLocked(out var handle, out var obj))
        /// using (handle)
        /// {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// }
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the using block. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <param name="lockHandle">The lock handle to be disposed if lock is acquired.</param>
        /// <param name="readLockedObj">The object protected by the read lock. Only valid within the using block.</param>
        /// <returns>True if the lock was acquired, otherwise false.</returns>
        public bool TryUseReadLocked(out MicroLock.LockHandle lockHandle, out T readLockedObj)
        {
            if (objLock.TryLockReadOnly(out lockHandle))
            {
                readLockedObj = ObjOrRelease(ref lockHandle);
                return true;
            }
            else
            {
                readLockedObj = null;
                return false;
            }
        }

        /// <summary>
        /// Executes an action under a write lock.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// lockedObj.UseLocked(obj => {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// });
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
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
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// var snapshot = lockedObj.UseLocked(obj => obj.Where(x =&gt; x.IsActive).ToList()); // Safe
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <typeparam name="TResult">The result type.</typeparam>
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
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// lockedObj.UseReadLocked(obj => {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// });
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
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
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// var snapshot = lockedObj.UseReadLocked(obj => obj.Where(x =&gt; x.IsActive).ToList()); // Safe
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <typeparam name="TResult">The result type.</typeparam>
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
        /// Attempts to execute an action under a write lock.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// lockedObj.TryUseLocked(obj => {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// });
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <returns>True if the lock was acquired and the action executed, otherwise false.</returns>
        public bool TryUseLocked(Action<T> action)
        {
            if (objLock.TryLock(out var lockHandle))
            using (lockHandle)
            {            
                action(Obj);
                return true;            
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a write lock within the specified timeout.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for the write lock.</param>
        /// <returns>True if the lock was acquired and the action executed within the timeout; otherwise false.</returns>
        public bool TryUseLocked(Action<T> action, TimeSpan timeout)
        {
            if (objLock.TryLock(out var lockHandle, timeout))
            using (lockHandle)
            {
                action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a write lock and returns its result.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// if (lockedObj.TryUseLocked(obj => obj.Where(x =&gt; x.IsActive).ToList(), out var snapshot))
        /// {
        ///     // use snapshot
        /// }
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <typeparam name="TResult">The result type.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if lock was acquired.</param>
        /// <returns>True if the lock was acquired and the function executed, otherwise false.</returns>
        public bool TryUseLocked<TResult>(Func<T, TResult> func, out TResult result)
        {
            if (objLock.TryLock(out var lockHandle))
            using (lockHandle)
            {
                result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a write lock within the specified timeout and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The result type.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if the lock was acquired; otherwise <c>default</c>.</param>
        /// <param name="timeout">The maximum time to wait for the write lock.</param>
        /// <returns>True if the lock was acquired and the function executed within the timeout; otherwise false.</returns>
        public bool TryUseLocked<TResult>(Func<T, TResult> func, out TResult result, TimeSpan timeout)
        {
            if (objLock.TryLock(out var lockHandle, timeout))
            using (lockHandle)
            {
                result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a read-only lock.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// lockedObj.TryUseReadLocked(obj => {
        ///     var snapshot = obj.Where(x =&gt; x.IsActive).ToList(); // Safe
        /// });
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <returns>True if the lock was acquired and the action executed, otherwise false.</returns>
        public bool TryUseReadLocked(Action<T> action)
        {
            if (objLock.TryLockReadOnly(out var lockHandle))
            using (lockHandle)
            {
                action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute an action under a read-only lock within the specified timeout.
        /// </summary>
        /// <param name="action">The action to execute with the locked object.</param>
        /// <param name="timeout">The maximum time to wait for a read lock.</param>
        /// <returns>True if the lock was acquired and the action executed within the timeout; otherwise false.</returns>
        public bool TryUseReadLocked(Action<T> action, TimeSpan timeout)
        {
            if (objLock.TryLockReadOnly(out var lockHandle, timeout))
            using (lockHandle)
            {
                action(Obj);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a read-only lock and returns its result.
        /// <para>
        /// <b>Usage:</b>
        /// <code>
        /// if (lockedObj.TryUseReadLocked(obj => obj.Where(x =&gt; x.IsActive).ToList(), out var snapshot))
        /// {
        ///     // use snapshot
        /// }
        /// </code>
        /// </para>
        /// <para>
        /// <b>Warning:</b> When using LINQ or deferred-execution queries on the locked object, always materialize the result (e.g., with <c>.ToList()</c> or <c>.ToArray()</c>) inside the delegate. Do not enumerate or use the query outside the lock.
        /// </para>
        /// </summary>
        /// <typeparam name="TResult">The result type.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if lock was acquired.</param>
        /// <returns>True if the lock was acquired and the function executed, otherwise false.</returns>
        public bool TryUseReadLocked<TResult>(Func<T, TResult> func, out TResult result)
        {
            if (objLock.TryLockReadOnly(out var lockHandle))
            using (lockHandle)
            {
                result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Attempts to execute a function under a read-only lock within the specified timeout and returns its result.
        /// </summary>
        /// <typeparam name="TResult">The result type.</typeparam>
        /// <param name="func">The function to execute with the locked object.</param>
        /// <param name="result">The result of the function if the lock was acquired; otherwise <c>default</c>.</param>
        /// <param name="timeout">The maximum time to wait for a read lock.</param>
        /// <returns>True if the lock was acquired and the function executed within the timeout; otherwise false.</returns>
        public bool TryUseReadLocked<TResult>(Func<T, TResult> func, out TResult result, TimeSpan timeout)
        {
            if (objLock.TryLockReadOnly(out var lockHandle, timeout))
            using (lockHandle)
            {
                result = func(Obj);
                return true;
            }
            result = default;
            return false;
        }

        /// <summary>
        /// Indicates whether the object is currently locked
        /// <para>
        /// <b>Note:</b> This property is for diagnostics only and should not be used for lock-free logic.
        /// </para>
        /// </summary>
        public bool IsLocked => objLock.IsLocked;
    }
}

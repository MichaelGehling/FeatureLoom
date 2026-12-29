using FeatureLoom.MessageFlow;
using System;
using System.Threading;

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Holds a value that is shared between parallel contexts. The value can only be accessed via a read or write
    /// handle, which holds the internal <see cref="FeatureLock"/> (many readers or one writer). Other contexts can
    /// subscribe to <see cref="UpdateNotifications"/> to react on changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handles are structs to avoid allocations and must always be disposed, preferably by a <c>using</c>
    /// statement. A handle that is never disposed keeps the lock and blocks all further access permanently.
    /// </para>
    /// <code>
    /// using (var access = sharedData.GetWriteAccess())
    /// {
    ///     access.SetValue(access.Value + 1);
    /// }
    /// </code>
    /// <para>
    /// Finishing a write access sends a <see cref="SharedDataUpdateNotification"/> after the lock was released,
    /// unless <see cref="WriteHandle.SuppressPublishUpdate"/> was called. The originator id passed to
    /// <see cref="GetWriteAccess(long)"/> is forwarded in the notification, so subscribers can e.g. ignore their own
    /// changes. If <typeparamref name="T"/> is a reference type, changes to the referenced object made outside of a
    /// write handle are neither synchronized nor notified.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type of the shared value.</typeparam>
    public class SharedData<T> : ISharedData
    {
        private FeatureLock myLock = new FeatureLock();
        private T value;
        private Sender<SharedDataUpdateNotification> updateSender;
        // Kept here instead of in the WriteHandle, so copies of the handle (e.g. the one passed to WithWriteAccess's
        // action) share it. Only accessed while holding the write lock.
        private bool suppressPublish;

        /// <summary>
        /// Creates shared data with an initial value.
        /// </summary>
        /// <param name="value">The initial value.</param>
        public SharedData(T value)
        {
            this.value = value;
        }

        /// <summary>
        /// Sends a <see cref="SharedDataUpdateNotification"/> each time a write access is finished without
        /// <see cref="WriteHandle.SuppressPublishUpdate"/>. The notification is sent synchronously by the disposing
        /// thread after the lock was released.
        /// </summary>
        public IMessageSource<SharedDataUpdateNotification> UpdateNotifications
        {
            get
            {
                var sender = Volatile.Read(ref updateSender);
                if (sender != null) return sender;
                // Atomic publication, so concurrent first subscribers can't end up on different senders.
                sender = new Sender<SharedDataUpdateNotification>();
                return Interlocked.CompareExchange(ref updateSender, sender, null) ?? sender;
            }
        }

        /// <summary>
        /// The runtime type of the current value, or <typeparamref name="T"/> if the value is <c>null</c>.
        /// Read without taking the lock.
        /// </summary>
        public Type ValueType => value?.GetType() ?? typeof(T);

        private void PublishUpdate(long updateOriginatorId)
        {
            Volatile.Read(ref updateSender)?.Send(new SharedDataUpdateNotification(this, updateOriginatorId));
        }

        /// <summary>
        /// Waits for exclusive access and returns a handle to read and change the value. The handle must be disposed.
        /// </summary>
        /// <param name="updateOriginatorId">Forwarded in the update notification to identify the writer.</param>
        /// <returns>The write handle holding the lock.</returns>
        public WriteHandle GetWriteAccess(long updateOriginatorId = -1) => new WriteHandle(myLock.Lock(), this, updateOriginatorId);

        /// <summary>
        /// Waits for shared read access and returns a handle to read the value. The handle must be disposed.
        /// Several readers may hold access at the same time.
        /// </summary>
        /// <returns>The read handle holding the read lock.</returns>
        public ReadHandle GetReadAccess() => new ReadHandle(myLock.LockReadOnly(), this);

        /// <summary>
        /// Executes <paramref name="writeAction"/> with write access and finishes the access afterwards. The update
        /// notification is also sent if the action throws, unless it called <see cref="WriteHandle.SuppressPublishUpdate"/>.
        /// The action must not dispose the handle.
        /// </summary>
        /// <param name="writeAction">The action that reads or changes the value.</param>
        /// <param name="updateOriginatorId">Forwarded in the update notification to identify the writer.</param>
        public void WithWriteAccess(Action<WriteHandle> writeAction, long updateOriginatorId = -1)
        {
            using (var writer = this.GetWriteAccess(updateOriginatorId)) writeAction(writer);
        }

        /// <summary>
        /// Executes <paramref name="readAction"/> with read access and finishes the access afterwards.
        /// The action must not dispose the handle.
        /// </summary>
        /// <param name="readAction">The action that reads the value.</param>
        public void WithReadAccess(Action<ReadHandle> readAction)
        {
            using (var reader = this.GetReadAccess()) readAction(reader);
        }

        /// <summary>
        /// Provides read and write access to the shared data while holding the write lock.
        /// </summary>
        /// <remarks>
        /// Must be disposed, preferably by a <c>using</c> statement; otherwise the shared data stays locked permanently.
        /// Disposing releases the lock and then sends the update notification, unless
        /// <see cref="SuppressPublishUpdate"/> was called. Disposing twice and disposing a default handle do nothing.
        /// A struct is used instead of a class (which could release the lock in a finalizer) to avoid an allocation
        /// for every access. Copies of a handle (e.g. the one passed to the action of
        /// <see cref="SharedData{T}.WithWriteAccess"/>) refer to the same access; only one of
        /// them may be disposed, and none may be used after that.
        /// </remarks>
        public struct WriteHandle : IDisposable
        {
            private FeatureLock.LockHandle myLock;
            private SharedData<T> shared;
            private readonly long updateOriginatorId;

            /// <summary>
            /// The current value. Throws a <see cref="NullReferenceException"/> on a disposed or default handle.
            /// </summary>
            public T Value
            {
                get => shared.value;
                // No setter: a struct used as using-variable is read-only, so a property setter couldn't be called.
            }

            /// <summary>
            /// Replaces the value. Throws a <see cref="NullReferenceException"/> on a disposed or default handle.
            /// </summary>
            /// <param name="newValue">The new value.</param>
            public void SetValue(T newValue) => shared.value = newValue;

            /// <summary>
            /// Prevents that finishing this write access sends an update notification. Does nothing on a disposed or
            /// default handle.
            /// </summary>
            public void SuppressPublishUpdate()
            {
                if (shared != null) shared.suppressPublish = true;
            }

            /// <summary>
            /// Creates a handle. Intended for <see cref="SharedData{T}.GetWriteAccess(long)"/>; use that instead.
            /// </summary>
            /// <param name="myLock">The acquired write lock of <paramref name="shared"/>.</param>
            /// <param name="shared">The shared data.</param>
            /// <param name="updateOriginatorId">Forwarded in the update notification.</param>
            public WriteHandle(FeatureLock.LockHandle myLock, SharedData<T> shared, long updateOriginatorId)
            {
                this.myLock = myLock;
                this.shared = shared;
                this.updateOriginatorId = updateOriginatorId;
            }

            /// <summary>
            /// Releases the write lock and sends the update notification if not suppressed.
            /// </summary>
            public void Dispose()
            {
                var sharedData = shared;
                shared = null;
                if (sharedData == null)
                {
                    myLock.Dispose();
                    return;
                }

                // Read and reset the flag before releasing the lock; afterwards it belongs to the next writer.
                bool publish = !sharedData.suppressPublish;
                sharedData.suppressPublish = false;
                myLock.Dispose();
                if (publish) sharedData.PublishUpdate(updateOriginatorId);
            }
        }

        /// <summary>
        /// Provides read access to the shared data while holding the read lock.
        /// </summary>
        /// <remarks>
        /// Must be disposed, preferably by a <c>using</c> statement; otherwise writers are blocked permanently.
        /// Disposing twice and disposing a default handle do nothing. Copies of a handle refer to the same access; only
        /// one of them may be disposed.
        /// </remarks>
        public struct ReadHandle : IDisposable
        {
            private FeatureLock.LockHandle myLock;
            private SharedData<T> shared;

            /// <summary>
            /// The current value. Throws a <see cref="NullReferenceException"/> on a disposed or default handle.
            /// </summary>
            public T Value
            {
                get => shared.value;
            }

            /// <summary>
            /// Creates a handle. Intended for <see cref="SharedData{T}.GetReadAccess"/>; use that instead.
            /// </summary>
            /// <param name="myLock">The acquired read lock of <paramref name="shared"/>.</param>
            /// <param name="shared">The shared data.</param>
            public ReadHandle(FeatureLock.LockHandle myLock, SharedData<T> shared)
            {
                this.myLock = myLock;
                this.shared = shared;
            }

            /// <summary>
            /// Releases the read lock.
            /// </summary>
            public void Dispose()
            {
                myLock.Dispose();
                shared = null;
            }
        }
    }

    /// <summary>
    /// Type-independent view on <see cref="SharedData{T}"/>, e.g. for handling update notifications of differently
    /// typed shared data.
    /// </summary>
    public interface ISharedData
    {
        /// <summary>The runtime type of the current value, or the declared value type if the value is <c>null</c>.</summary>
        Type ValueType { get; }

        /// <summary>Sends a notification each time the shared data was changed.</summary>
        IMessageSource<SharedDataUpdateNotification> UpdateNotifications { get; }
    }

    /// <summary>
    /// Sent by <see cref="SharedData{T}.UpdateNotifications"/> after a write access was finished.
    /// </summary>
    public readonly struct SharedDataUpdateNotification
    {
        /// <summary>The changed shared data.</summary>
        public readonly ISharedData sharedData;

        /// <summary>The originator id passed to <see cref="SharedData{T}.GetWriteAccess(long)"/> (default: -1).</summary>
        public readonly long originatorId;

        /// <summary>
        /// Creates a notification.
        /// </summary>
        /// <param name="sharedData">The changed shared data.</param>
        /// <param name="originatorId">Identifies the writer.</param>
        public SharedDataUpdateNotification(ISharedData sharedData, long originatorId)
        {
            this.sharedData = sharedData;
            this.originatorId = originatorId;
        }
    }
}
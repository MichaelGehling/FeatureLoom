using FeatureLoom.MessageFlow;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using FeatureLoom.Collections;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Attaches metadata (key/value data), a unique <see cref="ObjectHandle"/> and update notifications to arbitrary reference type objects
    /// without keeping them alive (based on <see cref="ConditionalWeakTable{TKey, TValue}"/>).
    /// Usually accessed via <see cref="MetaDataExtensions"/> or <see cref="ObjectHandle"/>.
    /// </summary>
    /// <remarks>
    /// All static members are thread-safe. When an object with metadata is garbage collected, its <see cref="MetaData"/> instance is finalized:
    /// the handle is removed, <see cref="UpdateSender"/> sends an <see cref="ObjectHandleInfo"/> with <see cref="ObjectHandleInfo.removing"/> = true
    /// and <see cref="MetaDataUpdateSender"/> sends a <see cref="DestructionInfo"/> (both on the finalizer thread).
    /// </remarks>
    public class MetaData
    {
        private static ConditionalWeakTable<object, MetaData> objects = new ConditionalWeakTable<object, MetaData>();
        private static Dictionary<long, WeakReference<MetaData>> handles = new Dictionary<long, WeakReference<MetaData>>();
        private static FeatureLock handlesLock = new FeatureLock();
        private static long handleIdCounter = 0;
        private static LazyValue<Sender<ObjectHandleInfo>> globalUpdateSender;

        private readonly ObjectHandle handle;
        private LazyDictionary<string, object> data;
        private readonly WeakReference<object> objRef;
        private MicroLock objLock = new MicroLock();
        private LazyValue<Sender> metaDataUpdateSender;

        /// <summary>
        /// Global sender that notifies when a handle is created (<see cref="ObjectHandleInfo.removing"/> = false) or removed
        /// after the object was collected (<see cref="ObjectHandleInfo.removing"/> = true, sent on the finalizer thread).
        /// </summary>
        public static Sender<ObjectHandleInfo> UpdateSender => globalUpdateSender.Obj;

        /// <summary>
        /// Per-object sender that sends a <see cref="MetaDataUpdateInfo"/> when metadata is set via <see cref="SetMetaData{D}(object, string, D)"/>
        /// and a <see cref="DestructionInfo"/> when the metadata is finalized (on the finalizer thread).
        /// </summary>
        public Sender MetaDataUpdateSender => metaDataUpdateSender.Obj;

        /// <summary>
        /// Creates a new metadata instance with a new handle for the given object. Use <see cref="GetOrCreate(object)"/> instead.
        /// </summary>
        /// <param name="obj">The object to which the metadata belongs.</param>
        protected MetaData(object obj)
        {
            objRef = new WeakReference<object>(obj);
            handle = new ObjectHandle(Interlocked.Increment(ref handleIdCounter));
        }        

        /// <summary>
        /// Removes the handle and sends the removal (<see cref="UpdateSender"/>) and destruction (<see cref="MetaDataUpdateSender"/>) notifications.
        /// </summary>
        ~MetaData()
        {
            using (handlesLock.Lock())
            {
                handles.Remove(handle.id);
            }

            // Notifications are sent outside the lock, because receivers (e.g. destructors attached via AttachDestructor)
            // may access MetaData again and FeatureLock.Lock() is not reentrant (would deadlock the finalizer thread).
            globalUpdateSender.ObjIfExists?.Send(new ObjectHandleInfo(handle, true));
            metaDataUpdateSender.ObjIfExists?.Send(new DestructionInfo());
        }

        /// <summary>
        /// Tries to get the runtime type of the object referenced by the handle.
        /// </summary>
        /// <param name="handle">The object handle.</param>
        /// <param name="type">The type of the object, or null on failure.</param>
        /// <returns>true if the object still exists; otherwise false.</returns>
        public static bool TryGetObjectType(ObjectHandle handle, out Type type)
        {
            using (handlesLock.LockReadOnly())
            {
                type = default;
                return handles.TryGetValue(handle.id, out WeakReference<MetaData> metaDataRef) && metaDataRef.TryGetTarget(out MetaData metaData) && metaData.TryGetObjectType(out type);
            }
        }

        /// <summary>
        /// Checks if the handle is registered.
        /// </summary>
        /// <remarks>
        /// The handle is only removed when the metadata of a collected object is finalized, so this may still return true for a short time
        /// after the object became unreachable. Use <see cref="TryGetObject{T}(ObjectHandle, out T)"/> to check if the object is still alive.
        /// </remarks>
        /// <param name="handle">The object handle.</param>
        /// <returns>true if the handle is registered; otherwise false.</returns>
        public static bool Exists(ObjectHandle handle)
        {
            using (handlesLock.LockReadOnly())
            {
                return handles.ContainsKey(handle.id);
            }
        }

        /// <summary>
        /// Message sent by <see cref="UpdateSender"/> when a handle is created or removed.
        /// </summary>
        public readonly struct ObjectHandleInfo
        {
            /// <summary>
            /// The affected handle.
            /// </summary>
            public readonly ObjectHandle handle;

            /// <summary>
            /// True if the handle was removed (object collected), false if it was created.
            /// </summary>
            public readonly bool removing;

            /// <summary>
            /// Creates a new handle info message.
            /// </summary>
            /// <param name="handle">The affected handle.</param>
            /// <param name="removing">True if the handle was removed, false if it was created.</param>
            public ObjectHandleInfo(ObjectHandle handle, bool removing)
            {
                this.handle = handle;
                this.removing = removing;
            }
        }

        /// <summary>
        /// Ensures that metadata and a handle exist for the object (same as <see cref="GetHandle(object)"/> without returning the handle).
        /// </summary>
        /// <param name="obj">The object to register.</param>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null.</exception>
        public static void Register(object obj)
        {
            GetHandle(obj);
        }

        /// <summary>
        /// Detaches the metadata from the object. Subsequent calls to <see cref="GetHandle(object)"/> create a new handle and
        /// previously set metadata is not accessible via the object anymore. Does nothing if the object has no metadata.
        /// </summary>
        /// <remarks>
        /// The old handle stays registered until the old metadata is garbage collected and finalized. Finalization sends
        /// <see cref="DestructionInfo"/>, so destructors attached via <see cref="MetaDataExtensions.AttachDestructor{T}(T, Action{T})"/>
        /// are invoked although the object may still be alive.
        /// </remarks>
        /// <param name="obj">The object to unregister.</param>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null.</exception>
        public static void Unregister(object obj)
        {
            objects.Remove(obj);
        }

        /// <summary>
        /// Message sent by <see cref="MetaDataUpdateSender"/> when metadata was set.
        /// </summary>
        public readonly struct MetaDataUpdateInfo
        {
            /// <summary>
            /// The handle of the object whose metadata was updated.
            /// </summary>
            public readonly ObjectHandle handle;

            /// <summary>
            /// The key of the updated metadata entry.
            /// </summary>
            public readonly string updatedKey;

            /// <summary>
            /// Creates a new metadata update message.
            /// </summary>
            /// <param name="handle">The handle of the object whose metadata was updated.</param>
            /// <param name="updatedKey">The key of the updated metadata entry.</param>
            public MetaDataUpdateInfo(ObjectHandle handle, string updatedKey)
            {
                this.handle = handle;
                this.updatedKey = updatedKey;
            }
        }

        /// <summary>
        /// Message sent by <see cref="MetaDataUpdateSender"/> on the finalizer thread when the metadata is finalized.
        /// </summary>
        public readonly struct DestructionInfo
        {

        }

        /// <summary>
        /// Tries to get the runtime type of the object this metadata belongs to.
        /// </summary>
        /// <param name="type">The type of the object, or null if it was collected.</param>
        /// <returns>true if the object is still alive; otherwise false.</returns>
        protected bool TryGetObjectType(out Type type)
        {
            type = default;
            if (!objRef.TryGetTarget(out object target)) return false;
            type = target.GetType();
            return true;
        }

        /// <summary>
        /// Gets the metadata of the object, creating it (incl. a new handle) if it does not exist yet.
        /// Concurrent calls for the same object return the same instance.
        /// </summary>
        /// <remarks>If created, <see cref="UpdateSender"/> sends an <see cref="ObjectHandleInfo"/> with <see cref="ObjectHandleInfo.removing"/> = false.</remarks>
        /// <param name="obj">The object.</param>
        /// <returns>The metadata of the object.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null.</exception>
        public static MetaData GetOrCreate(object obj)
        {
            if (objects.TryGetValue(obj, out MetaData metaData)) return metaData;

            // Re-check under the lock, because concurrent callers may create the MetaData for the same object.
            using (handlesLock.Lock())
            {
                if (objects.TryGetValue(obj, out metaData)) return metaData;

                metaData = new MetaData(obj);
                objects.Add(obj, metaData);
                handles[metaData.handle.id] = new WeakReference<MetaData>(metaData);
            }

            globalUpdateSender.ObjIfExists?.Send(new ObjectHandleInfo(metaData.handle, false));

            return metaData;
        }

        /// <summary>
        /// Gets the handle of the object, creating metadata and handle if necessary. Repeated calls return the same handle.
        /// </summary>
        /// <param name="obj">The object.</param>
        /// <returns>The handle of the object.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null.</exception>
        public static ObjectHandle GetHandle(object obj)
        {
            return GetOrCreate(obj).handle;
        }

        /// <summary>
        /// Tries to get the object referenced by the handle.
        /// </summary>
        /// <typeparam name="T">The expected type of the object.</typeparam>
        /// <param name="handle">The object handle.</param>
        /// <param name="obj">The object, or null on failure.</param>
        /// <returns>true if the object is still alive and of type <typeparamref name="T"/>; otherwise false.</returns>
        public static bool TryGetObject<T>(ObjectHandle handle, out T obj) where T : class
        {
            using (handlesLock.LockReadOnly())
            {
                obj = null;
                if (!handles.TryGetValue(handle.id, out WeakReference<MetaData> metaDataRef)) return false;
                if (!metaDataRef.TryGetTarget(out MetaData metaData)) return false;
                if (!metaData.objRef.TryGetTarget(out object untyped)) return false;
                if (!(untyped is T typed)) return false;

                obj = typed;
                return true;
            }
        }

        /// <summary>
        /// Sets a metadata value for the object (overwriting an existing value with the same key) and sends a
        /// <see cref="MetaDataUpdateInfo"/> via <see cref="MetaDataUpdateSender"/>.
        /// </summary>
        /// <typeparam name="D">The type of the metadata value.</typeparam>
        /// <param name="obj">The object.</param>
        /// <param name="key">The metadata key. Must not be null.</param>
        /// <param name="data">The metadata value.</param>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null.</exception>
        public static void SetMetaData<D>(object obj, string key, D data)
        {
            var metaData = GetOrCreate(obj);
            using (metaData.objLock.Lock()) metaData.data[key] = data;

            metaData.metaDataUpdateSender.ObjIfExists?.Send(new MetaDataUpdateInfo(metaData.handle, key));
        }

        /// <summary>
        /// Tries to get a metadata value of the object. Does not create metadata if the object has none.
        /// </summary>
        /// <typeparam name="D">The expected type of the metadata value.</typeparam>
        /// <param name="obj">The object.</param>
        /// <param name="key">The metadata key. Must not be null.</param>
        /// <param name="data">The metadata value, or default on failure.</param>
        /// <returns>true if a value with the given key exists and is of type <typeparamref name="D"/>; otherwise false.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null.</exception>
        public static bool TryGetMetaData<D>(object obj, string key, out D data)
        {
            data = default;
            if (!objects.TryGetValue(obj, out MetaData metaData)) return false;
            using (metaData.objLock.LockReadOnly())
            {
                if (!metaData.data.TryGetValue(key, out object untypedData)) return false;
                if (!(untypedData is D typedData)) return false;
                
                data = typedData;
                return true;
            }
        }
    }
}
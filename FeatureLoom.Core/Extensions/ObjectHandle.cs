using System;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// A lightweight, process-unique identifier for an object, created via <see cref="MetaData.GetHandle(object)"/> or
    /// <see cref="MetaDataExtensions.GetHandle{T}(T)"/>. The handle does not keep the object alive; it can be used to look up the object
    /// and its metadata as long as the object was not garbage collected (or unregistered).
    /// </summary>
    /// <remarks>
    /// Handle ids are never reused within a process. <c>default(ObjectHandle)</c> equals <see cref="Invalid"/> (id 0).
    /// Equality is based on the id only.
    /// </remarks>
    public readonly struct ObjectHandle : IEquatable<ObjectHandle>
    {
        /// <summary>
        /// The numeric id of the handle. 0 is the invalid handle.
        /// </summary>
        public readonly long id;

        /// <summary>
        /// The invalid handle (id 0), which never refers to an object.
        /// </summary>
        public static ObjectHandle Invalid => new ObjectHandle(0);

        /// <summary>
        /// True if the id is 0. Says nothing about whether the referenced object still exists (see <see cref="ObjExists"/>).
        /// </summary>
        public bool IsInvalid => id == 0;

        /// <summary>
        /// True if the id is not 0. Says nothing about whether the referenced object still exists (see <see cref="ObjExists"/>).
        /// </summary>
        public bool IsValid => id != 0;

        /// <summary>
        /// Creates a handle with the given id. Normally handles are obtained via <see cref="MetaData.GetHandle(object)"/>;
        /// a manually created id only refers to an object if such a handle was issued before.
        /// </summary>
        /// <param name="id">The handle id.</param>
        public ObjectHandle(long id)
        {
            this.id = id;
        }

        /// <summary>
        /// Returns the id as string.
        /// </summary>
        /// <returns>The id formatted with the current culture.</returns>
        public override string ToString()
        {
            return id.ToString();
        }

        /// <summary>
        /// Tries to get the object referenced by this handle.
        /// </summary>
        /// <typeparam name="T">The expected type of the object.</typeparam>
        /// <param name="obj">The object, or null on failure.</param>
        /// <returns>true if the object still exists and is of type <typeparamref name="T"/>; otherwise false.</returns>
        public bool TryGetObject<T>(out T obj) where T : class => MetaData.TryGetObject(this, out obj);

        /// <summary>
        /// Gets the object referenced by this handle.
        /// </summary>
        /// <typeparam name="T">The expected type of the object.</typeparam>
        /// <returns>The object, or null if it does not exist anymore or is not of type <typeparamref name="T"/>.</returns>
        public T GetObject<T>() where T : class
        {
            if (MetaData.TryGetObject(this, out T obj)) return obj;
            else return null;
        }

        /// <summary>
        /// Sets metadata on the referenced object (see <see cref="MetaData.SetMetaData{D}(object, string, D)"/>).
        /// </summary>
        /// <typeparam name="D">The type of the metadata value.</typeparam>
        /// <param name="key">The metadata key.</param>
        /// <param name="data">The metadata value. Overwrites an existing value with the same key.</param>
        /// <returns>true if the object still exists and the metadata was set; otherwise false.</returns>
        public bool TrySetMetaData<D>(string key, D data)
        {            
            if (!TryGetObject(out object obj)) return false;
            obj.SetMetaData(key, data);
            return true;
        }

        /// <summary>
        /// Tries to get metadata from the referenced object (see <see cref="MetaData.TryGetMetaData{D}(object, string, out D)"/>).
        /// </summary>
        /// <typeparam name="D">The expected type of the metadata value.</typeparam>
        /// <param name="key">The metadata key.</param>
        /// <param name="data">The metadata value, or default on failure.</param>
        /// <returns>true if the object exists and has metadata with the given key and type; otherwise false.</returns>
        public bool TryGetMetaData<D>(string key, out D data)
        {
            data = default;
            if (!TryGetObject(out object obj)) return false;
            return obj.TryGetMetaData(key, out data);
        }

        /// <summary>
        /// Checks if the handle is still registered (see <see cref="MetaData.Exists(ObjectHandle)"/>).
        /// </summary>
        /// <remarks>The handle is removed when the metadata of a collected object is finalized, so this may still return true
        /// shortly after the object became unreachable.</remarks>
        /// <returns>true if the handle is registered; otherwise false.</returns>
        public bool ObjExists() => MetaData.Exists(this);

        /// <summary>
        /// Compares the ids of both handles.
        /// </summary>
        /// <param name="other">The other handle.</param>
        /// <returns>true if both ids are equal.</returns>
        public bool Equals(ObjectHandle other)
        {
            return id == other.id;
        }

        /// <summary>
        /// Returns true if <paramref name="obj"/> is an <see cref="ObjectHandle"/> with the same id.
        /// </summary>
        /// <param name="obj">The object to compare with.</param>
        /// <returns>true if equal; otherwise false.</returns>
        public override bool Equals(object obj)
        {
            if (!(obj is ObjectHandle otherHandle)) return false;
            return this.Equals(otherHandle);
        }

        /// <summary>
        /// Returns the hash code of the id.
        /// </summary>
        /// <returns>The hash code.</returns>
        public override int GetHashCode()
        {
            return id.GetHashCode();            
        }

        /// <summary>
        /// Returns true if both handles have the same id.
        /// </summary>
        /// <param name="handle1">The first handle.</param>
        /// <param name="handle2">The second handle.</param>
        /// <returns>true if equal.</returns>
        public static bool operator ==(ObjectHandle handle1, ObjectHandle handle2)
        {
            return handle1.Equals(handle2);
        }

        /// <summary>
        /// Returns true if the handles have different ids.
        /// </summary>
        /// <param name="handle1">The first handle.</param>
        /// <param name="handle2">The second handle.</param>
        /// <returns>true if not equal.</returns>
        public static bool operator !=(ObjectHandle handle1, ObjectHandle handle2)
        {
            return !handle1.Equals(handle2);
        }

        /// <summary>
        /// Converts an id to a handle.
        /// </summary>
        /// <param name="id">The handle id.</param>
        public static implicit operator ObjectHandle(long id) => new ObjectHandle(id);
    }
}
using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Generic deserializer abstraction. There is no implementation in FeatureLoom yet.
    /// </summary>
    /// <remarks>Preliminary: under review and may be removed or changed.</remarks>
    public interface IDeserializer
    {
        /// <summary>Tries to deserialize an object from bytes.</summary>
        /// <param name="data">The serialized data.</param>
        /// <param name="obj">The deserialized object on success.</param>
        /// <returns>True if deserialization succeeded, otherwise false.</returns>
        bool TryDeserialize<T>(byte[] data, out T obj);
        /// <summary>Tries to deserialize an object from a string.</summary>
        /// <param name="data">The serialized data.</param>
        /// <param name="obj">The deserialized object on success.</param>
        /// <returns>True if deserialization succeeded, otherwise false.</returns>
        bool TryDeserialize<T>(string data, out T obj);
        /// <summary>Tries to deserialize an object from a stream.</summary>
        /// <param name="stream">The stream providing the serialized data.</param>
        /// <param name="cancellationToken">Token to cancel the operation.</param>
        /// <returns>A tuple of the success flag and the deserialized object.</returns>
        Task<(bool, T)> TryDeserializeFromStreamAsync<T>(Stream stream, CancellationToken cancellationToken = default);
#if !NETSTANDARD2_0
        /// <summary>Tries to deserialize an object from characters.</summary>
        /// <param name="data">The serialized data.</param>
        /// <param name="obj">The deserialized object on success.</param>
        /// <returns>True if deserialization succeeded, otherwise false.</returns>
        bool TryDeserialize<T>(ReadOnlySpan<char> data, out T obj);
        /// <summary>Tries to deserialize an object from bytes.</summary>
        /// <param name="data">The serialized data.</param>
        /// <param name="obj">The deserialized object on success.</param>
        /// <returns>True if deserialization succeeded, otherwise false.</returns>
        bool TryDeserialize<T>(ReadOnlySpan<byte> data, out T obj);        
#endif
    }
}
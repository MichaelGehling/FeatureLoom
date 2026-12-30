using System;
using System.Collections.Generic;
using System.Text;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// A message encoded by an <see cref="IEncoder"/>, tagged with the id of the encoder that produced it.
    /// </summary>
    /// <remarks>Preliminary: under review and may be removed or changed.</remarks>
    public readonly struct EncodedMessage
    {
        /// <summary>The id of the encoder that produced <see cref="Data"/>.</summary>
        public readonly short EncoderId;
        /// <summary>The encoded message bytes.</summary>
        public readonly byte[] Data;

        /// <summary>
        /// Creates an encoded message.
        /// </summary>
        /// <param name="encoderId">The id of the encoder that produced the data.</param>
        /// <param name="data">The encoded bytes; must not be null.</param>
        /// <exception cref="NullReferenceException"><paramref name="data"/> is null.</exception>
        public EncodedMessage(short encoderId, byte[] data)
        {
            EncoderId = encoderId;
            Data = data;

            new ArraySegment<byte>(Data, 0, Data.Length);
        }
    }

    /// <summary>
    /// Placeholder for a registry of <see cref="IEncoder"/> implementations. Currently it has no members.
    /// </summary>
    /// <remarks>Preliminary: under review and may be removed or changed.</remarks>
    public class EncoderRegistry
    {


    }

    /// <summary>
    /// Encodes messages into <see cref="EncodedMessage"/>s and decodes them back. There is no implementation in FeatureLoom yet.
    /// </summary>
    /// <remarks>Preliminary: under review and may be removed or changed.</remarks>
    public interface IEncoder
    {
        /// <summary>The id identifying this encoder, stored in each <see cref="EncodedMessage"/> it produces.</summary>
        short EncoderId { get; }
        /// <summary>Encodes a message.</summary>
        /// <param name="message">The message to encode.</param>
        /// <returns>The encoded message, tagged with <see cref="EncoderId"/>.</returns>
        EncodedMessage Encode<T>(T message);
        /// <summary>Tries to decode an encoded message.</summary>
        /// <param name="encodedMessage">The encoded message.</param>
        /// <param name="message">The decoded message on success.</param>
        /// <returns>True if decoding succeeded, otherwise false.</returns>
        bool TryDecode<T>(EncodedMessage encodedMessage, out T message);        
        /// <summary>Tries to decode a message from raw encoded bytes.</summary>
        /// <param name="data">The encoded bytes.</param>
        /// <param name="message">The decoded message on success.</param>
        /// <returns>True if decoding succeeded, otherwise false.</returns>
        bool TryDecode<T>(ArraySegment<byte> data, out T message);
    }

}

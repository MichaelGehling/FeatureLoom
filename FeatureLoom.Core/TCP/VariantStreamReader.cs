using FeatureLoom.Extensions;
using FeatureLoom.Synchronization;
using FeatureLoom.TCP;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.TCP
{
    public class VariantStreamReader : IGeneralMessageStreamReader
    {
        public class Settings
        {
            //public string headerStartMarker = "^v^";
            public string headerStartMarker = "";
            public int maxStreamCopyBufferSize = 80 * 1024;
            /// <summary> Frames announcing a larger message length are rejected with an <see cref="InvalidDataException"/> to protect against memory exhaustion. </summary>
            public int maxMessageLength = 64 * 1024 * 1024;
        }
        Settings settings;

        List<ISpecificMessageStreamReader> readers = new List<ISpecificMessageStreamReader>();
        MemoryStream memoryStream = new MemoryStream();
        BinaryReader binaryReader;
        byte[] startMarker;

        public VariantStreamReader()
        {
            this.settings = new Settings();
            startMarker = this.settings.headerStartMarker.ToByteArray();
            memoryStream = new MemoryStream(settings.maxStreamCopyBufferSize);
            binaryReader = new BinaryReader(memoryStream);
        }

        public VariantStreamReader(Settings settings = null, params ISpecificMessageStreamReader[] readers)
        {
            this.settings = settings;
            if (this.settings == null) this.settings = new Settings();

            startMarker = this.settings.headerStartMarker.ToByteArray();            
            memoryStream = new MemoryStream(this.settings.maxStreamCopyBufferSize);
            binaryReader = new BinaryReader(memoryStream);

            this.readers.AddRange(readers);
        }

        public async Task<object> ReadMessage(Stream stream, CancellationToken cancellationToken)
        {
            if (!startMarker.EmptyOrNull() && !await FindStartMarker(stream, cancellationToken).ConfiguredAwait()) return null;
            
            int typeInfoLength = await ReadTypeInfoLength(stream, cancellationToken).ConfiguredAwait();
            if (typeInfoLength < 0) return null;

            if (!await EnsureNextChunkInMemoryStream(stream, typeInfoLength, cancellationToken).ConfiguredAwait()) return null;
            var reader = FindMessageReader(typeInfoLength);
            memoryStream.Position += typeInfoLength;

            int messageLength = await ReadMessageLength(stream, cancellationToken).ConfiguredAwait();
            if (messageLength < 0) return null;

            if (!await EnsureNextChunkInMemoryStream(stream, messageLength, cancellationToken).ConfiguredAwait()) return null;
            // Must be calculated after ensuring the chunk, because the buffer may have been compacted.
            int messageStartPos = (int)memoryStream.Position;
            int messageEndPos = messageStartPos + messageLength;

            if (reader == null)
            {
                byte[] bytes = memoryStream.GetBuffer().CopySection(messageStartPos, messageLength);
                memoryStream.Position = messageEndPos;
                return bytes;
            }

            // The specific reader only gets a view on the current message, so it can't consume bytes of following messages.
            using var messageStream = new MemoryStream(memoryStream.GetBuffer(), messageStartPos, messageLength, false);
            try
            {
                return await reader.ReadMessage(messageStream, messageLength, cancellationToken).ConfiguredAwait();
            }
            finally
            {
                // Skip the frame even if the specific reader failed, so the next frame header is read from the right position.
                memoryStream.Position = messageEndPos;
            }
        }

        private async Task<int> ReadMessageLength(Stream stream, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return -1;

            if (!await EnsureNextChunkInMemoryStream(stream, sizeof(int), cancellationToken).ConfiguredAwait()) return -1;
            int messageLength = binaryReader.ReadInt32();
            if (messageLength < 0 || messageLength > settings.maxMessageLength)
            {
                throw new InvalidDataException($"Invalid message length {messageLength} (allowed: 0 to {settings.maxMessageLength}).");
            }
            return messageLength;
        }

        private ISpecificMessageStreamReader FindMessageReader(int typeInfoLength)
        {
            var buffer = memoryStream.GetBuffer();
            foreach(var reader in readers)
            {
                if (reader.CanRead(buffer, (int)memoryStream.Position, typeInfoLength)) return reader;
            }
            
            //byte[] typeInfo = buffer.Slice((int)memoryStream.Position, typeInfoLength);
            //Log.ERROR($"No SpecificMessageStreamReader can handle message with typeInfo [{typeInfo.GetStringOrNull() ?? typeInfo.AllItemsToString(", ")}].");
            return null;
        }

        private async Task<int> ReadTypeInfoLength(Stream stream, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return -1;

            if (!await EnsureNextChunkInMemoryStream(stream, 1, cancellationToken).ConfiguredAwait()) return -1;
            int typeInfoLength = memoryStream.ReadByte();        
            return typeInfoLength;
        }

        private async Task<bool> FindStartMarker(Stream stream, CancellationToken cancellationToken)
        {
            // The match state is kept across chunk borders. Note: on a mismatch only a restart at the current byte is checked,
            // which is sufficient for markers without a repeating prefix.
            int matched = 0;
            while (true)
            {
                if (!await EnsureNextChunkInMemoryStream(stream, 1, cancellationToken).ConfiguredAwait()) return false;

                byte b = binaryReader.ReadByte();
                if (b == startMarker[matched]) matched++;
                else matched = b == startMarker[0] ? 1 : 0;
                if (matched >= startMarker.Length) return true;
            }
        }

        /// <summary> Reads from the stream until at least nextChunkSize unread bytes are buffered. Returns false on cancellation, throws <see cref="EndOfStreamException"/> if the stream ended. </summary>
        private async Task<bool> EnsureNextChunkInMemoryStream(Stream stream, int nextChunkSize, CancellationToken cancellationToken)
        {
            while (memoryStream.GetSizeOfLeftData() < nextChunkSize)
            {
                if (cancellationToken.IsCancellationRequested) return false;

                EnsureFreeMemoryStreamCapacity(nextChunkSize - memoryStream.GetSizeOfLeftData());
                int writePos = (int)memoryStream.Length;
                int numBytesRead = await stream.ReadAsync(memoryStream.GetBuffer(), writePos, memoryStream.GetLeftCapacity(), cancellationToken).ConfiguredAwait();
                if (numBytesRead <= 0) throw new EndOfStreamException("The stream was closed by the remote side.");

                // The bytes are already in the buffer, but the stream's length must be extended (behind the unread data, not at the read position).
                long readPos = memoryStream.Position;
                memoryStream.Position = writePos;
                memoryStream.Write(memoryStream.GetBuffer(), writePos, numBytesRead);
                memoryStream.Position = readPos;
            }
            return true;
        }

        private void EnsureFreeMemoryStreamCapacity(int minCapacityLeft)
        {
            if (memoryStream.GetLeftCapacity() >= minCapacityLeft) return;

            if (memoryStream.Position > 0)
            {
                // Move the unread data to the start of the buffer to reuse the space of already consumed data.
                int sizeOfLeftData = memoryStream.GetSizeOfLeftData();
                var buffer = memoryStream.GetBuffer();
                Array.Copy(buffer, (int)memoryStream.Position, buffer, 0, sizeOfLeftData);
                memoryStream.SetLength(sizeOfLeftData);
                memoryStream.Position = 0;
            }

            int missingCapacity = minCapacityLeft - memoryStream.GetLeftCapacity();
            if (missingCapacity > 0) memoryStream.Capacity = memoryStream.Capacity + missingCapacity;
        }

        public void Dispose()
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }
            memoryStream.Dispose();
        }
    }
}

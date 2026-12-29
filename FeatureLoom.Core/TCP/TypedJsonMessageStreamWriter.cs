using System;
using System.Threading.Tasks;
using System.IO;
using System.Threading;
using FeatureLoom.Serialization;
using FeatureLoom.Extensions;
using FeatureLoom.Synchronization;

namespace FeatureLoom.TCP
{
    public class TypedJsonMessageStreamWriter : ISpecificMessageStreamWriter
    {
        JsonSerializer serializer = new JsonSerializer(new JsonSerializer.Settings()
        {
            enumAsString = true,
            formatting = JsonSerializer.JsonFormatting.Indented,
        });
        byte[] typeInfo = "TypedJSON".ToByteArray();

        public TypedJsonMessageStreamWriter(JsonSerializer serializer)
        {
            this.serializer = serializer;
        }

        public TypedJsonMessageStreamWriter()
        {
        }

        public async Task WriteMessage<T>(T message, Stream stream, CancellationToken cancellationToken)
        {
            serializer.Serialize(stream, (object)message); // cast to object will force the serializer to add type information
            await stream.FlushAsync(cancellationToken).ConfiguredAwait();
        }


        public void Dispose()
        {            
            serializer = null;
        }

        public bool CanWrite<T>(T message, out byte[] typeInfo)
        {
            typeInfo = this.typeInfo;
            return true;
        }
    }
}
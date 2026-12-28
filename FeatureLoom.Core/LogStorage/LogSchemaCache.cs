using System;
using System.Collections.Generic;
using System.IO;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Shares one <see cref="LogIndexSchema"/> instance between equally encoded schemas, so data derived from a schema
/// (e.g. query filters) can be reused by comparing references. Not thread-safe.
/// </summary>
internal sealed class LogSchemaCache
{
    // A log rarely has more than a few distinct schemas, so a linear search is sufficient.
    private readonly List<KeyValuePair<byte[], LogIndexSchema>> schemas = new List<KeyValuePair<byte[], LogIndexSchema>>();

    /// <summary>Returns the schema encoded (see <see cref="LogIndexSchemaCodec"/>) in exactly <paramref name="size"/> bytes at <paramref name="pos"/>.</summary>
    /// <exception cref="InvalidDataException">The data is truncated or describes an invalid schema.</exception>
    public LogIndexSchema Get(byte[] data, int pos, int size)
    {
        foreach (var known in schemas)
        {
            if (LogFileIO.BytesEqual(known.Key, data, pos, size)) return known.Value;
        }
        int readPos = pos;
        var schema = LogIndexSchemaCodec.Read(data, ref readPos, pos + size);
        if (readPos != pos + size) throw new InvalidDataException("Schema size mismatch.");
        var bytes = new byte[size];
        Buffer.BlockCopy(data, pos, bytes, 0, size);
        schemas.Add(new KeyValuePair<byte[], LogIndexSchema>(bytes, schema));
        return schema;
    }
}

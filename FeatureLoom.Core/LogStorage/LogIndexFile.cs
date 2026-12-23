using System;
using System.IO;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Access to the index file of a closed segment, uncompressed or compressed (see <see cref="LogCompressedIndex"/>), for maintenance and deletes.
/// Not thread-safe.
/// </summary>
internal sealed class LogIndexFile : IDisposable
{
    private readonly FileStream stream;
    private readonly LogCompressedIndexReader compressed;

    private LogIndexFile(FileStream stream, LogIndexFileHeader header, long headerSize, long count, LogCompressedIndexReader compressed)
    {
        this.stream = stream;
        Header = header;
        HeaderSize = headerSize;
        Count = count;
        this.compressed = compressed;
    }

    public LogIndexFileHeader Header { get; }
    public LogIndexSchema Schema => Header.Schema;
    public long HeaderSize { get; }

    /// <summary>Number of complete records.</summary>
    public long Count { get; }

    public bool IsCompressed => compressed != null;

    /// <summary>Opens an index file and reads its header (and, if compressed, its descriptor and block table).</summary>
    /// <exception cref="InvalidDataException">The header or the compressed index is damaged.</exception>
    public static LogIndexFile Open(string path, FileAccess access, FileShare share, int bufferSize = 4096)
    {
        var stream = new FileStream(path, FileMode.Open, access, share, bufferSize);
        try
        {
            var header = LogIndexFileHeader.Read(stream);
            long headerSize = stream.Position;
            if (!header.CompressedRecords) return new LogIndexFile(stream, header, headerSize, (stream.Length - headerSize) / header.Schema.RecordSize, null);
            var reader = LogCompressedIndexReader.Open(header, headerSize, stream.Length, LogFileReader.ForStream(stream));
            return new LogIndexFile(stream, header, headerSize, reader.Count, reader);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads records [<paramref name="first"/>, <paramref name="first"/> + <paramref name="count"/>) into the start of <paramref name="buffer"/>.</summary>
    /// <exception cref="InvalidDataException">The records are truncated or damaged.</exception>
    public void ReadRecords(long first, int count, byte[] buffer)
    {
        if (compressed != null)
        {
            compressed.Read(first, count, buffer, 0);
            return;
        }
        int length = count * Schema.RecordSize;
        stream.Position = HeaderSize + first * Schema.RecordSize;
        int total = 0;
        while (total < length)
        {
            int n = stream.Read(buffer, total, length - total);
            if (n <= 0) throw new InvalidDataException("Index record is truncated.");
            total += n;
        }
    }

    /// <summary>Reads record <paramref name="index"/> into the start of <paramref name="record"/>.</summary>
    public void ReadRecord(long index, byte[] record) => ReadRecords(index, 1, record);

    /// <summary>Sets <see cref="LogReservedFlags.Deleted"/> of record <paramref name="index"/>; <paramref name="record"/> holds its current content.</summary>
    public void MarkDeleted(long index, byte[] record)
    {
        if (compressed != null)
        {
            long position = compressed.GetDeletedBit(index, out byte mask);
            stream.Position = position;
            int bits = stream.ReadByte();
            if (bits < 0) throw new InvalidDataException("The deleted bitmap of the compressed index is truncated.");
            stream.Position = position;
            stream.WriteByte((byte)(bits | mask));
            return;
        }
        ulong flags = LogIndexRecordCodec.ReadFlags(Schema, record, 0);
        LogIndexRecordCodec.WriteFlags(Schema, record, 0, flags | LogReservedFlags.Deleted);
        stream.Position = HeaderSize + index * Schema.RecordSize;
        stream.Write(record, 0, Schema.RecordSize);
    }

    /// <summary>Persists <see cref="Header"/> (e.g. a changed <see cref="LogIndexFileHeader.SecureDelete"/>); its size must not change.</summary>
    public void WriteHeader()
    {
        var headerBytes = Header.ToBytes();
        if (headerBytes.Length != HeaderSize) throw new InvalidDataException("Index header size changed unexpectedly.");
        stream.Position = 0;
        stream.Write(headerBytes, 0, headerBytes.Length);
    }

    public void Flush(bool toDisk) => stream.Flush(toDisk);

    public void Dispose() => stream.Dispose();
}

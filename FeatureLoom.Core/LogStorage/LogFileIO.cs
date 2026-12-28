using System;
using System.IO;

namespace FeatureLoom.LogStorage;

/// <summary>Small file helpers shared by the parts of the log storage. Atomic writes are done by <see cref="Helpers.AtomicFile"/>.</summary>
internal static class LogFileIO
{
    /// <summary>Reads until <paramref name="count"/> bytes are read or the stream ends; returns the number of bytes read.</summary>
    public static int ReadAtMost(Stream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <inheritdoc cref="ReadAtMost(Stream, byte[], int, int)"/>
    public static int ReadAtMost(Stream stream, byte[] buffer, int count) => ReadAtMost(stream, buffer, 0, count);

    /// <summary>Reads <paramref name="count"/> bytes; false if the stream ends before.</summary>
    public static bool TryReadExactly(Stream stream, byte[] buffer, int count) => ReadAtMost(stream, buffer, 0, count) == count;

    /// <summary>Reads <paramref name="count"/> bytes.</summary>
    /// <exception cref="EndOfStreamException">The stream ends before.</exception>
    public static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        int read = ReadAtMost(stream, buffer, 0, count);
        if (read != count) throw new EndOfStreamException($"The stream ended after {read} of {count} bytes.");
    }

    /// <summary>Reads a file (at most <paramref name="maxLength"/> bytes, all if negative) while others may write or replace it.</summary>
    /// <exception cref="IOException">
    /// The file doesn't exist, is too large for an array or was truncated meanwhile (<see cref="EndOfStreamException"/>).
    /// </exception>
    public static byte[] ReadShared(string path, long maxLength = -1)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        long length = maxLength < 0 ? stream.Length : Math.Min(maxLength, stream.Length);
        if (length > int.MaxValue) throw new IOException($"'{path}' is too large to be read at once.");
        var data = new byte[length];
        ReadExactly(stream, data, data.Length);
        return data;
    }

    /// <summary>Like <see cref="ReadShared"/>, but returns null if the file or its folder doesn't exist or if it was truncated meanwhile.</summary>
    public static byte[] TryReadShared(string path)
    {
        try
        {
            return ReadShared(path);
        }
        catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException || e is EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>True if <paramref name="a"/> equals the <paramref name="count"/> bytes of <paramref name="b"/> at <paramref name="offset"/>.</summary>
    public static bool BytesEqual(byte[] a, byte[] b, int offset, int count)
    {
        if (a.Length != count) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[offset + i]) return false;
        }
        return true;
    }

    /// <summary>True if both arrays have the same content.</summary>
    public static bool BytesEqual(byte[] a, byte[] b) => BytesEqual(a, b, 0, b.Length);
}

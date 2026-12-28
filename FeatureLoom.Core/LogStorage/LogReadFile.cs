using System;
using System.IO;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// A file opened for positioned reads while others append to it or delete it. Concurrent reads are allowed: on .NET they use explicit
/// offsets and need no lock; on older targets the shared stream position requires serializing them.
/// </summary>
internal sealed class LogReadFile : IDisposable
{
#if NET
    // Despite the 'Win32' namespace (historic naming), SafeFileHandle, File.OpenHandle and RandomAccess are fully
    // cross-platform on .NET Core/.NET 5+: on Unix the handle wraps a file descriptor and RandomAccess.Read maps to pread,
    // so offset-based, lock-free reads work identically on Windows, Linux and macOS.
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle handle;

    /// <summary>Opens an existing file.</summary>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    public LogReadFile(string path)
    {
        // FileOptions.RandomAccess is only an access-pattern hint and is ignored where unsupported.
        // FileShare is advisory on Unix; ReadWrite|Delete lets the writer append and maintenance delete files while we read.
        // On Unix a deleted file stays readable through an open handle until it is disposed.
        handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
    }

    /// <summary>Current file length.</summary>
    public long GetLength() => RandomAccess.GetLength(handle);

    /// <summary>Reads until <paramref name="count"/> bytes are read or the file ends; returns the number of bytes read.</summary>
    public int ReadAtMost(long fileOffset, byte[] buffer, int offset, int count)
    {
        var target = buffer.AsSpan(offset, count);
        int total = 0;
        while (total < target.Length)
        {
            int n = RandomAccess.Read(handle, target.Slice(total), fileOffset + total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <inheritdoc/>
    public void Dispose() => handle.Dispose();
#else
    private readonly MicroLock readLock = new MicroLock();
    private readonly FileStream stream;

    /// <summary>Opens an existing file.</summary>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    public LogReadFile(string path)
    {
        // bufferSize 1 disables the internal FileStream buffer: reads are exact-sized and random.
        stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
    }

    /// <summary>Current file length.</summary>
    public long GetLength()
    {
        using (readLock.Lock()) return stream.Length;
    }

    /// <summary>Reads until <paramref name="count"/> bytes are read or the file ends; returns the number of bytes read.</summary>
    public int ReadAtMost(long fileOffset, byte[] buffer, int offset, int count)
    {
        using (readLock.Lock())
        {
            stream.Position = fileOffset;
            return LogFileIO.ReadAtMost(stream, buffer, offset, count);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        using (readLock.Lock()) stream.Dispose();
    }
#endif

    /// <summary>Reads <paramref name="count"/> bytes into the start of <paramref name="buffer"/>; false if the file ends before.</summary>
    public bool TryReadExactly(long fileOffset, byte[] buffer, int count) => ReadAtMost(fileOffset, buffer, 0, count) == count;
}

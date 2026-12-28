using System;
using System.IO;

namespace FeatureLoom.Helpers;

/// <summary>
/// Creates or replaces files atomically: the new content is written to a temporary file next to the target (<see cref="TempExtension"/>), which
/// is then renamed. A crash or a failed write leaves the previous file unchanged; others see either the old or the new content.
/// </summary>
/// <remarks>
/// Works on all platforms while others read the target, if they opened it with <see cref="FileShare.Delete"/>; they keep reading the old content.
/// Concurrent writes of the same target are not supported (they share the temporary file). After a crash the temporary file may be left behind;
/// it is overwritten by the next write.
/// </remarks>
public static class AtomicFile
{
    /// <summary>Suffix of the temporary file, appended to the path of the target.</summary>
    public const string TempExtension = ".tmp";

    /// <summary>Creates or replaces the file at <paramref name="path"/>.</summary>
    /// <param name="path">The target file; its folder must exist.</param>
    /// <param name="data">The complete new content.</param>
    /// <param name="flushToDisk">
    /// Flush the content to disk before the rename (default). Without it a power loss shortly afterwards may leave a damaged file, a crash of the
    /// process doesn't.
    /// </param>
    /// <exception cref="IOException">Writing or replacing failed; the previous file is unchanged and the temporary file is removed.</exception>
    /// <exception cref="UnauthorizedAccessException">Like <see cref="IOException"/>, because of missing permissions or a target in use.</exception>
    public static void Write(string path, byte[] data, bool flushToDisk = true)
    {
        if (data == null) throw new ArgumentNullException(nameof(data));
        Write(path, output => output.Write(data, 0, data.Length), flushToDisk, 1);
    }

    /// <summary>Creates or replaces the file at <paramref name="path"/> with the content written by a callback.</summary>
    /// <param name="path">The target file; its folder must exist.</param>
    /// <param name="write">
    /// Writes the content to the passed stream, which is also readable and seekable, so the callback can validate its output. If it throws,
    /// the previous file stays unchanged and the exception is passed on.
    /// </param>
    /// <param name="flushToDisk">Flush the content to disk before the rename, see <see cref="Write(string, byte[], bool)"/>.</param>
    /// <param name="bufferSize">Buffer size of the stream.</param>
    /// <exception cref="IOException">Writing or replacing failed; the previous file is unchanged and the temporary file is removed.</exception>
    /// <exception cref="UnauthorizedAccessException">Like <see cref="IOException"/>, because of missing permissions or a target in use.</exception>
    public static void Write(string path, Action<FileStream> write, bool flushToDisk = true, int bufferSize = 64 * 1024)
    {
        if (path == null) throw new ArgumentNullException(nameof(path));
        if (write == null) throw new ArgumentNullException(nameof(write));
        string tempFile = path + TempExtension;
        try
        {
            using (var output = new FileStream(tempFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize))
            {
                write(output);
                output.Flush(flushToDisk);
            }
            Replace(tempFile, path);
        }
        catch
        {
            TryDelete(tempFile);
            throw;
        }
    }

    /// <summary>
    /// Moves a completely written file to <paramref name="path"/>, replacing an existing file. Both must be on the same volume. For cases
    /// where <see cref="Write(string, Action{FileStream}, bool, int)"/> doesn't fit; the caller flushes and cleans up the temporary file.
    /// Waits a short time if another process has one of the files in use (see <see cref="FileRetry"/>).
    /// </summary>
    public static void Replace(string tempFile, string path) => ReplaceCore(tempFile, path, false);

    /// <summary>
    /// Like <see cref="Replace"/>, but fails if <paramref name="path"/> doesn't exist, so a file deleted by others in the meantime doesn't
    /// come back.
    /// </summary>
    /// <exception cref="FileNotFoundException">One of the files doesn't exist.</exception>
    public static void ReplaceExisting(string tempFile, string path) => ReplaceCore(tempFile, path, true);

    private static void ReplaceCore(string tempFile, string path, bool mustExist)
    {
        // A failed File.Replace may have removed the target already; then the temporary file is the only copy and only the rename is left.
        bool removed = false;
        try
        {
            FileRetry.Run(() =>
            {
                // File.Move can't overwrite on all target frameworks.
                if ((removed || !mustExist) && !File.Exists(path))
                {
                    File.Move(tempFile, path);
                    return;
                }
                try
                {
                    File.Replace(tempFile, path, null);
                }
                catch (IOException e) when (FileRetry.IsPartialReplace(e))
                {
                    removed = true;
                    throw;
                }
            });
        }
        catch (Exception e) when (removed && !File.Exists(path) && (e is IOException || e is UnauthorizedAccessException))
        {
            // Callers delete the temporary file after a failure; copying only needs read access to it.
            File.Copy(tempFile, path);
            TryDelete(tempFile);
        }
    }

    /// <summary>Deletes a file (if it exists) as best effort; returns false if that failed because it is in use or access is denied.</summary>
    internal static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return false;
        }
    }
}

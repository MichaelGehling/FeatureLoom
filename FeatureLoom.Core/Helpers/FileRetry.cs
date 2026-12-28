using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FeatureLoom.Helpers;

/// <summary>
/// Repeats file operations that fail because another process briefly has the file in use, e.g. a virus scanner, search indexer or backup tool
/// inspecting a file that was just written.
/// </summary>
/// <remarks>
/// This only happens on Windows, where open files can block renaming, replacing, deleting or opening them. On other platforms operations are
/// executed once. Waiting blocks the calling thread.
/// </remarks>
public static class FileRetry
{
    private const int MaxRetries = 6;
    private const int FirstDelayMs = 10;

    private const int AccessDenied = 5;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private const int UnableToRemoveReplaced = 1175;
    private const int UnableToMoveReplacement = 1176;
    private const int UnableToMoveReplacement2 = 1177;

    private static readonly bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>
    /// Executes a file operation and repeats it after transient errors (<see cref="IsTransient"/>) with increasing delays, for about 0.6
    /// seconds in total.
    /// </summary>
    /// <param name="operation">The operation; it must be repeatable after a failure.</param>
    /// <exception cref="IOException">The file stayed in use, or the operation failed for another reason: its last exception is passed on.</exception>
    /// <exception cref="UnauthorizedAccessException">
    /// Access is denied. On Windows this can't be distinguished from a file in use, so missing permissions are only reported after the retries.
    /// </exception>
    public static void Run(Action operation)
    {
        if (operation == null) throw new ArgumentNullException(nameof(operation));
        Run(() =>
        {
            operation();
            return true;
        });
    }

    /// <summary>Like <see cref="Run(Action)"/>, for an operation with a result.</summary>
    /// <param name="operation">The operation; it must be repeatable after a failure.</param>
    /// <returns>The result of the successful execution.</returns>
    public static T Run<T>(Func<T> operation)
    {
        if (operation == null) throw new ArgumentNullException(nameof(operation));
        for (int retry = 0; ; retry++)
        {
            try
            {
                return operation();
            }
            catch (Exception e) when (retry < MaxRetries && IsTransient(e))
            {
                Thread.Sleep(FirstDelayMs << retry);
            }
        }
    }

    /// <summary>
    /// Returns whether an exception of a file operation may be caused by another process using the file for a short time. Always false on
    /// other platforms than Windows.
    /// </summary>
    public static bool IsTransient(Exception exception)
    {
        if (!isWindows) return false;
        if (exception is UnauthorizedAccessException) return true;
        if (exception is not IOException) return false;
        const int win32Facility = unchecked((int)0x80070000);
        if ((exception.HResult & unchecked((int)0xFFFF0000)) != win32Facility) return false;
        switch (exception.HResult & 0xFFFF)
        {
            case AccessDenied:
            case SharingViolation:
            case LockViolation:
            case UnableToRemoveReplaced:
            case UnableToMoveReplacement:
            case UnableToMoveReplacement2:
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Returns whether <see cref="File.Replace(string, string, string)"/> failed halfway: the replaced file may be gone already, while the
    /// replacement still has its original name.
    /// </summary>
    internal static bool IsPartialReplace(Exception exception)
    {
        if (!isWindows || exception is not IOException) return false;
        int code = exception.HResult & 0xFFFF;
        return code == UnableToMoveReplacement || code == UnableToMoveReplacement2;
    }
}

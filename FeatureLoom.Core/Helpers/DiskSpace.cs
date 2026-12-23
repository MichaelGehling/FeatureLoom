using System;
using System.IO;
using System.Runtime.InteropServices;

namespace FeatureLoom.Helpers;

/// <summary>Queries the free space of the volume (drive, network share or mount) holding a path. Works on all platforms .NET runs on.</summary>
/// <remarks>
/// Uses <see cref="DriveInfo"/> on all platforms but Windows. On Windows it calls the system's <c>GetDiskFreeSpaceEx</c>, because
/// <see cref="DriveInfo"/> there doesn't support network shares (UNC paths) and mounted folders; the native function is only bound
/// (lazily) when it is called, so other platforms never touch it.
/// </remarks>
public static class DiskSpace
{
    private static readonly bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>
    /// Gets the number of free bytes available to the current user on the volume holding <paramref name="path"/> (on Windows disk quotas
    /// are respected). Works for drive letters, mounted folders and network shares (UNC paths) on Windows and for any path on Unix.
    /// A path that doesn't exist (yet) is resolved to its nearest existing parent folder.
    /// </summary>
    /// <param name="path">A file or folder path; relative paths are resolved against the current directory.</param>
    /// <param name="bytes">The available free bytes; 0 if the query failed.</param>
    /// <returns>False if the free space can't be determined (e.g. invalid path, unavailable share, missing permissions).</returns>
    public static bool TryGetAvailableFreeSpace(string path, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            string folder = Path.GetFullPath(path);
            while (!Directory.Exists(folder))
            {
                folder = Path.GetDirectoryName(folder);
                if (folder == null) return false;
            }
            if (isWindows)
            {
                // Needs a trailing separator for UNC paths; unlike DriveInfo it supports UNC paths and mounted folders.
                if (!folder.EndsWith("\\", StringComparison.Ordinal)) folder += "\\";
                if (!GetDiskFreeSpaceExW(folder, out ulong available, out _, out _)) return false;
                bytes = available > long.MaxValue ? long.MaxValue : (long)available;
                return true;
            }
            // On Unix DriveInfo accepts any path and queries the file system holding it (statfs).
            bytes = new DriveInfo(folder).AvailableFreeSpace;
            return true;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                                  e is NotSupportedException || e is System.Security.SecurityException || e is TypeLoadException)
        {
            // NotSupportedException includes PlatformNotSupportedException (e.g. browser); TypeLoadException includes DllNotFoundException.
            bytes = 0;
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
}

using FeatureLoom.Synchronization;
using System;
using System.IO;
using System.Threading.Tasks;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Extension methods for <see cref="FileSystemInfo"/>, <see cref="FileInfo"/> and <see cref="DirectoryInfo"/>.
    /// </summary>
    public static class FileSystemInfoExtensions
    {
        /// <summary>
        /// Calls <see cref="FileSystemInfo.Refresh"/> and returns the same instance, to allow fluent usage (e.g. <c>fileInfo.RefreshAnd().Exists</c>).
        /// </summary>
        /// <param name="fileSystemInfo">The file or directory info to refresh. Must not be null.</param>
        /// <returns>The same <paramref name="fileSystemInfo"/> instance (typed as <see cref="FileSystemInfo"/>).</returns>
        public static FileSystemInfo RefreshAnd(this FileSystemInfo fileSystemInfo)
        {
            fileSystemInfo.Refresh();
            return fileSystemInfo;
        }

        /// <summary>
        /// Captures the current existence, length, creation time and last write time of a file, e.g. to detect changes later via
        /// <see cref="ChangedSince(FileInfo, FileInfoStatus, bool)"/>.
        /// </summary>
        /// <param name="fileInfo">The file info. Must not be null.</param>
        /// <param name="refresh">If true, <see cref="FileSystemInfo.Refresh"/> is called first; otherwise the possibly cached state of <paramref name="fileInfo"/> is used.</param>
        /// <returns>The file status; <c>default(FileInfoStatus)</c> (exists = false) if the file does not exist.</returns>
        public static FileInfoStatus GetFileInfoStatus(this FileInfo fileInfo, bool refresh = true)
        {
            if (refresh) fileInfo.Refresh();
            if (!fileInfo.Exists) return new FileInfoStatus();
            else return new FileInfoStatus(fileInfo.Length, fileInfo.CreationTime, fileInfo.LastWriteTime);
        }

        /// <summary>
        /// Checks if the file was created, deleted or modified (length, creation time or last write time differ) compared to <paramref name="oldStatus"/>.
        /// </summary>
        /// <remarks>
        /// Detection relies on file system timestamps and length: a modification that keeps the length and happens within the timestamp
        /// resolution of the file system is not detected. Times are compared as local times.
        /// </remarks>
        /// <param name="fileInfo">The file info. Must not be null.</param>
        /// <param name="oldStatus">The previously captured status (see <see cref="GetFileInfoStatus(FileInfo, bool)"/>).</param>
        /// <param name="refresh">If true, <see cref="FileSystemInfo.Refresh"/> is called first; otherwise the possibly cached state of <paramref name="fileInfo"/> is used.</param>
        /// <returns>true if the file status differs from <paramref name="oldStatus"/>; false if it is unchanged or the file still does not exist.</returns>
        public static bool ChangedSince(this FileInfo fileInfo, FileInfoStatus oldStatus, bool refresh = true)
        {
            if (refresh) fileInfo.Refresh();
            if (fileInfo.Exists)
            {
                return fileInfo.Exists != oldStatus.exists ||
                       fileInfo.Length != oldStatus.length ||
                       fileInfo.CreationTime != oldStatus.creationTime ||
                       fileInfo.LastWriteTime != oldStatus.lastWriteTime;
            }
            else return oldStatus.exists;
        }

        // TODO: check if newer versions of .Net Core provides this method without using threadPool
        /// <summary>
        /// Gets the files of the top directory (see <see cref="DirectoryInfo.GetFiles()"/>) on a thread pool thread.
        /// </summary>
        /// <param name="dir">The directory. Must not be null.</param>
        /// <returns>The files of the directory (empty if there are none).</returns>
        /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
        public async static Task<FileInfo[]> GetFilesAsync(this DirectoryInfo dir)
        {            
            return await Task.Run(() => dir.GetFiles()).ConfiguredAwait();
        }

        // TODO: check if newer versions of .Net Core provides this method without using threadPool
        /// <summary>
        /// Gets the files matching the search pattern (see <see cref="DirectoryInfo.GetFiles(string, SearchOption)"/>) on a thread pool thread.
        /// </summary>
        /// <param name="dir">The directory. Must not be null.</param>
        /// <param name="searchPattern">The search pattern, e.g. "*.txt".</param>
        /// <param name="searchOption">Whether to search only the top directory or all subdirectories.</param>
        /// <returns>The matching files (empty if there are none).</returns>
        /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="searchPattern"/> is null.</exception>
        public async static Task<FileInfo[]> GetFilesAsync(this DirectoryInfo dir, string searchPattern, SearchOption searchOption)
        {
            return await Task.Run(() => dir.GetFiles(searchPattern, searchOption)).ConfiguredAwait();
        }

        // TODO: check if newer versions of .Net Core provides this method without using threadPool
        /// <summary>
        /// Gets the subdirectories of the directory (see <see cref="DirectoryInfo.GetDirectories()"/>) on a thread pool thread.
        /// </summary>
        /// <param name="dir">The directory. Must not be null.</param>
        /// <returns>The subdirectories (empty if there are none).</returns>
        /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
        public async static Task<DirectoryInfo[]> GetDirectoriesAsync(this DirectoryInfo dir)
        {
            return await Task.Run(() => dir.GetDirectories()).ConfiguredAwait();
        }

        // TODO: check if newer versions of .Net Core provides this method without using threadPool
        /// <summary>
        /// Gets the subdirectories matching the search pattern (see <see cref="DirectoryInfo.GetDirectories(string, SearchOption)"/>) on a thread pool thread.
        /// </summary>
        /// <param name="dir">The directory. Must not be null.</param>
        /// <param name="searchPattern">The search pattern, e.g. "sub*".</param>
        /// <param name="searchOption">Whether to search only the top directory or all subdirectories.</param>
        /// <returns>The matching directories (empty if there are none).</returns>
        /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="searchPattern"/> is null.</exception>
        public async static Task<DirectoryInfo[]> GetDirectoriesAsync(this DirectoryInfo dir, string searchPattern, SearchOption searchOption)
        {
            return await Task.Run(() => dir.GetDirectories(searchPattern, searchOption)).ConfiguredAwait();
        }
    }

    /// <summary>
    /// Snapshot of a file's existence, length and timestamps, created via
    /// <see cref="FileSystemInfoExtensions.GetFileInfoStatus(FileInfo, bool)"/>. <c>default(FileInfoStatus)</c> represents a non-existing file.
    /// </summary>
    public readonly struct FileInfoStatus
    {
        /// <summary>
        /// True if the file existed when the status was captured.
        /// </summary>
        public readonly bool exists;

        /// <summary>
        /// The file length in bytes (0 if the file did not exist).
        /// </summary>
        public readonly long length;

        /// <summary>
        /// The local creation time (default if the file did not exist).
        /// </summary>
        public readonly DateTime creationTime;

        /// <summary>
        /// The local last write time (default if the file did not exist).
        /// </summary>
        public readonly DateTime lastWriteTime;

        /// <summary>
        /// Creates a status for an existing file.
        /// </summary>
        /// <param name="length">The file length in bytes.</param>
        /// <param name="creationTime">The local creation time.</param>
        /// <param name="lastWriteTime">The local last write time.</param>
        public FileInfoStatus(long length, DateTime creationTime, DateTime lastWriteTime)
        {
            this.exists = true;
            this.length = length;
            this.creationTime = creationTime;
            this.lastWriteTime = lastWriteTime;
        }
    }
}
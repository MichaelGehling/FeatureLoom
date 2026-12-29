using FeatureLoom.MessageFlow;
using FeatureLoom.Extensions;
using FeatureLoom.Storages;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using System.ComponentModel;
using System;
using System.Threading;
using FeatureLoom.Helpers;

namespace FeatureLoom.Logging
{
    /// <summary>
    /// A message sink that queues <see cref="LogMessage"/>s and writes them to a log file in a background loop.
    /// Full log files are moved to an archive (a zip file or renamed files next to the log file) that is limited in size.
    /// Writing is batched: after each write the loop waits <see cref="Config.delayAfterWritingInMs"/>, unless a message with
    /// level <see cref="Config.skipDelayLogLevel"/> or more important arrives. Other message types are ignored.
    /// The <see cref="LogService"/> connects a default instance to its synchronous log source.
    /// Dispose a logger that is no longer needed: <see cref="Dispose"/> stops the loop and writes the messages still queued.
    /// </summary>
    public class FileLogger : IMessageSink, IDisposable
    {

        /// <summary>
        /// Configuration of the <see cref="FileLogger"/>. As a <see cref="Configuration"/> it can be loaded from and updated via storage.
        /// </summary>
        public class Config : Configuration
        {
            /// <summary>Path of the active log file.</summary>
            public string logFilePath = "logs/log.txt";
            /// <summary>If true, an existing log file is archived when the logger starts.</summary>
            public bool newFileOnStartup = true;
            /// <summary>If true, archived log files are added to the zip file <see cref="archiveFilePath"/>; otherwise they are renamed with a time range postfix and kept next to the log file.</summary>
            public bool compressedArchive = true;
            /// <summary>Size in MB at which the log file is archived.</summary>
            public float logFileSizeLimitInMB = 5;
            /// <summary>Path of the zip archive (only used if <see cref="compressedArchive"/> is true).</summary>
            public string archiveFilePath = "logs/logArchive.zip";
            /// <summary>Size limit in MB of all archived log files; the oldest ones are deleted first. A log file larger than the limit is not kept in the archive.</summary>
            public float logFilesArchiveLimitInMB = 100;            
            /// <summary>Compression level for the zip archive.</summary>
            public CompressionLevel compressionLevel = CompressionLevel.Fastest;
            /// <summary>Delay after each write to batch subsequent messages; 0 disables the delay.</summary>
            public int delayAfterWritingInMs = 100;
            /// <summary>Messages with this level or a more important one end the delay early.</summary>
            public Loglevel skipDelayLogLevel = Loglevel.ERROR;
            /// <summary>Least important level that is still written.</summary>
            public Loglevel logFileLoglevel = Loglevel.TRACE;
            /// <summary>Composite format of a line (see <see cref="LogMessage.defaultFormat"/>); empty uses the default format.</summary>
            public string logFileLogFormat = "";
            /// <summary>Maximum number of queued messages; while the queue is full, new messages are dropped and an overflow warning is written.</summary>
            public int maxQueueSize = 100_000;
        }

        /// <summary>The active configuration; it is refreshed from storage in the writer loop.</summary>
        public Config config;

        private QueueReceiver<LogMessage> innerReceiver = null;
        private ReceiverBuffer<LogMessage> receiver = null;
        private StringBuilder stringBuilder = new StringBuilder();
        private AsyncManualResetEvent delayBypass = new AsyncManualResetEvent(false);
        private CancellationTokenSource cts = new CancellationTokenSource();
        private Task runTask = Task.CompletedTask;
        private MicroLock startStopLock = new MicroLock();
        private volatile bool disposed = false;
        private static readonly TimeSpan disposeTimeout = TimeSpan.FromSeconds(5);

        /// <inheritdoc/>
        public void Post<M>(in M message)
        {
            if (disposed) return;
            if (message is LogMessage logMessage)
            {
                ((IMessageSink)receiver).Post(in logMessage);
                if (logMessage.level <= config.skipDelayLogLevel) delayBypass.Set();
            }
        }

        /// <inheritdoc/>
        public void Post<M>(M message)
        {
            Post(in message);
        }

        /// <inheritdoc/>
        public Task PostAsync<M>(M message)
        {
            Post(in message);
            return Task.CompletedTask;
        }

        private static readonly Comparer<ZipArchiveEntry> nameComparer = Comparer<ZipArchiveEntry>.Create((f1, f2) => f2.Name.CompareTo(f1.Name));

        /// <summary>
        /// Creates a file logger and starts its writer loop. The loop begins after a short start-up delay of 200 ms.
        /// </summary>
        /// <param name="config">The configuration; null uses the defaults (log file <c>logs/log.txt</c>).</param>
        public FileLogger(Config config = null)
        {
            config = config ?? new Config();
            this.config = config;
            innerReceiver = new QueueReceiver<LogMessage>(config.maxQueueSize);
            receiver = new ReceiverBuffer<LogMessage>(innerReceiver);
            Start();
        }

        /// <summary>
        /// Stops the background writer loop. Already queued messages are written after a restart via <see cref="Start"/>.
        /// </summary>
        public void Stop()
        {
            using (startStopLock.Lock())
            {
                cts.Cancel();
            }
        }

        /// <summary>
        /// Starts the background writer loop. Calling it while the logger is already running has no effect.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The logger was disposed.</exception>
        public void Start()
        {
            using (startStopLock.Lock())
            {
                if (disposed) throw new ObjectDisposedException(nameof(FileLogger));
                // A second loop would write concurrently and share the string builder.
                if (!cts.IsCancellationRequested && !runTask.IsCompleted) return;

                cts = new CancellationTokenSource();
                var token = cts.Token;
                runTask = Task.Run(() => RunSafelyAsync(token));
            }
        }

        /// <summary>
        /// Stops the writer loop, waits until it has finished (at most 5 seconds) and writes the messages that are still queued.
        /// Messages posted afterwards are ignored. Disconnect the logger from its sources before disposing it.
        /// </summary>
        public void Dispose()
        {
            Task loopTask;
            using (startStopLock.Lock())
            {
                if (disposed) return;
                disposed = true;
                cts.Cancel();
                loopTask = runTask;
            }

            try
            {
                // The loop finishes a write or archiving in progress; writing in parallel would corrupt the shared string builder.
                if (!loopTask.Wait(disposeTimeout)) return;
                WriteToLogFileAsync().WaitFor();
            }
            catch (Exception e)
            {
                OptLog.ERROR(this.GetType().Name + this.GetHandle().ToString())?.Build("Writing the remaining messages on dispose failed.", e);
            }
        }

        async Task RunSafelyAsync(CancellationToken token)
        {
            try
            {
                await Run(token).ConfiguredAwait();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                OptLog.ERROR(this.GetType().Name + this.GetHandle().ToString())?.Build("File logger stopped unexpectedly.", e);
            }
        }

        async Task Run(CancellationToken token)
        {            
            // wait a bit to let the system start up and avoid file access issues
            if (!await AppTime.WaitAsync(200.Milliseconds(), token).ConfiguredAwait()) return;

            this.config.TryUpdateFromStorage(false);
            var logHandle = this.GetType().Name + this.GetHandle().ToString();

            try
            {
                await UpdateConfigAsync().ConfiguredAwait();
                if (config.newFileOnStartup) await ArchiveCurrentLogfileAsync().ConfiguredAwait();
            }
            catch (Exception e)
            {
                OptLog.ERROR(logHandle)?.Build($"Initializing file logger failed.", e);
            }
            while(!token.IsCancellationRequested)
            {
                await UpdateConfigAsync().ConfiguredAwait();
                await receiver.WaitHandle.WaitAsync(token).ConfiguredAwait();
                if (token.IsCancellationRequested) break;
                try
                {
                    await WriteToLogFileAsync().ConfiguredAwait();
                }
                catch(Exception e)
                {
                    OptLog.ERROR(logHandle)?.Build($"Writing to log file failed.", e);
                }
                try
                {
                    if (config.logFileSizeLimitInMB * 1024 * 1024 <= GetLogFileSize()) await ArchiveCurrentLogfileAsync().ConfiguredAwait();
                }
                catch(Exception e)
                {
                    OptLog.ERROR(logHandle)?.Build($"Moving log file to archive failed.", e);
                }
                if (config.delayAfterWritingInMs > 0)
                {
                    await delayBypass.WaitAsync(config.delayAfterWritingInMs.Milliseconds(), token).ConfiguredAwait();
                }
            }
        }

        private async Task UpdateConfigAsync()
        {
            await config.TryUpdateFromStorageAsync(true).ConfiguredAwait();
            innerReceiver.maxQueueSize = config.maxQueueSize;
        }

        private float GetLogFileSize()
        {
            var logFileInfo = new FileInfo(config.logFilePath);
            return logFileInfo.Exists ? logFileInfo.Length : 0;
        }

        private async Task WriteToLogFileAsync()
        {
            if (receiver.IsEmpty) return;

            // Reset before draining: a bypass request arriving while writing must survive until the next delay.
            delayBypass.Reset();

            var logFileInfo = new FileInfo(config.logFilePath);
            logFileInfo.Directory?.Create();

            bool updateCreationTime = !logFileInfo.Exists;

            using (FileStream stream = File.Open(logFileInfo.FullName, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            using (StreamWriter writer = new StreamWriter(stream))
            {
                if (updateCreationTime) logFileInfo.CreationTime = AppTime.CoarseNow;
                if (receiver.IsFull) await writer.WriteLineAsync(new LogMessage(Loglevel.WARNING, "LOGGING QUEUE OVERFLOW: Some log messages might be lost!").PrintToStringBuilder(stringBuilder, config.logFileLogFormat).GetStringAndClear()).ConfiguredAwait();

                while (receiver.TryReceive(out var logMsg))
                {
                    if (logMsg.level <= config.logFileLoglevel)
                    {
                        await writer.WriteLineAsync(logMsg.PrintToStringBuilder(stringBuilder, config.logFileLogFormat).GetStringAndClear()).ConfiguredAwait();
                    }
                }
            }
        }

        private Task ArchiveCurrentLogfileAsync()
        {
            return Task.Run(() =>
            {
                var logFileInfo = new FileInfo(config.logFilePath);
                logFileInfo.Directory?.Create();
                var archiveInfo = new FileInfo(config.archiveFilePath);
                archiveInfo.Directory?.Create();

                logFileInfo.Refresh();
                if (!logFileInfo.Exists) return;

                if (config.compressedArchive)
                {
                    try
                    {
                        AddToCompressedArchive(logFileInfo, archiveInfo);
                    }
                    catch (InvalidDataException e)
                    {
                        // The archive is corrupted (e.g. invalid central directory). Without removing it, every
                        // subsequent archiving attempt would fail again and flood the log with exceptions.
                        OptLog.WARNING(this.GetType().Name + this.GetHandle().ToString())?.Build($"Log archive file {archiveInfo.FullName} is corrupted and will be deleted.", e);
                        archiveInfo.Refresh();
                        if (archiveInfo.Exists) archiveInfo.Delete();
                        AddToCompressedArchive(logFileInfo, archiveInfo);
                    }
                    logFileInfo.Delete();
                }
                else
                {
                    string postfix = "_" + logFileInfo.CreationTime.ToString("yyyy-MM-dd_HH-mm-ss") + " until " + logFileInfo.LastWriteTime.ToString("yyyy-MM-dd_HH-mm-ss");
                    string directory = logFileInfo.DirectoryName;
                    string fileName = Path.GetFileNameWithoutExtension(logFileInfo.Name);
                    string extension = Path.GetExtension(logFileInfo.Name);
                    string archiveFilePath = Path.Combine(directory, fileName + postfix + extension);
                    // Two archivings within the same second would otherwise collide.
                    for (int i = 1; File.Exists(archiveFilePath); i++) archiveFilePath = Path.Combine(directory, $"{fileName}{postfix}_{i}{extension}");

                    logFileInfo.MoveTo(archiveFilePath);

                    CleanupUncompressedArchiveFiles();
                }
            });
        }

        private void AddToCompressedArchive(FileInfo logFileInfo, FileInfo archiveInfo)
        {
            using (var fileStream = new FileStream(archiveInfo.FullName, FileMode.OpenOrCreate))
            {
                using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Update, true))
                {
                    archive.CreateEntryFromFile(logFileInfo.FullName, logFileInfo.CreationTime.ToString("yyyy-MM-dd_HH-mm-ss") + " until " + logFileInfo.LastWriteTime.ToString("yyyy-MM-dd_HH-mm-ss") + ".txt", config.compressionLevel);
                }

                using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Update, true))
                {
                    List<ZipArchiveEntry> entries = new List<ZipArchiveEntry>(archive.Entries);
                    entries.Sort(nameComparer);
                    long limit = GetArchiveLimitInBytes();
                    long overallLength = 0;
                    bool limitReached = false;
                    foreach (var entry in entries)
                    {
                        // Once an entry exceeds the limit, it and all older entries are deleted.
                        if (!limitReached && overallLength + entry.CompressedLength <= limit) overallLength += entry.CompressedLength;
                        else
                        {
                            limitReached = true;
                            entry.Delete();
                        }
                    }
                }
            }
        }

        private void CleanupUncompressedArchiveFiles()
        {
            var logFileInfo = new FileInfo(config.logFilePath);
            var directory = logFileInfo.Directory;
            if (directory == null || !directory.Exists) return;

            string fileName = logFileInfo.Name;
            string extension = Path.GetExtension(fileName);
            string prefix = string.IsNullOrEmpty(extension) ? fileName : fileName.Substring(0, fileName.Length - extension.Length);
            string searchPattern = prefix + "*" + extension;

            List<FileInfo> archiveFiles = new List<FileInfo>();
            foreach (var file in directory.GetFiles(searchPattern))
            {
                // Skip the active log file that may get recreated concurrently.
                if (file.FullName.Equals(logFileInfo.FullName, StringComparison.OrdinalIgnoreCase)) continue;
                archiveFiles.Add(file);
            }

            // Newest first, so oldest files are the ones deleted when the limit is exceeded.
            archiveFiles.Sort((f1, f2) => f2.LastWriteTimeUtc.CompareTo(f1.LastWriteTimeUtc));

            long limit = GetArchiveLimitInBytes();
            long overallLength = 0;
            bool limitReached = false;
            foreach (var file in archiveFiles)
            {
                // Once a file exceeds the limit, it and all older files are deleted.
                if (!limitReached && overallLength + file.Length <= limit) overallLength += file.Length;
                else
                {
                    limitReached = true;
                    file.Delete();
                }
            }
        }

        private long GetArchiveLimitInBytes() => (long)((double)config.logFilesArchiveLimitInMB * 1024 * 1024);
    }
}
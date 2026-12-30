using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Logging
{
    public class FileLoggerTests
    {
        [Fact]
        public async Task CorruptedArchive_IsDeletedAndRecreated()
        {
            string dir = Path.Combine(Path.GetTempPath(), "FileLoggerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "log.txt");
            string archivePath = Path.Combine(dir, "archive.zip");
            File.WriteAllText(logPath, "some log content");
            File.WriteAllBytes(archivePath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });

            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = archivePath,
                newFileOnStartup = true,
                compressedArchive = true
            });

            try
            {
                var timeout = DateTime.UtcNow.AddSeconds(10);
                while (File.Exists(logPath) && DateTime.UtcNow < timeout) await Task.Delay(50);

                Assert.False(File.Exists(logPath));
                // Corrupted content was replaced by a fresh zip archive (local file header signature "PK\x03\x04").
                var bytes = File.ReadAllBytes(archivePath);
                Assert.True(bytes.Length > 4);
                Assert.Equal(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, bytes.AsSpan(0, 4).ToArray());
            }
            finally
            {
                logger.Stop();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public async Task RepeatedStart_KeepsSingleWriterLoop_AndRestartAfterStopWorks()
        {
            string dir = Path.Combine(Path.GetTempPath(), "FileLoggerTests_" + Guid.NewGuid().ToString("N"));
            string logPath = Path.Combine(dir, "log.txt");
            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = false,
                delayAfterWritingInMs = 0
            });

            try
            {
                var runTask = GetRunTask(logger);
                logger.Start();
                Assert.Same(runTask, GetRunTask(logger));

                logger.Stop();
                logger.Start();
                Assert.NotSame(runTask, GetRunTask(logger));

                logger.Post(new LogMessage(Loglevel.ERROR, "restarted logger message"));

                var timeout = DateTime.UtcNow.AddSeconds(10);
                while (!LogContains(logPath, "restarted logger message") && DateTime.UtcNow < timeout) await Task.Delay(50);
                Assert.True(LogContains(logPath, "restarted logger message"));
            }
            finally
            {
                logger.Stop();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public async Task UncompressedArchive_WithDottedDirectory_IsCreatedNextToLogFile()
        {
            string dir = Path.Combine(Path.GetTempPath(), "FileLoggerTests_" + Guid.NewGuid().ToString("N") + ".dotted");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "log.txt");
            File.WriteAllText(logPath, "some log content");

            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = true,
                compressedArchive = false
            });

            try
            {
                var timeout = DateTime.UtcNow.AddSeconds(10);
                while (File.Exists(logPath) && DateTime.UtcNow < timeout) await Task.Delay(50);

                Assert.False(File.Exists(logPath));
                var archived = Assert.Single(Directory.GetFiles(dir, "log_*.txt"));
                Assert.Equal("some log content", File.ReadAllText(archived));
            }
            finally
            {
                logger.Stop();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public async Task UncompressedArchive_WithExistingArchiveName_UsesUniqueName()
        {
            string dir = Path.Combine(Path.GetTempPath(), "FileLoggerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "log.txt");
            File.WriteAllText(logPath, "new content");
            var time = new DateTime(2020, 1, 2, 3, 4, 5);
            File.SetCreationTime(logPath, time);
            File.SetLastWriteTime(logPath, time);
            string existingArchivePath = Path.Combine(dir, "log_2020-01-02_03-04-05 until 2020-01-02_03-04-05.txt");
            File.WriteAllText(existingArchivePath, "old content");

            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = true,
                compressedArchive = false
            });

            try
            {
                var timeout = DateTime.UtcNow.AddSeconds(10);
                while (File.Exists(logPath) && DateTime.UtcNow < timeout) await Task.Delay(50);

                Assert.False(File.Exists(logPath));
                Assert.Equal("old content", File.ReadAllText(existingArchivePath));
                Assert.Equal(2, Directory.GetFiles(dir, "log_*.txt").Length);
            }
            finally
            {
                logger.Stop();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public async Task WritesMessagesUpToConfiguredLevel_WithConfiguredFormat()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = false,
                delayAfterWritingInMs = 0,
                logFileLoglevel = Loglevel.INFO,
                logFileLogFormat = "{1}|{2}"
            });

            try
            {
                logger.Post("ignored non-log message");
                logger.Post(new LogMessage(Loglevel.DEBUG, "debug message"));
                var info = new LogMessage(Loglevel.INFO, "info message");
                logger.Post(in info);
                await logger.PostAsync(new LogMessage(Loglevel.ERROR, "error message"));

                await WaitUntil(() => LogContains(logPath, "ERROR|error message"));
                string content = ReadShared(logPath);
                Assert.Contains("INFO|info message", content);
                Assert.DoesNotContain("debug message", content);
                Assert.DoesNotContain("ignored", content);
            }
            finally
            {
                logger.Stop();
                TryDeleteDir(dir);
            }
        }

        [Fact]
        public async Task SizeLimit_MovesLogFileToCompressedArchive_AndPrunesOldEntries()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            string archivePath = Path.Combine(dir, "archive.zip");
            using (var stream = new FileStream(archivePath, FileMode.Create))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                // Incompressible, so the old entry alone exceeds the limit of 1 MB.
                var oldEntry = archive.CreateEntry("2000-01-01_00-00-00 until 2000-01-01_00-00-01.txt");
                using var entryStream = oldEntry.Open();
                entryStream.Write(RandomBytes(2 * 1024 * 1024), 0, 2 * 1024 * 1024);
            }

            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = archivePath,
                newFileOnStartup = false,
                delayAfterWritingInMs = 0,
                logFileSizeLimitInMB = 0.00001f,
                logFilesArchiveLimitInMB = 1
            });

            try
            {
                logger.Post(new LogMessage(Loglevel.INFO, "message exceeding the tiny size limit"));

                // The log file is deleted only after the archive was written and pruned, so wait for both.
                await WaitUntil(() => ArchiveEntryNames(archivePath).Length == 1 && !ArchiveEntryNames(archivePath)[0].StartsWith("2000") && !File.Exists(logPath));
                var entryName = Assert.Single(ArchiveEntryNames(archivePath));
                Assert.DoesNotContain("2000-01-01", entryName);
                Assert.False(File.Exists(logPath));
            }
            finally
            {
                logger.Stop();
                TryDeleteDir(dir);
            }
        }

        [Fact]
        public async Task UncompressedArchive_DeletesOldestFilesBeyondLimit()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            File.WriteAllText(logPath, "current content");
            string oldArchivePath = Path.Combine(dir, "log_old.txt");
            File.WriteAllBytes(oldArchivePath, RandomBytes(2 * 1024 * 1024));
            File.SetLastWriteTimeUtc(oldArchivePath, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = true,
                compressedArchive = false,
                logFilesArchiveLimitInMB = 1
            });

            try
            {
                await WaitUntil(() => !File.Exists(oldArchivePath));
                Assert.False(File.Exists(oldArchivePath));
                var archived = Assert.Single(Directory.GetFiles(dir, "log_*.txt"));
                Assert.Equal("current content", File.ReadAllText(archived));
            }
            finally
            {
                logger.Stop();
                TryDeleteDir(dir);
            }
        }

        [Fact]
        public async Task UncompressedArchive_FileLargerThanLimit_IsNotKept()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            File.WriteAllText(logPath, new string('x', 2000));

            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = true,
                compressedArchive = false,
                logFilesArchiveLimitInMB = 0.001f // ~1 KB
            });

            try
            {
                await WaitUntil(() => !File.Exists(logPath));
                await Task.Delay(100);
                Assert.Empty(Directory.GetFiles(dir, "log*.txt"));
            }
            finally
            {
                logger.Stop();
                TryDeleteDir(dir);
            }
        }

        [Fact]
        public async Task Dispose_WritesQueuedMessagesWithoutWaitingForTheDelay()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = false,
                delayAfterWritingInMs = 60_000
            });

            try
            {
                logger.Post(new LogMessage(Loglevel.INFO, "first message"));
                await WaitUntil(() => LogContains(logPath, "first message"));
                Assert.True(LogContains(logPath, "first message"));

                // The loop is now in its 60 s delay; INFO does not bypass it.
                logger.Post(new LogMessage(Loglevel.INFO, "queued message"));
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                logger.Dispose();
                stopwatch.Stop();

                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"Dispose took {stopwatch.Elapsed}");
                Assert.True(LogContains(logPath, "queued message"));
                Assert.True(GetRunTask(logger).IsCompleted);

                logger.Post(new LogMessage(Loglevel.ERROR, "message after dispose"));
                await Task.Delay(100);
                Assert.False(LogContains(logPath, "message after dispose"));
                Assert.Throws<ObjectDisposedException>(() => logger.Start());
                logger.Dispose(); // second call is a no-op
            }
            finally
            {
                logger.Dispose();
                TryDeleteDir(dir);
            }
        }

        private static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            new Random(42).NextBytes(bytes);
            return bytes;
        }

        [Fact]
        public async Task QueueOverflow_WritesWarning()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = false,
                delayAfterWritingInMs = 0,
                maxQueueSize = 2
            });

            try
            {
                // The writer loop starts after a short delay, so the queue overflows meanwhile.
                for (int i = 0; i < 5; i++) logger.Post(new LogMessage(Loglevel.INFO, "message " + i));

                await WaitUntil(() => LogContains(logPath, "message 1"));
                string content = ReadShared(logPath);
                Assert.Contains("LOGGING QUEUE OVERFLOW", content);
                Assert.Contains("message 0", content);
                Assert.DoesNotContain("message 4", content);
            }
            finally
            {
                logger.Stop();
                TryDeleteDir(dir);
            }
        }

        [Fact]
        public async Task ImportantMessage_SkipsDelayAfterWriting()
        {
            string dir = NewTempDir();
            string logPath = Path.Combine(dir, "log.txt");
            var logger = new FileLogger(new FileLogger.Config()
            {
                logFilePath = logPath,
                archiveFilePath = Path.Combine(dir, "archive.zip"),
                newFileOnStartup = false,
                delayAfterWritingInMs = 60_000
            });

            try
            {
                logger.Post(new LogMessage(Loglevel.INFO, "first message"));
                await WaitUntil(() => LogContains(logPath, "first message"));

                logger.Post(new LogMessage(Loglevel.ERROR, "urgent message"));

                await WaitUntil(() => LogContains(logPath, "urgent message"));
                Assert.True(LogContains(logPath, "urgent message"));
            }
            finally
            {
                logger.Stop();
                TryDeleteDir(dir);
            }
        }

        private static string NewTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "FileLoggerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            var timeout = DateTime.UtcNow.AddSeconds(10);
            while (!condition() && DateTime.UtcNow < timeout) await Task.Delay(50);
        }

        private static string[] ArchiveEntryNames(string archivePath)
        {
            try
            {
                using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                return archive.Entries.Select(e => e.Name).ToArray();
            }
            catch (IOException)
            {
                return Array.Empty<string>();
            }
            catch (InvalidDataException)
            {
                return Array.Empty<string>();
            }
        }

        private static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        private static Task GetRunTask(FileLogger logger)
        {
            var field = typeof(FileLogger).GetField("runTask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(field);
            return (Task)field.GetValue(logger);
        }

        private static bool LogContains(string path, string text)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Contains(text);
            }
            catch (IOException)
            {
                return false;
            }
        }
    }
}

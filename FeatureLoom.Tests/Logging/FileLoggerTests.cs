using System;
using System.IO;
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

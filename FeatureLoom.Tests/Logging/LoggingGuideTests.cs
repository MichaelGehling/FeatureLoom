using FeatureLoom.DependencyInversion;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.MessageFlow;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace FeatureLoom.Logging;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Logging/README.md.</summary>
public class LoggingGuideTests
{
    private static InMemoryLogger ConnectMemoryLogger()
    {
        var memoryLogger = new InMemoryLogger(100);
        Log.SyncLogSource.ConnectTo(memoryLogger);
        return memoryLogger;
    }

    [Fact]
    public void QuickStart()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var memoryLogger = ConnectMemoryLogger();

        Log.INFO("Service started");
        Log.ERROR("Connection lost", "Retrying in 5 s");

        int count = 42;
        OptLog.INFO()?.Build($"Processed {count} items");
        OptLog.TRACE()?.Build($"Item {count} done");

        var messages = memoryLogger.GetAllLogMessages();
        Assert.Equal(new[] { "Service started", "Connection lost", "Processed 42 items" }, messages.Select(m => m.message).ToArray());
        Assert.Equal("\n  Retrying in 5 s", messages[1].detailText);
        Assert.Null(OptLog.TRACE());
        testContext.logErrors.Clear();
    }

    [Fact]
    public void LogFacade()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var memoryLogger = ConnectMemoryLogger();

        Log.FORCE("Version 1.2 starting");
        Log.WARNING("Disk almost full", detailText: "C: 95 %");
        Log.ERROR("Unexpected state", addStackTrace: true);
        Log.INFO(this.GetHandle(), "Connected");
        Log.CRITICAL("Database lost");

        Log.LogOnException("Loading config",
            () => throw new InvalidOperationException("File missing"),
            rethrowException: false);

        Log.Settings.addStackTraceToErrors = true;
        Log.ERROR("With stack trace");

        var messages = memoryLogger.GetAllLogMessages();
        Assert.Equal(new[] { Loglevel.IMPORTANT, Loglevel.WARNING, Loglevel.ERROR, Loglevel.INFO, Loglevel.CRITICAL, Loglevel.ERROR, Loglevel.ERROR }, messages.Select(m => m.level).ToArray());
        Assert.Contains(nameof(LogFacade), messages[2].detailText);
        Assert.Equal(this.GetHandle().ToString(), messages[3].logContext);
        Assert.Contains("Loading config", messages[5].message);
        Assert.Contains("File missing", messages[5].detailText);
        Assert.Contains(nameof(LogFacade), messages[6].detailText);
        testContext.logErrors.Clear();
        testContext.logWarnings.Clear();
    }

    [Fact]
    public void OptLogFilters()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var memoryLogger = ConnectMemoryLogger();

        OptLog.ApplySettings(new OptLogService.Settings()
        {
            globalLogLevel = Loglevel.WARNING,
            whiteListFilterSettings =
            {
                new OptLogService.LogFilterSettings() { sourceFileMask = "*Network*", maxloglevel = Loglevel.DEBUG }
            },
            blackListFilterSettings =
            {
                new OptLogService.LogFilterSettings() { contextMask = "HealthCheck*", minloglevel = Loglevel.WARNING }
            }
        });

        OptLog.WARNING("HealthCheck-DB")?.Build("Slow response");
        OptLog.INFO()?.Build("Not from network code");
        Assert.Empty(memoryLogger.GetAllLogMessages());

        // The whitelist filter enables DEBUG for matching source files.
        Assert.NotNull(Service<OptLogService>.Instance.DEBUG(sourceFile: @"C:\src\NetworkClient.cs"));
        Assert.Null(Service<OptLogService>.Instance.TRACE(sourceFile: @"C:\src\NetworkClient.cs"));
        // The blacklist filter doesn't apply to ERROR.
        OptLog.ERROR("HealthCheck-DB")?.Build("Failed");
        Assert.Single(memoryLogger.GetAllLogMessages());

        OptLog.LogContext = "Request42";
        OptLog.WARNING()?.Build("Retrying");
        OptLog.LogContext = null;

        Assert.Equal("Request42", memoryLogger.GetAllLogMessages().Last().logContext);
        testContext.logErrors.Clear();
        testContext.logWarnings.Clear();
    }

    [Fact]
    public void SettingsFromStorage()
    {
        using var testContext = TestHelper.PrepareTestContext();
        Assert.True(new OptLogService.Settings() { globalLogLevel = Loglevel.DEBUG }.TryWriteToStorage());
        Assert.True(new LogService.Config() { addStackTraceToErrors = true }.TryWriteToStorage());

        var settings = new OptLogService.Settings();
        if (settings.TryUpdateFromStorage(false)) OptLog.ApplySettings(settings);
        Log.Settings.TryUpdateFromStorage(false);

        Assert.Equal(Loglevel.DEBUG, OptLog.GlobalLoglevel);
        Assert.True(Log.Settings.addStackTraceToErrors);
    }

    [Fact]
    public void Loggers()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string dir = Path.Combine(Path.GetTempPath(), "LoggingGuideTests_" + Guid.NewGuid().ToString("N"));

        Log.DefaultConsoleLogger.config.loglevel = Loglevel.INFO;
        Log.DefaultFileLogger.config.logFileLoglevel = Loglevel.DEBUG;

        var fileLogger = new FileLogger(new FileLogger.Config()
        {
            logFilePath = Path.Combine(dir, "network.txt"),
            archiveFilePath = Path.Combine(dir, "networkArchive.zip"),
            logFileSizeLimitInMB = 2,
            logFilesArchiveLimitInMB = 20
        });
        Log.SyncLogSource.ConnectTo(fileLogger);
        try
        {
            Log.INFO("Written to network.txt");

            Log.SyncLogSource.DisconnectFrom(fileLogger);
            fileLogger.Dispose();

            Assert.True(FileContains(Path.Combine(dir, "network.txt"), "Written to network.txt"));
        }
        finally
        {
            Log.SyncLogSource.DisconnectFrom(fileLogger);
            fileLogger.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void CustomSinks()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var memoryLogger = new InMemoryLogger(1000);
        Log.SyncLogSource.ConnectTo(memoryLogger);

        int errorCount = 0;
        var errorCounter = new ProcessingEndpoint<LogMessage>(msg => { if (msg.level <= Loglevel.ERROR) errorCount++; });
        Log.SyncLogSource.ConnectTo(errorCounter);

        Log.ERROR("Something failed");
        LogMessage last = memoryLogger.GetAllLogMessages().Last();
        string line = last.Print("{1}: {2}");

        Assert.Equal("ERROR: Something failed", line);
        Assert.Equal(1, errorCount);
        Assert.Single(testContext.logErrors);
        testContext.logErrors.Clear();
    }

    private static bool FileContains(string path, string text)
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

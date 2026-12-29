using FeatureLoom.DependencyInversion;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Logging
{
    public class LogServiceTests
    {
        private static InMemoryLogger ConnectMemoryLogger()
        {
            var memoryLogger = new InMemoryLogger(100);
            Log.SyncLogSource.ConnectTo(memoryLogger);
            return memoryLogger;
        }

        [Fact]
        public void LogOnException_UsesGivenExceptionLogLevel()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();

            Log.LogOnException("failing action", () => throw new InvalidOperationException("boom"), rethrowException: false, exceptionLogLevel: Loglevel.WARNING);

            var messages = memoryLogger.GetAllLogMessages();
            var exceptionMessage = Assert.Single(messages);
            Assert.Equal(Loglevel.WARNING, exceptionMessage.level);
            Assert.Contains("failing action", exceptionMessage.message);
            Assert.Contains("boom", exceptionMessage.detailText);
        }

        [Fact]
        public void LogOnException_WithNullDescription_UsesFallbackForStartAndFinish()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();

            Log.LogOnException(null, () => { }, logActionStart: true, logActionFinished: true);

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(2, messages.Length);
            Assert.Equal("Starting: Action.", messages[0].message);
            Assert.Equal("Finished: Action.", messages[1].message);
        }

        [Fact]
        public void LogOnException_RethrowsByDefault()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();

            Assert.Throws<InvalidOperationException>(() => Log.LogOnException("rethrowing action", () => throw new InvalidOperationException()));

            var message = Assert.Single(memoryLogger.GetAllLogMessages());
            Assert.Equal(Loglevel.ERROR, message.level);
            Assert.DoesNotContain("Process will continue", message.message);
        }

        [Fact]
        public void LevelMethods_SendMessagesWithLevelAndCallerInfo()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();

            Log.FORCE("force");
            Log.ERROR("error");
            Log.WARNING("warning");
            Log.INFO("info");
            Log.DEBUG("debug", "detail");
            Log.TRACE("trace");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(new[] { Loglevel.IMPORTANT, Loglevel.ERROR, Loglevel.WARNING, Loglevel.INFO, Loglevel.DEBUG, Loglevel.TRACE }, messages.Select(m => m.level).ToArray());
            Assert.Equal(new[] { "force", "error", "warning", "info", "debug", "trace" }, messages.Select(m => m.message).ToArray());
            Assert.All(messages, m => Assert.Equal(nameof(LevelMethods_SendMessagesWithLevelAndCallerInfo), m.caller));
            Assert.All(messages, m => Assert.EndsWith("LogServiceTests.cs", m.sourceFile));
            Assert.All(messages, m => Assert.Null(m.logContext));
            Assert.Equal("\n  detail", messages[4].detailText);
            Assert.Equal("", messages[0].detailText);
        }

        [Fact]
        public void LevelMethods_WithContextHandle_UseHandleAsContext()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var handle = new object().GetHandle();

            Log.FORCE(handle, "force");
            Log.ERROR(handle, "error");
            Log.WARNING(handle, "warning");
            Log.INFO(handle, "info");
            Log.DEBUG(handle, "debug");
            Log.TRACE(handle, "trace");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(new[] { Loglevel.IMPORTANT, Loglevel.ERROR, Loglevel.WARNING, Loglevel.INFO, Loglevel.DEBUG, Loglevel.TRACE }, messages.Select(m => m.level).ToArray());
            Assert.All(messages, m => Assert.Equal(handle.ToString(), m.logContext));
            Assert.All(messages, m => Assert.Equal(nameof(LevelMethods_WithContextHandle_UseHandleAsContext), m.caller));
        }

        [Fact]
        public void AddStackTrace_AppendsCurrentStackTraceToDetails()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var handle = new object().GetHandle();

            Log.FORCE("a", "detail", true);
            Log.ERROR("b", addStackTrace: true);
            Log.WARNING("c", addStackTrace: true);
            Log.INFO("d", addStackTrace: true);
            Log.DEBUG("e", addStackTrace: true);
            Log.TRACE("f", addStackTrace: true);
            Log.FORCE(handle, "g", addStackTrace: true);
            Log.ERROR(handle, "h", addStackTrace: true);
            Log.WARNING(handle, "i", addStackTrace: true);
            Log.INFO(handle, "j", addStackTrace: true);
            Log.DEBUG(handle, "k", addStackTrace: true);
            Log.TRACE(handle, "l", addStackTrace: true);

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(12, messages.Length);
            Assert.All(messages, m => Assert.Contains(nameof(AddStackTrace_AppendsCurrentStackTraceToDetails), m.detailText));
            Assert.All(messages, m => Assert.DoesNotContain("get_StackTrace", m.detailText));
            Assert.StartsWith("\n  detail\n", messages[0].detailText);
        }

        [Fact]
        public void AddStackTraceToErrors_AppendsStackTraceToAllErrors()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            Log.Settings.addStackTraceToErrors = true;

            Log.ERROR("error");
            Log.ERROR(new object().GetHandle(), "error with handle");
            Log.WARNING("warning");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Contains(nameof(AddStackTraceToErrors_AppendsStackTraceToAllErrors), messages[0].detailText);
            Assert.Contains(nameof(AddStackTraceToErrors_AppendsStackTraceToAllErrors), messages[1].detailText);
            Assert.Equal("", messages[2].detailText);
        }

        [Fact]
        public void Critical_SendsCriticalMessages_AndAddsStackTraceLikeErrors()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var handle = new object().GetHandle();

            Log.CRITICAL("critical", "detail");
            Log.CRITICAL(handle, "critical with handle", addStackTrace: true);
            Log.Settings.addStackTraceToErrors = true;
            Log.CRITICAL("critical with configured stack trace");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(3, messages.Length);
            Assert.All(messages, m => Assert.Equal(Loglevel.CRITICAL, m.level));
            Assert.All(messages, m => Assert.Equal(nameof(Critical_SendsCriticalMessages_AndAddsStackTraceLikeErrors), m.caller));
            Assert.Equal("\n  detail", messages[0].detailText);
            Assert.Null(messages[0].logContext);
            Assert.Equal(handle.ToString(), messages[1].logContext);
            Assert.Contains(nameof(Critical_SendsCriticalMessages_AndAddsStackTraceLikeErrors), messages[1].detailText);
            Assert.Contains(nameof(Critical_SendsCriticalMessages_AndAddsStackTraceLikeErrors), messages[2].detailText);
        }

        [Fact]
        public void AddStackTrace_StartsAtTheCaller()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            Log.Settings.addStackTraceToErrors = true;

            Log.ERROR("explicit", addStackTrace: true);
            Log.ERROR(new object().GetHandle(), "configured");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(2, messages.Length);
            Assert.All(messages, m => Assert.DoesNotContain("FeatureLoom.Logging.LogService.", m.detailText));
            Assert.All(messages, m => Assert.DoesNotContain("FeatureLoom.Logging.Log.", m.detailText));
            Assert.All(messages, m => Assert.DoesNotContain("System.Environment.", m.detailText));
            Assert.All(messages, m => Assert.Contains(nameof(AddStackTrace_StartsAtTheCaller), m.detailText));
        }

        [Fact]
        public async Task QueuedLogSource_DeliversAsynchronously()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = new InMemoryLogger(10);
            Log.QueuedLogSource.ConnectTo(memoryLogger);

            Log.SendLogMessage(new LogMessage(Loglevel.INFO, "queued"));

            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (memoryLogger.GetAllLogMessages().Length == 0 && DateTime.UtcNow < timeout) await Task.Delay(10);
            Assert.Equal("queued", Assert.Single(memoryLogger.GetAllLogMessages()).message);
        }

        [Fact]
        public void LogSink_AcceptsMessagesDirectly()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();

            Log.LogSink.Post(new LogMessage(Loglevel.INFO, "direct"));

            Assert.Equal("direct", Assert.Single(memoryLogger.GetAllLogMessages()).message);
        }

        [Fact]
        public void DefaultLoggers_CanBeReplaced()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = Service<LogService>.Instance;
            Assert.NotNull(Log.DefaultConsoleLogger);
            Assert.NotNull(Log.DefaultFileLogger);
            Assert.Same(service.Settings, Log.Settings);

            var consoleLogger = new ConsoleLogger();
            Log.DefaultConsoleLogger = consoleLogger;
            Assert.Same(consoleLogger, service.DefaultConsoleLogger);

            var fileLogger = Log.DefaultFileLogger;
            fileLogger.Stop();
            Log.DefaultFileLogger = fileLogger;
            Assert.Same(fileLogger, service.DefaultFileLogger);
        }
    }
}

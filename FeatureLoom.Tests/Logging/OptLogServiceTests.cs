using FeatureLoom.Helpers;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Logging
{
    public class OptLogServiceTests
    {
        private static InMemoryLogger ConnectMemoryLogger()
        {
            var memoryLogger = new InMemoryLogger(100);
            Log.SyncLogSource.ConnectTo(memoryLogger);
            return memoryLogger;
        }

        [Fact]
        public void AddBlackListFilter_DoesNotDeadlock()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();

            // A dedicated background thread, so a deadlock can neither be inlined into the test thread nor block the test host.
            var thread = new Thread(() => service.AddBlackListFilter(new OptLogService.LogFilterSettings() { methodMask = "*" })) { IsBackground = true };
            thread.Start();

            Assert.True(thread.Join(TimeSpan.FromSeconds(5)), "AddBlackListFilter did not return.");
            Assert.Null(service.ERROR());
        }

        [Fact]
        public void LineFilter_WithOnlyMinLine_IsApplied()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();
            service.AddBlackListFilter(new OptLogService.LogFilterSettings() { minLine = 1_000_000 });

            using var logger = service.ERROR();

            Assert.NotNull(logger);
        }

        [Fact]
        public void LineFilter_WithOnlyMaxLine_IsApplied()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();
            service.AddBlackListFilter(new OptLogService.LogFilterSettings() { maxLine = 1 });

            using var logger = service.ERROR();

            Assert.NotNull(logger);
        }

        [Fact]
        public void ContextMaskFilter_DoesNotMatchMessagesWithoutContext()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();
            service.AddBlackListFilter(new OptLogService.LogFilterSettings() { contextMask = "Noisy*" });

            using (var logger = service.ERROR()) Assert.NotNull(logger);
            using (var logger = service.ERROR("Other")) Assert.NotNull(logger);
            Assert.Null(service.ERROR("NoisyComponent"));
        }

        [Fact]
        public void Build_WithStackTrace_KeepsFullStackTraceIfBuildFrameIsMissing()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService();
            var logger = service.ERROR();
            Assert.NotNull(logger);

            // Invoking the helper directly removes the Build frame the stack trace is normally shortened at.
            var buildHelper = typeof(FilteredLoggerExtension).GetMethod("BuildHelper", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(buildHelper);
            buildHelper.Invoke(null, new object[] { logger, "message", null, true });

            var message = Assert.Single(memoryLogger.GetAllLogMessages());
            Assert.Contains(nameof(Build_WithStackTrace_KeepsFullStackTraceIfBuildFrameIsMissing), message.detailText);
        }

        [Fact]
        public void Send_ReturnsLoggerToPool()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService();
            var logger = service.ERROR();
            Assert.NotNull(logger);

            logger.Send(new LogMessage(Loglevel.ERROR, "prepared"));

            Assert.Equal("prepared", Assert.Single(memoryLogger.GetAllLogMessages()).message);
            // A logger returned to the pool is reset, so it no longer references its service.
            var parentField = typeof(OptLogService.FilteredLogger).GetField("parent", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.Null(parentField.GetValue(logger));
        }

        [Fact]
        public void DefaultSettings_LogUpToInfo()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();

            Assert.Equal(Loglevel.INFO, service.GlobalLoglevel);
            using (var logger = service.IMPORTANT()) Assert.NotNull(logger);
            using (var logger = service.CRITICAL()) Assert.NotNull(logger);
            using (var logger = service.ERROR()) Assert.NotNull(logger);
            using (var logger = service.WARNING()) Assert.NotNull(logger);
            using (var logger = service.INFO()) Assert.NotNull(logger);
            Assert.Null(service.DEBUG());
            Assert.Null(service.TRACE());
        }

        [Fact]
        public void LevelMethods_BuildMessagesWithTheirLevelAndCallerInfo()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService(new OptLogService.Settings() { globalLogLevel = Loglevel.TRACE, logLevelsToAddStackTrace = new() });

            service.IMPORTANT()?.Build("m0");
            service.CRITICAL()?.Build("m1");
            service.ERROR()?.Build("m2");
            service.WARNING()?.Build("m3");
            service.INFO()?.Build("m4");
            service.DEBUG()?.Build("m5");
            service.TRACE()?.Build("m6");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(7, messages.Length);
            for (int i = 0; i < messages.Length; i++)
            {
                Assert.Equal((Loglevel)i, messages[i].level);
                Assert.Equal("m" + i, messages[i].message);
                Assert.Equal(nameof(LevelMethods_BuildMessagesWithTheirLevelAndCallerInfo), messages[i].caller);
                Assert.EndsWith("OptLogServiceTests.cs", messages[i].sourceFile);
                Assert.True(messages[i].sourceLine > 0);
                Assert.Null(messages[i].detailText);
            }
        }

        [Fact]
        public void WithLevel_ReturnsLoggerForEachDefinedLevel()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService(new OptLogService.Settings() { globalLogLevel = Loglevel.TRACE, logLevelsToAddStackTrace = new() });

            foreach (Loglevel level in Enum.GetValues(typeof(Loglevel))) service.WithLevel(level)?.Build(level.ToString());

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(7, messages.Length);
            foreach (var message in messages) Assert.Equal(message.level.ToString(), message.message);
            Assert.Null(service.WithLevel((Loglevel)99));
        }

        [Fact]
        public void WhiteListFilter_EnablesLessImportantLevels()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService(new OptLogService.Settings() { globalLogLevel = Loglevel.WARNING });
            service.AddWhiteListFilter(new OptLogService.LogFilterSettings() { methodMask = "Enabled*", maxloglevel = Loglevel.DEBUG });

            using (var logger = service.DEBUG(method: "EnabledMethod")) Assert.NotNull(logger);
            using (var logger = service.INFO(method: "EnabledMethod")) Assert.NotNull(logger);
            Assert.Null(service.TRACE(method: "EnabledMethod"));
            Assert.Null(service.DEBUG(method: "OtherMethod"));
        }

        [Fact]
        public void BlackListFilter_WithLevelRange_SuppressesOnlyLevelsInRange()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();
            service.AddBlackListFilter(new OptLogService.LogFilterSettings() { minloglevel = Loglevel.WARNING, maxloglevel = Loglevel.INFO });

            using (var logger = service.ERROR()) Assert.NotNull(logger);
            Assert.Null(service.WARNING());
            Assert.Null(service.INFO());
        }

        [Fact]
        public void BlackListFilter_SourceFileAndLineMasks_AreCombined()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();
            service.AddBlackListFilter(new OptLogService.LogFilterSettings() { sourceFileMask = "*Noisy.cs", minLine = 10, maxLine = 20 });

            Assert.Null(service.ERROR(sourceFile: @"C:\src\Noisy.cs", sourceLine: 15));
            using (var logger = service.ERROR(sourceFile: @"C:\src\Noisy.cs", sourceLine: 21)) Assert.NotNull(logger);
            using (var logger = service.ERROR(sourceFile: @"C:\src\Quiet.cs", sourceLine: 15)) Assert.NotNull(logger);
        }

        [Fact]
        public void ApplySettings_ReplacesFilters()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService();
            service.AddBlackListFilter(new OptLogService.LogFilterSettings());
            Assert.Null(service.ERROR());

            service.ApplySettings(new OptLogService.Settings()
            {
                globalLogLevel = Loglevel.ERROR,
                whiteListFilterSettings = { new OptLogService.LogFilterSettings() { contextMask = "Verbose" } },
                blackListFilterSettings = { new OptLogService.LogFilterSettings() { contextMask = "Muted" } }
            });

            Assert.Equal(Loglevel.ERROR, service.GlobalLoglevel);
            using (var logger = service.ERROR()) Assert.NotNull(logger);
            Assert.Null(service.ERROR("Muted"));
            Assert.Null(service.TRACE());
            using (var logger = service.TRACE("Verbose")) Assert.NotNull(logger);

            service.ApplySettings(null);
            Assert.Equal(Loglevel.INFO, service.GlobalLoglevel);
        }

        [Fact]
        public void ApplySettings_CreatesEachFilterOnlyOnce()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var service = new OptLogService(new OptLogService.Settings()
            {
                whiteListFilterSettings = { new OptLogService.LogFilterSettings() { contextMask = "Verbose" } },
                blackListFilterSettings = { new OptLogService.LogFilterSettings() { contextMask = "Muted" } }
            });

            object FirstFilter(string fieldName)
            {
                var field = typeof(OptLogService).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(field);
                return ((Array)field.GetValue(service)).GetValue(0);
            }

            Assert.Same(FirstFilter("whiteListFilters_DEBUG"), FirstFilter("whiteListFilters_TRACE"));
            Assert.Same(FirstFilter("blackListFilters_ERROR"), FirstFilter("blackListFilters_INFO"));
        }

        [Fact]
        public void Settings_CanBeLoadedFromStorageExplicitly()
        {
            using var testContext = TestHelper.PrepareTestContext();
            Assert.True(new OptLogService.Settings() { globalLogLevel = Loglevel.DEBUG }.TryWriteToStorage());

            var settings = new OptLogService.Settings();
            Assert.True(settings.TryUpdateFromStorage(false));
            OptLog.ApplySettings(settings);

            Assert.Equal(Loglevel.DEBUG, OptLog.GlobalLoglevel);
        }

        [Fact]
        public async Task RoamingContext_IsUsedForMessagesAndFilters()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService(new OptLogService.Settings() { logLevelsToAddStackTrace = new() });
            service.AddBlackListFilter(new OptLogService.LogFilterSettings() { contextMask = "Muted*" });
            Assert.Null(service.LogContext);

            await Task.Run(() =>
            {
                service.LogContext = "Request42";
                service.INFO()?.Build("roaming");
                service.INFO("Explicit")?.Build("explicit");
                service.LogContext = "MutedRequest";
                Assert.Null(service.INFO());
                Assert.Equal("MutedRequest", service.LogContext);
            });

            Assert.Null(service.LogContext);
            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(2, messages.Length);
            Assert.Equal("Request42", messages[0].logContext);
            Assert.Equal("Explicit", messages[1].logContext);
        }

        [Fact]
        public void RoamingContext_IsUsedWithoutAnyFilters()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService(new OptLogService.Settings() { logLevelsToAddStackTrace = new() });

            service.INFO()?.Build("before context exists");
            service.LogContext = "Roaming";
            service.INFO()?.Build("with context");
            service.LogContext = null;
            service.INFO()?.Build("context cleared");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(new string[] { null, "Roaming", null }, messages.Select(m => m.logContext).ToArray());
        }

        [Fact]
        public void Build_Overloads_ComposeDetailText()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService(new OptLogService.Settings() { logLevelsToAddStackTrace = new() });
            Exception thrown;
            try { throw new InvalidOperationException("inner"); }
            catch (Exception e) { thrown = new AggregateException(e); }

            service.INFO()?.Build("plain");
            service.INFO()?.Build("withTrace", true);
            service.INFO()?.Build("withDetail", "detail");
            service.INFO()?.Build("withDetailAndTrace", true, "detail");
            service.INFO()?.Build("withException", thrown);
            service.INFO()?.Build("withExceptionAndTrace", true, thrown);
            service.INFO()?.Build("withUnthrownException", new Exception("unthrown"));

            var m = memoryLogger.GetAllLogMessages();
            Assert.Equal(7, m.Length);
            Assert.Null(m[0].detailText);
            Assert.StartsWith("\n  LogStacktrace:", m[1].detailText);
            Assert.Contains(nameof(Build_Overloads_ComposeDetailText), m[1].detailText);
            Assert.DoesNotContain("FilteredLoggerExtension.Build(", m[1].detailText);
            Assert.Equal("\n  detail", m[2].detailText);
            Assert.StartsWith("\n  detail\n LogStacktrace:", m[3].detailText);
            Assert.StartsWith("\n  ExceptionMessage: inner \n ExceptionStackTrace:\n", m[4].detailText);
            Assert.DoesNotContain("LogStacktrace", m[4].detailText);
            Assert.Contains("LogStacktrace", m[5].detailText);
            Assert.Equal("\n  ExceptionMessage: unthrown \n ExceptionStackTrace: n/a", m[6].detailText);
        }

        [Fact]
        public void Build_AddsStackTraceForConfiguredLevels()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService();

            service.ERROR()?.Build("error");
            service.WARNING()?.Build("warning");

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Contains("LogStacktrace:", messages[0].detailText);
            Assert.Null(messages[1].detailText);
        }

        [Fact]
        public void Build_OnNullLogger_WarnsAboutWrongUsage()
        {
            using var testContext = TestHelper.PrepareTestContext();
            OptLogService.FilteredLogger logger = null;

            logger.Build("a");
            logger.Build("b", true);
            logger.Build("c", "detail");
            logger.Build("d", true, "detail");
            logger.Build("e", new Exception());
            logger.Build("f", true, new Exception());
            logger.Send(new LogMessage(Loglevel.ERROR, "g"));

            Assert.Equal(7, testContext.logWarnings.Count);
            Assert.All(testContext.logWarnings, w => Assert.Contains("OptLog is not used correctly", w.message));
        }

        [Fact]
        public void Build_OnNullLogger_IsSilentIfWrongUsageLoggingIsDisabled()
        {
            using var testContext = TestHelper.PrepareTestContext();
            OptLog.ApplySettings(new OptLogService.Settings() { logOnWrongUsage = false });
            OptLogService.FilteredLogger logger = null;

            logger.Build("a");
            logger.Build("b", true);
            logger.Build("c", "detail");
            logger.Build("d", true, "detail");
            logger.Build("e", new Exception());
            logger.Build("f", true, new Exception());
            logger.Send(new LogMessage(Loglevel.ERROR, "g"));

            Assert.Empty(testContext.logWarnings);
        }

        [Fact]
        public void OptLogFacade_DelegatesToServiceInstance()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            OptLog.ApplySettings(new OptLogService.Settings() { globalLogLevel = Loglevel.DEBUG, logLevelsToAddStackTrace = new() });
            Assert.Equal(Loglevel.DEBUG, OptLog.GlobalLoglevel);

            OptLog.IMPORTANT()?.Build("0");
            OptLog.CRITICAL()?.Build("1");
            OptLog.ERROR()?.Build("2");
            OptLog.WARNING()?.Build("3");
            OptLog.INFO()?.Build("4");
            OptLog.DEBUG()?.Build("5");
            Assert.Null(OptLog.TRACE());
            OptLog.WithLevel(Loglevel.INFO)?.Build("withLevel");

            OptLog.AddBlackListFilter(new OptLogService.LogFilterSettings() { contextMask = "Muted" });
            Assert.Null(OptLog.ERROR("Muted"));
            OptLog.AddWhiteListFilter(new OptLogService.LogFilterSettings() { contextMask = "Verbose" });
            OptLog.LogContext = "Verbose";
            Assert.Equal("Verbose", OptLog.LogContext);
            OptLog.TRACE()?.Build("6");
            OptLog.LogContext = null;

            var messages = memoryLogger.GetAllLogMessages();
            Assert.Equal(new[] { "0", "1", "2", "3", "4", "5", "withLevel", "6" }, Array.ConvertAll(messages, m => m.message));
            Assert.Equal(nameof(OptLogFacade_DelegatesToServiceInstance), messages[0].caller);
            Assert.Equal("Verbose", messages[7].logContext);
        }

        [Fact]
        public void FilteredLogger_Dispose_WithoutBuild_SendsNothing()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var memoryLogger = ConnectMemoryLogger();
            var service = new OptLogService();

            service.ERROR()?.Dispose();

            Assert.Empty(memoryLogger.GetAllLogMessages());
        }
    }
}

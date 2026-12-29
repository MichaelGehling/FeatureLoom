using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Logging
{
    [Collection(ConsoleRedirectionCollection.Name)]
    public class ConsoleLoggerTests
    {
        private static (string output, string error) CaptureConsole(Action action)
        {
            var originalOut = Console.Out;
            var originalError = Console.Error;
            var outWriter = new StringWriter();
            var errorWriter = new StringWriter();
            Console.SetOut(outWriter);
            Console.SetError(errorWriter);
            try
            {
                action();
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalError);
            }
            return (outWriter.ToString(), errorWriter.ToString());
        }

        [Fact]
        public void WritesMessagesUpToConfiguredLevel_ErrorsToErrorStream()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new ConsoleLogger();
            logger.config.loglevel = Loglevel.INFO;
            logger.config.format = "{1}:{2}";

            var (output, error) = CaptureConsole(() =>
            {
                logger.Post(new LogMessage(Loglevel.CRITICAL, "critical"));
                logger.Post(new LogMessage(Loglevel.ERROR, "error"));
                logger.Post(new LogMessage(Loglevel.WARNING, "warning"));
                logger.PostAsync(new LogMessage(Loglevel.INFO, "info")).Wait();
                var debug = new LogMessage(Loglevel.DEBUG, "debug");
                logger.Post(in debug);
            });

            Assert.Contains("CRITICAL:critical", error);
            Assert.Contains("ERROR:error", error);
            Assert.Contains("WARNING:warning", output);
            Assert.Contains("INFO:info", output);
            Assert.DoesNotContain("debug", output + error);
            Assert.DoesNotContain("warning", error);
        }

        [Fact]
        public void UseErrorStreamFalse_WritesErrorsToOutputStream()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new ConsoleLogger();
            logger.config.format = "{1}:{2}";
            logger.config.useErrorStream = false;

            var (output, error) = CaptureConsole(() =>
            {
                logger.Post(new LogMessage(Loglevel.CRITICAL, "critical"));
                logger.Post(new LogMessage(Loglevel.ERROR, "error"));
                logger.Post(new LogMessage(Loglevel.WARNING, "warning"));
            });

            Assert.Contains("CRITICAL:critical", output);
            Assert.Contains("ERROR:error", output);
            Assert.Contains("WARNING:warning", output);
            Assert.Equal("", error);
        }

        [Fact]
        public void DefaultConfig_WritesWarningsButNotInfo()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new ConsoleLogger();
            logger.config.loglevelColors = null;

            var (output, _) = CaptureConsole(() =>
            {
                logger.Post(new LogMessage(Loglevel.WARNING, "default warning"));
                logger.Post(new LogMessage(Loglevel.INFO, "default info"));
            });

            Assert.Contains("| WARNING |", output);
            Assert.Contains("default warning", output);
            Assert.DoesNotContain("default info", output);
        }

        [Fact]
        public void OtherMessageTypes_AreWrittenAsString_NullIsIgnored()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new ConsoleLogger();

            var (output, _) = CaptureConsole(() =>
            {
                logger.Post("plain text message");
                logger.Post<string>(null);
            });

            Assert.Equal("plain text message" + Environment.NewLine, output);
        }

        [Fact]
        public void OmitLoggingWithoutConsole_SuppressesOutputOnlyWithoutConsole()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new ConsoleLogger();
            logger.config.omitLoggingWithoutConsole = true;

            var (output, _) = CaptureConsole(() => logger.Post(new LogMessage(Loglevel.WARNING, "maybe omitted")));

            Assert.Equal(ConsoleHelper.CheckHasConsole(), output.Contains("maybe omitted"));
        }

        [Fact]
        public async Task Config_IsUpdatedFromStorage_AndReloadedWhenReplaced()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new ConsoleLogger();
            logger.config.format = "{1}:{2}";
            CaptureConsole(() => logger.Post(new LogMessage(Loglevel.WARNING, "subscribes")));

            var storedConfig = new ConsoleLogger.Config() { loglevel = Loglevel.DEBUG, format = "{1}:{2}" };
            Assert.True(storedConfig.TryWriteToStorage());
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (!logger.config.HasSubscriptionUpdate && DateTime.UtcNow < timeout) await Task.Delay(10);

            var (output, _) = CaptureConsole(() => logger.Post(new LogMessage(Loglevel.DEBUG, "after update")));
            Assert.Contains("DEBUG:after update", output);
            Assert.False(logger.config.HasSubscriptionUpdate);

            // A replaced config object is loaded from storage on its next message.
            logger.config = new ConsoleLogger.Config();
            (output, _) = CaptureConsole(() => logger.Post(new LogMessage(Loglevel.DEBUG, "after replace")));
            Assert.Contains("DEBUG:after replace", output);
        }
    }
}

using FeatureLoom.Helpers;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Logging
{
    public class InMemoryLoggerTests
    {
        [Fact]
        public async Task KeepsOnlyMostRecentLogMessages()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new InMemoryLogger(3);

            logger.Post(new LogMessage(Loglevel.INFO, "1"));
            var second = new LogMessage(Loglevel.INFO, "2");
            logger.Post(in second);
            await logger.PostAsync(new LogMessage(Loglevel.INFO, "3"));
            logger.Post(new LogMessage(Loglevel.INFO, "4"));

            Assert.Equal(new[] { "2", "3", "4" }, logger.GetAllLogMessages().Select(m => m.message).ToArray());
        }

        [Fact]
        public void IgnoresOtherMessageTypes()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var logger = new InMemoryLogger(3);

            logger.Post("not a log message");
            logger.Post(42);

            Assert.Empty(logger.GetAllLogMessages());
        }
    }
}

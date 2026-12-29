using FeatureLoom.Helpers;
using System.Text;
using Xunit;

namespace FeatureLoom.Logging
{
    public class LogMessageTests
    {
        [Fact]
        public void Print_UsesGivenFormatAndTimeStampFormat()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var msg = new LogMessage(Loglevel.INFO, "hello");

            Assert.Equal("INFO:hello", msg.Print("{1}:{2}"));
            Assert.Equal(msg.timeStamp.ToString("yyyy"), msg.Print("{0}", "yyyy"));
        }

        [Fact]
        public void Constructor_CapturesCallerInfoAndPrefixesDetails()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var msg = new LogMessage(Loglevel.WARNING, "text", "details", "ctx");

            Assert.Equal(Loglevel.WARNING, msg.level);
            Assert.Equal("text", msg.message);
            Assert.Equal("\n  details", msg.detailText);
            Assert.Equal("ctx", msg.logContext);
            Assert.Equal(nameof(Constructor_CapturesCallerInfoAndPrefixesDetails), msg.caller);
            Assert.EndsWith("LogMessageTests.cs", msg.sourceFile);
            Assert.True(msg.sourceLine > 0);
            Assert.Equal(System.Threading.Thread.CurrentThread.ManagedThreadId, msg.threadId);
            Assert.Equal("", new LogMessage(Loglevel.INFO, "x", "").detailText);
            Assert.Null(new LogMessage(Loglevel.INFO, "x").detailText);
        }

        [Fact]
        public void Print_WithoutArguments_UsesDefaultFormat()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var msg = new LogMessage(Loglevel.ERROR, "text", "details", null, "Caller", "File.cs", 7);
            string expected = string.Format(LogMessage.defaultFormat, msg.timeStamp.ToString(LogMessage.defaultTimeStampFormat), "ERROR", "text", msg.threadId, "unknown", "File.cs", 7, "Caller", "\n  details");

            Assert.Equal(expected, msg.Print());
            Assert.Equal(expected, msg.Print("", ""));
            Assert.Equal(expected, msg.ToString());
        }

        [Fact]
        public void PrintToStringBuilder_AppendsToGivenBuilder()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var sb = new StringBuilder("prefix ");
            var result = new LogMessage(Loglevel.DEBUG, "text", logContext: "ctx").PrintToStringBuilder(sb, "{1} {4} {2}");

            Assert.Same(sb, result);
            Assert.Equal("prefix DEBUG ctx text", sb.ToString());
        }
    }
}

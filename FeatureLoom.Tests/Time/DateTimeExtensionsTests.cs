using System;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Time
{
    public class DateTimeExtensionsTests
    {
        [Fact]
        public void ToUnixTimeInMillisecondsCountsFromEpoch()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var time = new DateTime(1970, 1, 1, 0, 0, 1, 500, DateTimeKind.Utc);

            Assert.Equal(1500, time.ToUnixTimeInMilliseconds());
            Assert.Equal(1.5, time.ToUnixTimeInSeconds());
        }

        [Fact]
        public void UnixTimeOfLocalTimeEqualsUnixTimeOfSameInstantInUtc()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var utc = new DateTime(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc);
            var local = utc.ToLocalTime();

            Assert.Equal(utc.ToUnixTimeInMilliseconds(), local.ToUnixTimeInMilliseconds());
            Assert.Equal(utc.ToUnixTimeInSeconds(), local.ToUnixTimeInSeconds());
            Assert.Equal(new DateTimeOffset(utc).ToUnixTimeMilliseconds(), local.ToUnixTimeInMilliseconds());
        }

        [Fact]
        public void UnspecifiedKindIsTreatedAsUtc()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var unspecified = new DateTime(2020, 6, 15, 12, 0, 0, DateTimeKind.Unspecified);
            var utc = DateTime.SpecifyKind(unspecified, DateTimeKind.Utc);

            Assert.Equal(utc.ToUnixTimeInMilliseconds(), unspecified.ToUnixTimeInMilliseconds());
        }

        [Fact]
        public void ClampZeroLimitsTimesBeforeEpoch()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var beforeEpoch = new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Utc);

            Assert.Equal(-1000, beforeEpoch.ToUnixTimeInMilliseconds());
            Assert.Equal(0, beforeEpoch.ToUnixTimeInMilliseconds(clampZero: true));
            Assert.Equal(-1.0, beforeEpoch.ToUnixTimeInSeconds());
            Assert.Equal(0.0, beforeEpoch.ToUnixTimeInSeconds(clampZero: true));
        }

        [Fact]
        public void TheEarlierOneAndTheLaterOneSelectCorrectly()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var early = new DateTime(2000, 1, 1);
            var late = new DateTime(2001, 1, 1);

            Assert.Equal(early, late.TheEarlierOne(early));
            Assert.Equal(late, early.TheLaterOne(late));
        }
    }
}

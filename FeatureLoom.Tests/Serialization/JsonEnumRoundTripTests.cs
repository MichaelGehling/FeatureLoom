using System;
using System.Collections.Generic;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Round trips of enum values that have no defined name (flag combinations, undefined values)
    /// and of enums with long, uint and ulong as underlying type.
    /// </summary>
    public class JsonEnumRoundTripTests
    {
        [Flags] public enum Flags { None = 0, A = 1, B = 2, C = 4 }
        public enum Plain { X = 1, Y = 2 }
        public enum Small : byte { One = 1 }
        public enum Wide : long { Big = 1L << 40, Negative = -5 }
        public enum UWide : uint { Max = uint.MaxValue }
        public enum ULWide : ulong { Max = ulong.MaxValue }

        public class Holder
        {
            public Flags flags;
            public Plain plain;
            public Flags? nullableFlags;
            public Wide wide;
            public ULWide? nullableUlong;
        }

        static T RoundTrip<T>(T value, bool enumAsString, out string json)
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { enumAsString = enumAsString });
            json = serializer.Serialize(value);
            Assert.True(new JsonDeserializer().TryDeserialize(json, out T copy), json);
            return copy;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FlagCombination_RoundTrips(bool enumAsString)
        {
            TestHelper.PrepareTestContext();
            Assert.Equal(Flags.A | Flags.C, RoundTrip(Flags.A | Flags.C, enumAsString, out _));
            Assert.Equal((Flags?)(Flags.B | Flags.C), RoundTrip((Flags?)(Flags.B | Flags.C), enumAsString, out _));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UndefinedValue_RoundTrips(bool enumAsString)
        {
            TestHelper.PrepareTestContext();
            Assert.Equal((Plain)42, RoundTrip((Plain)42, enumAsString, out _));
            Assert.Equal((Small)200, RoundTrip((Small)200, enumAsString, out _));
        }

        [Fact]
        public void NumberOutsideUnderlyingRange_Fails()
        {
            TestHelper.PrepareTestContext();
            Assert.False(new JsonDeserializer().TryDeserialize("300", out Small _));
            Assert.False(new JsonDeserializer().TryDeserialize("-1", out ULWide _));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WideUnderlyingTypes_RoundTrip(bool enumAsString)
        {
            TestHelper.PrepareTestContext();
            Assert.Equal(Wide.Big, RoundTrip(Wide.Big, enumAsString, out _));
            Assert.Equal(Wide.Negative, RoundTrip(Wide.Negative, enumAsString, out _));
            Assert.Equal(UWide.Max, RoundTrip(UWide.Max, enumAsString, out _));
            Assert.Equal(ULWide.Max, RoundTrip(ULWide.Max, enumAsString, out _));
            Assert.Equal((Wide)7, RoundTrip((Wide)7, enumAsString, out _));
        }

        [Fact]
        public void WideUnderlyingTypes_WriteNumbersOrNames()
        {
            TestHelper.PrepareTestContext();
            RoundTrip(ULWide.Max, false, out string json);
            Assert.Equal("18446744073709551615", json);
            RoundTrip(Wide.Negative, true, out json);
            Assert.Equal("\"Negative\"", json);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MembersWithoutDefinedNames_RoundTrip(bool enumAsString)
        {
            TestHelper.PrepareTestContext();
            var original = new Holder { flags = Flags.A | Flags.B, plain = (Plain)7, nullableFlags = Flags.B | Flags.C, wide = Wide.Big, nullableUlong = ULWide.Max };
            var copy = RoundTrip(original, enumAsString, out _);
            Assert.Equal(original.flags, copy.flags);
            Assert.Equal(original.plain, copy.plain);
            Assert.Equal(original.nullableFlags, copy.nullableFlags);
            Assert.Equal(original.wide, copy.wide);
            Assert.Equal(original.nullableUlong, copy.nullableUlong);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WideEnumDictionaryKeys_RoundTrip(bool enumAsString)
        {
            TestHelper.PrepareTestContext();
            var original = new Dictionary<ULWide, int> { [ULWide.Max] = 1, [(ULWide)3] = 2 };
            var copy = RoundTrip(original, enumAsString, out _);
            Assert.Equal(1, copy[ULWide.Max]);
            Assert.Equal(2, copy[(ULWide)3]);

            var flagKeys = new Dictionary<Flags, int> { [Flags.A | Flags.C] = 5 };
            Assert.Equal(5, RoundTrip(flagKeys, enumAsString, out _)[Flags.A | Flags.C]);
        }

        [Flags] public enum WideFlags : ulong { None = 0, Low = 1, High = 1UL << 63 }

        [Fact]
        public void WideFlagCombination_IsWrittenAsNameList()
        {
            TestHelper.PrepareTestContext();
            Assert.Equal(WideFlags.Low | WideFlags.High, RoundTrip(WideFlags.Low | WideFlags.High, true, out string json));
            Assert.Equal("\"Low, High\"", json);
        }

        [Theory]
        [InlineData("\"C,A\"")]
        [InlineData("\" A ,C \"")]
        [InlineData("\"a, c\"")]
        [InlineData("\"\\u0041, C\"")]
        [InlineData("\"5\"")]
        public void FlagNameList_IsReadInAnySpellingEnumParseAccepts(string json)
        {
            TestHelper.PrepareTestContext();
            Assert.True(new JsonDeserializer().TryDeserialize(json, out Flags value), json);
            Assert.Equal(Flags.A | Flags.C, value);
        }

        [Fact]
        public void InvalidFlagNameList_Fails()
        {
            TestHelper.PrepareTestContext();
            Assert.False(new JsonDeserializer().TryDeserialize("\"A, X\"", out Flags _));
        }
    }
}

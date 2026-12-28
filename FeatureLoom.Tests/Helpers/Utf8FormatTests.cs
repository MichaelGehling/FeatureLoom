using System;
using System.Globalization;
using System.Text;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Tests.Helpers;

public class Utf8FormatTests
{
    private static string Text(byte[] buffer, int offset, int count) => Encoding.ASCII.GetString(buffer, offset, count);

    [Theory]
    [InlineData(0ul)]
    [InlineData(9ul)]
    [InlineData(10ul)]
    [InlineData(99ul)]
    [InlineData(100ul)]
    [InlineData(4294967296ul)]
    [InlineData(ulong.MaxValue - 1)]
    [InlineData(ulong.MaxValue)]
    public void Decimal_RoundTrips(ulong value)
    {
        string expected = value.ToString(CultureInfo.InvariantCulture);
        var buffer = new byte[Utf8Format.MaxDecimalSize + 2];
        Assert.Equal(expected.Length, Utf8Format.GetDecimalSize(value));
        Assert.Equal(expected.Length, Utf8Format.WriteDecimal(buffer, 1, value));
        Assert.Equal(expected, Text(buffer, 1, expected.Length));
        Assert.Equal(0, buffer[0]);
        Assert.Equal(0, buffer[expected.Length + 1]);
        Assert.Equal(expected.Length, Utf8Format.TryReadDecimal(buffer, 1, buffer.Length - 1, out ulong read));
        Assert.Equal(value, read);
    }

    [Theory]
    [InlineData("", 0, 0ul)]
    [InlineData("x1", 0, 0ul)]
    [InlineData("-1", 0, 0ul)]
    [InlineData("12 3", 2, 12ul)]
    [InlineData("007", 3, 7ul)]
    [InlineData("18446744073709551615", 20, ulong.MaxValue)]
    [InlineData("18446744073709551616", -1, 0ul)]
    [InlineData("99999999999999999999", -1, 0ul)]
    [InlineData("184467440737095516150", -1, 0ul)]
    public void TryReadDecimal_StopsAtOtherCharacters(string text, int expectedDigits, ulong expectedValue)
    {
        var buffer = Encoding.ASCII.GetBytes(text);
        Assert.Equal(expectedDigits, Utf8Format.TryReadDecimal(buffer, 0, buffer.Length, out ulong value));
        Assert.Equal(expectedValue, value);
    }

    [Fact]
    public void TryReadDecimal_ReadsAtMostCountBytes()
    {
        Assert.Equal(2, Utf8Format.TryReadDecimal(Encoding.ASCII.GetBytes("12345"), 1, 2, out ulong value));
        Assert.Equal(23ul, value);
    }

    [Theory]
    [InlineData(0u, "00000000")]
    [InlineData(0x1A2B3C4Du, "1a2b3c4d")]
    [InlineData(uint.MaxValue, "ffffffff")]
    public void Hex32_RoundTrips(uint value, string expected)
    {
        var buffer = new byte[10];
        Utf8Format.WriteHex32(buffer, 1, value);
        Assert.Equal(expected, Text(buffer, 1, 8));
        Assert.True(Utf8Format.TryReadHex32(buffer, 1, out uint read));
        Assert.Equal(value, read);
        Assert.True(Utf8Format.TryReadHex32(Encoding.ASCII.GetBytes(expected.ToUpperInvariant()), 0, out read));
        Assert.Equal(value, read);
    }

    [Theory]
    [InlineData("1234567g")]
    [InlineData("        ")]
    [InlineData("1234567/")]
    [InlineData("1234567:")]
    [InlineData("1234567@")]
    [InlineData("1234567`")]
    public void TryReadHex32_RejectsOtherCharacters(string text) => Assert.False(Utf8Format.TryReadHex32(Encoding.ASCII.GetBytes(text), 0, out _));

    [Fact]
    public void UtcTimestamp_RoundTrips()
    {
        var random = new Random(1);
        var buffer = new byte[Utf8Format.UtcTimestampSize + 2];
        for (int i = 0; i < 1000; i++)
        {
            long ticks = i == 0 ? 0 : i == 1 ? DateTime.MaxValue.Ticks : (long)(random.NextDouble() * DateTime.MaxValue.Ticks);
            var time = new DateTime(ticks, DateTimeKind.Utc);
            Utf8Format.WriteUtcTimestamp(buffer, 1, time);
            Assert.Equal(time.ToString("O", CultureInfo.InvariantCulture), Text(buffer, 1, Utf8Format.UtcTimestampSize));
            Assert.True(Utf8Format.TryReadUtcTimestamp(buffer, 1, out var read));
            Assert.Equal(time, read);
            Assert.Equal(DateTimeKind.Utc, read.Kind);
        }
    }

    [Theory]
    [InlineData("2024-02-29T23:59:59.9999999Z", true)]
    [InlineData("2023-02-29T00:00:00.0000000Z", false)]
    [InlineData("0000-01-01T00:00:00.0000000Z", false)]
    [InlineData("2024-00-01T00:00:00.0000000Z", false)]
    [InlineData("2024-13-01T00:00:00.0000000Z", false)]
    [InlineData("2024-01-00T00:00:00.0000000Z", false)]
    [InlineData("2024-01-01T24:00:00.0000000Z", false)]
    [InlineData("2024-01-01T00:60:00.0000000Z", false)]
    [InlineData("2024-01-01T00:00:60.0000000Z", false)]
    [InlineData("2024-01-01 00:00:00.0000000Z", false)]
    [InlineData("2024-01-01T00:00:00.0000000 ", false)]
    [InlineData("2024-01-01T00:00:00.000000xZ", false)]
    [InlineData("                            ", false)]
    public void TryReadUtcTimestamp_ChecksFormatAndRanges(string text, bool valid) =>
        Assert.Equal(valid, Utf8Format.TryReadUtcTimestamp(Encoding.ASCII.GetBytes(text), 0, out _));

    [Fact]
    public void RangesAreChecked()
    {
        var buffer = new byte[4];
        Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Format.WriteDecimal(buffer, 2, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Format.TryReadDecimal(buffer, 2, 3, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Format.WriteHex32(buffer, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Format.TryReadHex32(buffer, 0, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Format.WriteUtcTimestamp(buffer, 0, DateTime.UtcNow));
        Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Format.TryReadUtcTimestamp(buffer, 0, out _));
        Assert.Throws<ArgumentNullException>(() => Utf8Format.WriteDecimal(null, 0, 1));
    }
}

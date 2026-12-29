using System;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Helpers;

public class RandomGeneratorTests
{
    [Fact]
    public void Bool_ReturnsTrueAndFalse()
    {
        bool foundTrue = false, foundFalse = false;
        for (int i = 0; i < 1000; i++)
        {
            bool value = RandomGenerator.Bool();
            if (value) foundTrue = true;
            else foundFalse = true;
            if (foundTrue && foundFalse) break;
        }
        Assert.True(foundTrue && foundFalse);
    }

    [Fact]
    public void Int32_Range_WithinBounds()
    {
        int min = -100, max = 100;
        for (int i = 0; i < 1000; i++)
        {
            int value = RandomGenerator.Int32(min, max);
            Assert.InRange(value, min, max);
        }
    }

    [Fact]
    public void Int32_Crypto_ProducesValue()
    {
        int value = RandomGenerator.Int32(crypto: true);
        // No exception and a value is produced
        Assert.IsType<int>(value);
    }

    [Fact]
    public void Int16_Range_WithinBounds()
    {
        short min = -1000, max = 1000;
        for (int i = 0; i < 1000; i++)
        {
            short value = RandomGenerator.Int16(min, max);
            Assert.InRange(value, min, max);
        }
    }

    [Fact]
    public void Int64_Range_WithinBounds()
    {
        long min = -100000, max = 100000;
        for (int i = 0; i < 1000; i++)
        {
            long value = RandomGenerator.Int64(min, max);
            Assert.InRange(value, min, max);
        }
    }

    [Fact]
    public void Int64_Crypto_ProducesValue()
    {
        long value = RandomGenerator.Int64(crypto: true);
        Assert.IsType<long>(value);
    }

    [Fact]
    public void Double_Range_WithinBounds()
    {
        double min = -10.5, max = 20.5;
        for (int i = 0; i < 1000; i++)
        {
            double value = RandomGenerator.Double(min, max);
            Assert.InRange(value, min, max);
        }
    }

    [Fact]
    public void Float_Range_WithinBounds()
    {
        float min = -5.5f, max = 5.5f;
        for (int i = 0; i < 1000; i++)
        {
            float value = RandomGenerator.Float(min, max);
            Assert.InRange(value, min, max);
        }
    }

    [Fact]
    public void GUID_Crypto_And_NonCrypto_AreDifferent()
    {
        var guid1 = RandomGenerator.GUID();
        var guid2 = RandomGenerator.GUID(crypto: true);
        Assert.NotEqual(guid1, guid2);
    }

    [Fact]
    public void Bytes_LengthAndContent()
    {
        var bytes = RandomGenerator.Bytes(32);
        Assert.Equal(32, bytes.Length);
        Assert.Contains(bytes, b => b != 0); // Most likely not all zero
    }

    [Fact]
    public void String_LengthAndCharset()
    {
        string allowed = "ABC";
        string s = RandomGenerator.String(50, allowedChars: allowed);
        Assert.Equal(50, s.Length);
        foreach (char c in s)
        {
            Assert.Contains(c, allowed);
        }
    }

    [Fact]
    public void Bytes_WithSegment_OnlyFillsTheSegment()
    {
        // Before the fix, the non-crypto path overwrote the whole array for a partial segment.
        for (int i = 0; i < 10; i++)
        {
            var bytes = new byte[64];
            RandomGenerator.Bytes(bytes, 16, 32);

            for (int j = 0; j < 16; j++) Assert.Equal(0, bytes[j]);
            for (int j = 48; j < 64; j++) Assert.Equal(0, bytes[j]);
        }
    }

    [Fact]
    public void Bytes_WithSegment_FillsTheSegment()
    {
        var bytes = new byte[64];
        RandomGenerator.Bytes(bytes, 16, 32);
        bool anyNonZero = false;
        for (int j = 16; j < 48; j++) anyNonZero |= bytes[j] != 0;
        Assert.True(anyNonZero);
    }

    [Fact]
    public void Double_Crypto_IsInUnitInterval()
    {
        // Before the fix, the random bits were reinterpreted as a double (negative values, NaN, infinity, huge values).
        for (int i = 0; i < 1000; i++)
        {
            double value = RandomGenerator.Double(crypto: true);
            Assert.True(value >= 0.0 && value < 1.0, $"{value} is not in [0, 1)");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void String_WithMoreThan256AllowedChars_UsesWholeSet(bool crypto)
    {
        // Before the fix, sets longer than 256 characters made the bias limit 0, so no byte was accepted and the loop never ended.
        var allowedBuilder = new System.Text.StringBuilder();
        for (int i = 0; i < 300; i++) allowedBuilder.Append((char)(0x100 + i));
        string allowed = allowedBuilder.ToString();

        var task = System.Threading.Tasks.Task.Run(() => RandomGenerator.String(3000, crypto, allowed));
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "String generation did not finish");
        string s = task.Result;

        Assert.Equal(3000, s.Length);
        Assert.All(s, c => Assert.Contains(c, allowed));
        // Characters beyond index 255 must be reachable as well.
        Assert.Contains(s, c => c >= (char)(0x100 + 256));
    }

    [Fact]
    public void String_WithEmptyAllowedChars_Throws()
    {
        Assert.Throws<ArgumentException>(() => RandomGenerator.String(5, allowedChars: ""));
    }

    [Fact]
    public void String_WithSingleAllowedChar_RepeatsIt()
    {
        Assert.Equal("xxxx", RandomGenerator.String(4, crypto: true, allowedChars: "x"));
        Assert.Equal(string.Empty, RandomGenerator.String(0));
    }

    [Fact]
    public void Int64_FullRange_DoesNotThrow()
    {
        // Before the fix, the netstandard2.0 (net48) path computed a range of 0 and threw DivideByZeroException.
        for (int i = 0; i < 100; i++) RandomGenerator.Int64(long.MinValue, long.MaxValue);
        Assert.Equal(5, RandomGenerator.Int64(5, 5));
    }

    [Fact]
    public void Int64_MinGreaterThanMax_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RandomGenerator.Int64(10, 5));
    }

    [Fact]
    public void Reset_WithSameSeed_RepeatsSequence()
    {
        RandomGenerator.Reset(1234);
        int a1 = RandomGenerator.Int32(0, 1000000);
        long b1 = RandomGenerator.Int64();
        short c1 = RandomGenerator.Int16();
        RandomGenerator.Reset(1234);
        Assert.Equal(a1, RandomGenerator.Int32(0, 1000000));
        Assert.Equal(b1, RandomGenerator.Int64());
        Assert.Equal(c1, RandomGenerator.Int16());
    }

    [Fact]
    public void Float_IsInUnitInterval()
    {
        for (int i = 0; i < 100; i++)
        {
            float value = RandomGenerator.Float();
            Assert.True(value >= 0f && value <= 1f);
        }
    }

    [Fact]
    public void Bytes_Crypto_FillsArrayAndSegment()
    {
        Assert.Equal(16, RandomGenerator.Bytes(16, crypto: true).Length);

        var bytes = new byte[64];
        RandomGenerator.Bytes(bytes, 16, 32, crypto: true);
        for (int j = 0; j < 16; j++) Assert.Equal(0, bytes[j]);
        for (int j = 48; j < 64; j++) Assert.Equal(0, bytes[j]);

        // Whole-array path (separate branch on netstandard2.0).
        var whole = new byte[32];
        RandomGenerator.Bytes(whole, 0, whole.Length);
        Assert.Contains(whole, b => b != 0);
    }
}
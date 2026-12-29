using System;
using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Extensions;

public class WildcardMatchExtensionTests
{
    [Theory]
    // Exact match / empties
    [InlineData("", "", true)]
    [InlineData("", "a", false)]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "ab", false)]
    // Single '?'
    [InlineData("a", "?", true)]
    [InlineData("ab", "?", false)]
    [InlineData("ab", "??", true)]
    [InlineData("abc", "??", false)]
    // Single '*'
    [InlineData("", "*", true)]
    [InlineData("abc", "*", true)]
    [InlineData("abc", "a*", true)]
    [InlineData("abc", "*c", true)]
    [InlineData("abc", "a*c", true)]
    [InlineData("abcd", "a*d", true)]
    [InlineData("abcd", "a*e", false)]
    [InlineData("aba", "*a", true)]
    [InlineData("aba1", "*a?", true)]
    // Multiple '*' compress
    [InlineData("abc", "a**c", true)]
    // Mixed patterns
    [InlineData("abc", "a*b*c", true)]
    [InlineData("axxxbc", "a*b*c", true)]
    [InlineData("ac", "a*b*c", false)]
    [InlineData("aa", "*a", true)]
    // Filename-like
    [InlineData("foo.txt", "*.txt", true)]
    [InlineData("foo.txt", "*.log", false)]
    // Suffix '?' with '*'
    [InlineData("ab", "*?", true)]
    [InlineData("a", "*??", false)]
    [InlineData("abc", "*??", true)]
    public void MatchesWildcard_basic_and_edges(string text, string pattern, bool expected)
    {
        Assert.Equal(expected, text.MatchesWildcardPattern(pattern));
    }

    [Theory]
    [InlineData("ababa", "*??ba", true)]
    [InlineData("baba", "*??ba", true)]
    [InlineData("xxba", "*??ba", true)]
    public void MatchesWildcard_star_with_min_random_charcount(string text, string pattern, bool expected)
    {
        Assert.Equal(expected, text.MatchesWildcardPattern(pattern));
    }

    [Fact]
    public void MatchesWildcard_handles_nulls_gracefully()
    {
        string s = null;
        Assert.False(s.MatchesWildcardPattern(null));
        Assert.False(s.MatchesWildcardPattern("*"));
        Assert.False("".MatchesWildcardPattern(null));
    }

    [Theory]
    [InlineData("FILE", "file", true)]
    [InlineData("file", "F*E", true)]
    [InlineData("FiLeNaMe.TxT", "*.tXt", true)]
    [InlineData("FILE", "file", false)] // same inputs, but ignoreCase = false => should be false
    public void MatchesWildcard_ignore_case_overload(string text, string pattern, bool expected)
    {
        if (expected) Assert.True(text.MatchesWildcardPattern(pattern, ignoreCase: true));            
        else Assert.False(text.MatchesWildcardPattern(pattern, ignoreCase: false));            
    }

    [Fact]
    public void MatchesWildcard_TextSegment_with_partial_string()
    {
        TextSegment pattern = new TextSegment("x*y", 1);
        TextSegment text = new TextSegment("123yz", 0, 4);
        Assert.True(text.MatchesWildcardPattern(pattern));
    }

    [Theory]
    [InlineData("aaaa", "*aa*a", true)]   // overlapping multi-char literal
    [InlineData("ababa", "*aba", true)]   // overlapping suffix literal
    [InlineData("ababa", "*bab", false)]   // middle overlap, wrong ending
    [InlineData("ababa", "*bab?", true)]   // middle overlap
    [InlineData("ababa", "*aba?", false)] // needs one more char
    public void MatchesWildcard_overlapping_cases(string text, string pattern, bool expected)
    {
        Assert.Equal(expected, text.MatchesWildcardPattern(pattern));
    }

    // ----- Regression tests -----

    [Fact]
    public void MatchesWildcard_TextSegment_does_not_read_beyond_segment_end()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Multi-char literal after '*' must keep the remaining text inside the segment.
        Assert.True(new TextSegment("abcXYZ", 0, 3).MatchesWildcardPattern("*bc"));
        Assert.False(new TextSegment("abXd", 0, 2).MatchesWildcardPattern("*ab?d"));
        Assert.True(new TextSegment("--abcd--", 2, 4).MatchesWildcardPattern("*bc?"));
    }

    [Theory]
    [InlineData(StringComparison.InvariantCultureIgnoreCase)]
    [InlineData(StringComparison.CurrentCultureIgnoreCase)]
    public void MatchesWildcard_single_char_literal_after_star_respects_culture_ignore_case(StringComparison comparison)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(new TextSegment("FILE").MatchesWildcardPattern("*e", comparison));
        Assert.True(new TextSegment("FILE").MatchesWildcardPattern("*le", comparison));
    }

    [Fact]
    public void MatchesWildcard_many_stars_do_not_backtrack_exponentially()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string text = new string('a', 200);
        string pattern = "*a*a*a*a*a*a*a*a*a*a*b";
        // Without pruning, the backtracking would effectively never finish.
        var task = System.Threading.Tasks.Task.Run(() => text.MatchesWildcardPattern(pattern));
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "Matching did not finish in time.");
        Assert.False(task.Result);
    }

    // ----- Coverage tests -----

    [Theory]
    [InlineData("abc", "abc", StringComparison.Ordinal, true)]
    [InlineData("ABC", "abc", StringComparison.Ordinal, false)]
    [InlineData("ABC", "a?c", StringComparison.OrdinalIgnoreCase, true)]
    [InlineData("ABC", "*c", StringComparison.OrdinalIgnoreCase, true)]
    [InlineData("ABC", "*bc", StringComparison.OrdinalIgnoreCase, true)]
    [InlineData("ABC", "*bc", StringComparison.InvariantCulture, false)]
    [InlineData("ABC", "*BC", StringComparison.InvariantCulture, true)]
    [InlineData("xABCx", "*b*", StringComparison.CurrentCultureIgnoreCase, true)]
    [InlineData("", "", StringComparison.Ordinal, true)]
    [InlineData("a", "", StringComparison.Ordinal, false)]
    [InlineData("", "*", StringComparison.Ordinal, true)]
    [InlineData("", "?", StringComparison.Ordinal, false)]
    public void MatchesWildcard_TextSegment_with_comparison(string text, string pattern, StringComparison comparison, bool expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, new TextSegment(text).MatchesWildcardPattern(new TextSegment(pattern), comparison));
    }

    [Fact]
    public void MatchesWildcard_TextSegment_overloads_are_ordinal_and_reject_invalid_segments()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(new TextSegment("abc").MatchesWildcardPattern(new TextSegment("a*")));
        Assert.False(new TextSegment("ABC").MatchesWildcardPattern(new TextSegment("a*")));
        Assert.False(default(TextSegment).MatchesWildcardPattern(new TextSegment("*")));
        Assert.False(new TextSegment("abc").MatchesWildcardPattern(default(TextSegment)));
        Assert.False(default(TextSegment).MatchesWildcardPattern(default(TextSegment), StringComparison.Ordinal));
    }

    [Fact]
    public void MatchesWildcard_ignore_case_overload_handles_nulls()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.False(((string)null).MatchesWildcardPattern("*", true));
        Assert.False("abc".MatchesWildcardPattern(null, true));
        Assert.True("abc".MatchesWildcardPattern("*", false));
    }

    [Fact]
    public void MatchesWildcard_agrees_with_reference_implementation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var random = new Random(12345);
        const string textChars = "abAB";
        const string patternChars = "abAB*?";
        for (int i = 0; i < 20_000; i++)
        {
            string text = RandomString(random, textChars, random.Next(0, 9));
            string pattern = RandomString(random, patternChars, random.Next(0, 7));
            bool ignoreCase = random.Next(2) == 0;

            bool expected = ReferenceMatch(text, pattern, ignoreCase);
            Assert.True(expected == text.MatchesWildcardPattern(pattern, ignoreCase), $"text='{text}', pattern='{pattern}', ignoreCase={ignoreCase}");

            // The same check on slices of larger strings ensures that the segment bounds are respected.
            var textSegment = new TextSegment("ab" + text + "ba", 2, text.Length);
            var patternSegment = new TextSegment("?*" + pattern + "a", 2, pattern.Length);
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Assert.True(expected == textSegment.MatchesWildcardPattern(patternSegment, comparison), $"segment: text='{text}', pattern='{pattern}', ignoreCase={ignoreCase}");
        }
    }

    private static string RandomString(Random random, string chars, int length)
    {
        var buffer = new char[length];
        for (int i = 0; i < length; i++) buffer[i] = chars[random.Next(chars.Length)];
        return new string(buffer);
    }

    // Straightforward dynamic programming matcher: match[i, j] = text[i..] matches pattern[j..].
    private static bool ReferenceMatch(string text, string pattern, bool ignoreCase)
    {
        var match = new bool[text.Length + 1, pattern.Length + 1];
        match[text.Length, pattern.Length] = true;
        for (int j = pattern.Length - 1; j >= 0; j--)
        {
            for (int i = text.Length; i >= 0; i--)
            {
                char p = pattern[j];
                if (p == '*') match[i, j] = match[i, j + 1] || (i < text.Length && match[i + 1, j]);
                else if (i == text.Length) match[i, j] = false;
                else if (p == '?') match[i, j] = match[i + 1, j + 1];
                else
                {
                    char t = text[i];
                    bool equal = ignoreCase ? char.ToUpperInvariant(t) == char.ToUpperInvariant(p) : t == p;
                    match[i, j] = equal && match[i + 1, j + 1];
                }
            }
        }
        return match[0, 0];
    }
}
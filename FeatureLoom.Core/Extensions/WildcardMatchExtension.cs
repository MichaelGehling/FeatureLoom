using System.Collections.Generic;
using System;
using System.Runtime.CompilerServices;
using FeatureLoom.Collections;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Wildcard pattern matching for strings and <see cref="TextSegment"/> without allocations.
    /// Supported wildcards:
    /// - '?' matches exactly one character
    /// - '*' matches zero or more characters
    /// Notes:
    /// - No escaping; '*' and '?' are always treated as wildcards.
    /// - The whole text must match the whole pattern (no implicit leading or trailing '*').
    /// - Case-sensitivity is controlled via <see cref="StringComparison"/>; <see cref="StringComparison.Ordinal"/> and
    ///   <see cref="StringComparison.OrdinalIgnoreCase"/> are recommended and fastest. Culture-sensitive comparisons are
    ///   applied per literal part with the literal's length, so they cannot match ignorable characters or expansions.
    /// - Uses <see cref="TextSegment"/>/segment views to avoid substring allocations.
    /// - Backtracking is pruned, so the runtime is polynomial (at most O(text length * pattern length) literal
    ///   comparisons) also for patterns with many '*'.
    /// </summary>
    public static class WildcardMatchExtension
    {
        /// <summary>
        /// Matches a text segment against a wildcard pattern segment using the provided comparison.
        /// </summary>
        /// <param name="text">The text to test.</param>
        /// <param name="pattern">The pattern containing literals and '*'/'?'.</param>
        /// <param name="comparison">String comparison used for literal parts (Ordinal or OrdinalIgnoreCase recommended).</param>
        /// <returns>
        /// True if the whole text matches the whole pattern; otherwise false. Returns false if <paramref name="text"/> or
        /// <paramref name="pattern"/> is invalid (default). An empty pattern only matches an empty text.
        /// </returns>
        /// <remarks>
        /// Fast-paths:
        /// - If pattern is exactly "*", returns true.
        /// Algorithm outline:
        /// - Iteratively consume literal prefixes (until next wildcard).
        /// - Handle '?' by consuming one char.
        /// - Handle '*' by collapsing consecutive wildcards and consuming mandatory '?' after it.
        ///   If there is no next literal, '*' consumes the rest and returns true.
        ///   Otherwise, backtrack by trying each occurrence of the next literal (single-char and multi-char paths).
        ///   If the remainder fails after reaching a further '*', no later occurrence can succeed either, so the
        ///   backtracking stops there.
        /// </remarks>
        public static bool MatchesWildcardPattern(this TextSegment text, TextSegment pattern, StringComparison comparison)
        {
            if (!text.IsValid) return false;
            if (!pattern.IsValid) return false;
            if (pattern.Equals("*")) return true;

            var remainingText = new VariableTextSection(text);
            var remainingPattern = new VariableTextSection(pattern);         

            return MatchCore(remainingText, remainingPattern, comparison) == MatchResult.Match;
        }

        private enum MatchResult : byte
        {
            Match,
            // Failed before reaching a further '*': an enclosing '*' may still succeed by consuming more characters.
            NoMatch,
            // Failed after reaching a '*'. Any enclosing '*' consuming more characters would reach that '*' at a later
            // text position (the pattern between two '*' has a fixed length), where it fails as well. So the enclosing
            // backtracking can stop, which avoids exponential runtime for patterns with many '*'.
            NoMatchAfterStar
        }

        /// <summary>
        /// Core matching loop. Consumes literal prefixes, then resolves wildcards.
        /// For '*', collapses adjacent wildcards, consumes following '?' greedily (by advancing text),
        /// then either:
        /// - returns true if '*' is trailing, or
        /// - tries each candidate position where the next literal occurs (char-optimized and multi-char paths).
        /// </summary>
        private static MatchResult MatchCore(VariableTextSection remainingText, VariableTextSection remainingPattern, StringComparison comparison)
        {
            while (remainingPattern.length > 0)
            {
                // Consume and verify literal prefix (until next '?' or '*')
                VariableTextSection sectionWithoutWildcard = remainingPattern.SectionUntilNextWildcard();
                if (sectionWithoutWildcard.length > 0)
                {
                    if (!remainingText.StartsWith(sectionWithoutWildcard, comparison)) return MatchResult.NoMatch;
                    remainingPattern.SkipChars(sectionWithoutWildcard.length);
                    remainingText.SkipChars(sectionWithoutWildcard.length);
                }

                // Pattern exhausted => must have consumed whole text
                if (remainingPattern.length == 0) return remainingText.length == 0 ? MatchResult.Match : MatchResult.NoMatch;

                // Resolve next wildcard
                char wildCard = remainingPattern[0];
                remainingPattern.SkipChars(1);
                if (wildCard == '?')
                {
                    // '?' consumes exactly one char
                    if (remainingText.length == 0) return MatchResult.NoMatch;
                    remainingText.SkipChars(1);
                }
                else if (wildCard == '*')
                {
                    // Collapse subsequent wildcards and consume mandatory '?' directly on the text
                    sectionWithoutWildcard = remainingPattern.SectionUntilNextWildcard();
                    while (sectionWithoutWildcard.length == 0 && remainingPattern.length > 0)
                    {
                        wildCard = remainingPattern[0];
                        remainingPattern.SkipChars(1);
                        if (wildCard == '?')
                        {
                            if (remainingText.length == 0) return MatchResult.NoMatchAfterStar;
                            remainingText.SkipChars(1);
                        }
                        sectionWithoutWildcard = remainingPattern.SectionUntilNextWildcard();
                    }

                    // No more literal after '*' => '*' matches the rest (we already consumed required '?' above)
                    if (sectionWithoutWildcard.length == 0) return MatchResult.Match; 

                    // The char search only implements ordinal semantics; other comparisons use the general path.
                    if (sectionWithoutWildcard.length == 1 && 
                        (comparison == StringComparison.Ordinal || comparison == StringComparison.OrdinalIgnoreCase))
                    {
                        // Single-char next literal: use char search and slide by pos+1 for overlaps
                        char needle = sectionWithoutWildcard[0];
                        // Advance pattern by that 1-char literal once; reuse the remainingPattern for all attempts
                        remainingPattern.SkipChars(1);
                        while (remainingText.TryFindIndex(needle, comparison, out var pos))
                        {
                            // Consume up to and including the matched char, then recurse for the remainder
                            remainingText.SkipChars(pos + 1);
                            var result = MatchCore(remainingText, remainingPattern, comparison);
                            if (result != MatchResult.NoMatch) return result;
                            // If recursion failed before reaching a further '*', loop continues searching from the new position
                        }
                    }
                    else
                    {
                        // Multi-char next literal: find each occurrence, consume literal, recurse; then slide by index+1 for overlaps
                        remainingPattern.SkipChars(sectionWithoutWildcard.length);
                        while (remainingText.TryFindIndex(sectionWithoutWildcard, comparison, out int index))
                        {
                            var nextText = remainingText.SubSection(index + sectionWithoutWildcard.length);
                            var result = MatchCore(nextText, remainingPattern, comparison);
                            if (result != MatchResult.NoMatch) return result;
                            // Slide start by one to allow overlapping matches, then continue search
                            remainingText.SkipChars(index + 1);
                        }
                    }

                    // Exhausted candidates after '*' without success
                    return MatchResult.NoMatchAfterStar;
                }
            }
            // Pattern done: text must be fully consumed
            return remainingText.length == 0 ? MatchResult.Match : MatchResult.NoMatch;
        }

        /// <summary>
        /// Lightweight, non-allocating view into a substring of a string, with helper operations
        /// tailored for wildcard matching. All indices are relative to the view.
        /// </summary>
        private struct VariableTextSection
        {
            public static readonly VariableTextSection Empty = new VariableTextSection("");

            string text;
            int startIndex;
            public int length;

            /// <summary>
            /// Advances the view by <paramref name="numChars"/> characters.
            /// If over-advanced, the view becomes empty.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void SkipChars(int numChars)
            {
                startIndex += numChars;
                length -= numChars;
                if (length < 0)
                {
                    text = "";
                    startIndex = 0;
                    length = 0;
                }
            }

            public VariableTextSection(TextSegment text) : this()
            {
                this.text = text.UnderlyingString;
                this.startIndex = text.Offset;
                this.length = text.Count;
            }

            private VariableTextSection(string text, int startIndex, int length) : this()
            {
                if (length < 0 || startIndex + length > text.Length)
                {
                    this.text = "";
                    return;
                }

                this.text = text;
                this.startIndex = startIndex;
                this.length = length;
            }

            public override string ToString() => length == 0 ? "" : text.Substring(startIndex, length);

            public char this[int index] => text[startIndex + index];

            // Must stay within this view: the underlying string may continue beyond it (TextSegment input).
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public VariableTextSection SubSection(int startIndex) => new VariableTextSection(text, this.startIndex + startIndex, this.length - startIndex);
            
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public VariableTextSection SubSection(int startIndex, int length) => new VariableTextSection(text, this.startIndex + startIndex, length);

            /// <summary>
            /// Checks whether this view starts with another view, using the given comparison.
            /// Bound-checked: returns false if other is longer than this.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool StartsWith(VariableTextSection other, StringComparison comparison)
            {
                if (other.length > this.length) return false;
                return string.Compare(this.text, this.startIndex, other.text, other.startIndex, other.length, comparison) == 0;
            }

            /// <summary>
            /// Finds the first occurrence of another view inside this view (relative index).
            /// Uses the given comparison; intended for Ordinal/OrdinalIgnoreCase.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryFindIndex(VariableTextSection other, StringComparison comparison, out int index)
            {
                int lastStart = this.length - other.length;
                for (index = 0; index <= lastStart; index++)
                {
                    if (string.Compare(this.text, this.startIndex + index, other.text, other.startIndex, other.length, comparison) == 0)
                        return true;
                }
                index = -1;
                return false;
            }

            /// <summary>
            /// Finds the first occurrence of a character inside this view (relative index).
            /// Uses Ordinal or OrdinalIgnoreCase semantics.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryFindIndex(char target, StringComparison comparison, out int index)
            {
                // Only Ordinal/OrdinalIgnoreCase are passed in current code
                bool ignoreCase = comparison == StringComparison.OrdinalIgnoreCase;
                if (ignoreCase)
                {
                    target = char.ToUpperInvariant(target);
                    for (index = 0; index < this.length; index++)
                    {
                        if (char.ToUpperInvariant(text[startIndex + index]) == target) return true;
                    }
                }
                else
                {
                    for (index = 0; index < this.length; index++)
                    {
                        if (text[startIndex + index] == target) return true;
                    }
                }
                index = -1;
                return false;
            }

            /// <summary>
            /// Returns the literal section before the next wildcard ('?' or '*'), or the whole view if none.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public VariableTextSection SectionUntilNextWildcard()
            {
                for (int i = 0; i < this.length; i++)
                {
                    char c = this[i];
                    if (c == '?' || c == '*') return this.SubSection(0, i);
                }
                return this;
            }
        }

        /// <summary>
        /// Matches a text segment against a wildcard pattern segment using <see cref="StringComparison.Ordinal"/> (case-sensitive).
        /// See <see cref="MatchesWildcardPattern(TextSegment, TextSegment, StringComparison)"/> for details.
        /// </summary>
        /// <param name="text">The text to test.</param>
        /// <param name="pattern">The pattern containing literals and '*'/'?'.</param>
        /// <returns>True if the whole text matches the whole pattern; false otherwise or if a segment is invalid.</returns>
        public static bool MatchesWildcardPattern(this TextSegment text, TextSegment pattern) 
            => MatchesWildcardPattern(text, pattern, StringComparison.Ordinal);

        /// <summary>
        /// Matches a string against a wildcard pattern string using <see cref="StringComparison.Ordinal"/> (case-sensitive),
        /// e.g. <c>"foo.txt".MatchesWildcardPattern("*.txt")</c> returns true.
        /// See <see cref="MatchesWildcardPattern(TextSegment, TextSegment, StringComparison)"/> for details.
        /// </summary>
        /// <param name="text">The text to test.</param>
        /// <param name="pattern">The pattern containing literals and '*'/'?'.</param>
        /// <returns>True if the whole text matches the whole pattern; false otherwise or if either argument is <c>null</c>.</returns>
        public static bool MatchesWildcardPattern(this string text, string pattern)
        {
            if (text == null || pattern == null) return false;
            if (pattern == "*") return true;

            return MatchesWildcardPattern(new TextSegment(text), new TextSegment(pattern), StringComparison.Ordinal);
        }

        /// <summary>
        /// Matches a string against a wildcard pattern string, optionally ignoring case (ordinal).
        /// See <see cref="MatchesWildcardPattern(TextSegment, TextSegment, StringComparison)"/> for details.
        /// </summary>
        /// <param name="text">The text to test.</param>
        /// <param name="pattern">The pattern containing literals and '*'/'?'.</param>
        /// <param name="ignoreCase">True uses <see cref="StringComparison.OrdinalIgnoreCase"/>, false uses <see cref="StringComparison.Ordinal"/>.</param>
        /// <returns>True if the whole text matches the whole pattern; false otherwise or if either argument is <c>null</c>.</returns>
        public static bool MatchesWildcardPattern(this string text, string pattern, bool ignoreCase)
        {
            if (text == null || pattern == null) return false;
            if (pattern == "*") return true;

            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return MatchesWildcardPattern(new TextSegment(text), new TextSegment(pattern), comparison);
        }
    }
}
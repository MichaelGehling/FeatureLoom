using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Extension methods for <see cref="string"/> and <see cref="StringBuilder"/>: path helpers, trimming of
    /// characters and substrings, marker-based extraction, replacement and insertion, pattern-based value extraction,
    /// type conversion and string deduplication via <see cref="StringInternCache"/>.
    /// </summary>
    /// <remarks>
    /// All text searches are ordinal (culture-independent). Value conversions state the culture they use.
    /// </remarks>
    public static partial class StringExtensions
    {
        /// <summary>
        /// Checks whether the string starts with the given character.
        /// </summary>
        /// <param name="str">The string to check.</param>
        /// <param name="c">The character to look for.</param>
        /// <returns><c>true</c> if <paramref name="str"/> is not null or empty and its first character is <paramref name="c"/>.</returns>
        /// <remarks>
        /// On frameworks that provide the instance method <c>string.StartsWith(char)</c> (all except .NET Standard 2.0),
        /// the instance method takes precedence for <c>str.StartsWith(c)</c> calls and throws a
        /// <see cref="NullReferenceException"/> for a <c>null</c> receiver instead of returning <c>false</c>.
        /// </remarks>
        public static bool StartsWith(this string str, char c)
        {
            return !str.EmptyOrNull() && str[0] == c;
        }

        /// <summary>
        /// Checks whether the string contains the given character (ordinal comparison).
        /// </summary>
        /// <param name="str">The string to search.</param>
        /// <param name="c">The character to look for.</param>
        /// <returns><c>true</c> if <paramref name="c"/> occurs in <paramref name="str"/>.</returns>
        /// <exception cref="NullReferenceException"><paramref name="str"/> is <c>null</c>.</exception>
        /// <remarks>
        /// Polyfill for .NET Standard 2.0; on other frameworks the equivalent instance method <c>string.Contains(char)</c>
        /// takes precedence.
        /// </remarks>
        public static bool Contains(this string str, char c)
        {
            if (str == null) throw new NullReferenceException();

            foreach (var sc in str)
            {
                if (sc == c) return true;
            }
            return false;
        }

        /// <summary>
        /// Encodes the string into a new byte array.
        /// </summary>
        /// <param name="str">The string to encode.</param>
        /// <param name="encoding">The encoding to use. If <c>null</c>, <see cref="Encoding.UTF8"/> is used (no BOM is written).</param>
        /// <returns>The encoded bytes; an empty array for an empty string.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static byte[] ToByteArray(this string str, Encoding encoding = default)
        {
            if (encoding == default) encoding = Encoding.UTF8;
            return encoding.GetBytes(str);
        }

        /// <summary>
        /// Builds the final string from the <see cref="StringBuilder"/> while deduplicating it through
        /// a <see cref="StringInternCache"/>. When the same content has been built before, the shared
        /// cached instance is returned instead of a freshly allocated string, reducing heap usage and
        /// GC pressure in scenarios where identical strings are produced repeatedly.
        /// </summary>
        /// <param name="sb">The source <see cref="StringBuilder"/>.</param>
        /// <param name="cache">
        /// The cache to use. If <c>null</c>, <see cref="StringInternCache.Shared"/> is used.
        /// </param>
        /// <returns>The deduplicated string value (value-equal to the builder's content).</returns>
        /// <remarks>
        /// On frameworks that support copying a <see cref="StringBuilder"/> into a
        /// <c>Span&lt;char&gt;</c>, a cache hit for short content avoids allocating a new string
        /// entirely. Only value equality is guaranteed, not stable reference identity (see
        /// <see cref="StringInternCache"/>).
        /// </remarks>
        public static string BuildWithCache(this StringBuilder sb, StringInternCache cache = null)
        {
            if (sb == null) return null;

            cache = cache ?? StringInternCache.Shared;

            int len = sb.Length;
            if (len == 0) return string.Empty;

#if !NETSTANDARD2_0 && !NETFRAMEWORK
            // Allocation-free on a cache hit: copy into a stack buffer for reasonably small content
            // and let the cache deduplicate directly from the span.
            const int stackLimit = 256;
            if (len <= stackLimit)
            {
                Span<char> buffer = stackalloc char[len];
                sb.CopyTo(0, buffer, len);
                return cache.Intern(buffer);
            }
#endif
            return cache.Intern(sb.ToString());
        }

        /// <summary>
        /// Builds the final string from the <see cref="StringBuilder"/> while deduplicating it through
        /// a <see cref="StringInternCache"/>. When the same content has been built before, the shared
        /// cached instance is returned instead of a freshly allocated string, reducing heap usage and
        /// GC pressure in scenarios where identical strings are produced repeatedly.
        /// The <see cref="StringBuilder"/> is cleared after the string is built.
        /// </summary>
        /// <param name="sb">The source <see cref="StringBuilder"/>.</param>
        /// <param name="cache">
        /// The cache to use. If <c>null</c>, <see cref="StringInternCache.Shared"/> is used.
        /// </param>
        /// <returns>The deduplicated string value (value-equal to the builder's content).</returns>
        /// <remarks>
        /// On frameworks that support copying a <see cref="StringBuilder"/> into a
        /// <c>Span&lt;char&gt;</c>, a cache hit for short content avoids allocating a new string
        /// entirely. Only value equality is guaranteed, not stable reference identity (see
        /// <see cref="StringInternCache"/>).
        /// </remarks>
        public static string BuildWithCacheAndClear(this StringBuilder sb, StringInternCache cache = null)
        {
            var str = sb.BuildWithCache(cache);
            sb?.Clear();
            return str;
        }

        /// <summary>
        /// Deduplicates this string through a <see cref="StringInternCache"/>, returning a shared
        /// instance that is value-equal to <paramref name="str"/>. When the same content has been
        /// seen before, the cached instance is returned so repeated equal strings can share a single
        /// instance, reducing retained heap usage. This is a bounded, lock-free alternative to
        /// <see cref="string.Intern(string)"/>.
        /// </summary>
        /// <param name="str">The string to deduplicate.</param>
        /// <param name="cache">
        /// The cache to use. If <c>null</c>, <see cref="StringInternCache.Shared"/> is used.
        /// </param>
        /// <returns>
        /// The shared cached instance, or <paramref name="str"/> itself; <c>null</c> if
        /// <paramref name="str"/> is <c>null</c>.
        /// </returns>
        /// <remarks>
        /// Because the string already exists, this overload cannot avoid the original allocation; it
        /// only reduces storage if the returned instance is kept and the original is discarded. To
        /// avoid allocating the duplicate in the first place, prefer the
        /// <c>StringInternCache.Intern(ReadOnlySpan&lt;char&gt;)</c>, <see cref="BuildWithCache"/>
        /// or <see cref="TextSegment.ToStringCached"/> paths. Only value equality is guaranteed, not
        /// stable reference identity (see <see cref="StringInternCache"/>).
        /// </remarks>
        public static string Intern(this string str, StringInternCache cache = null)
        {
            if (str == null) return null;
            cache = cache ?? StringInternCache.Shared;
            return cache.Intern(str);
        }

        /// <summary>
        /// Appends the content of a <see cref="TextSegment"/> to the <see cref="StringBuilder"/>
        /// without allocating an intermediate substring.
        /// </summary>
        /// <param name="sb">The target <see cref="StringBuilder"/>.</param>
        /// <param name="segment">The segment to append.</param>
        /// <returns>The same <see cref="StringBuilder"/> instance for chaining.</returns>
        /// <remarks>
        /// On frameworks that provide <c>StringBuilder.Append(ReadOnlySpan&lt;char&gt;)</c> the segment
        /// is appended via its span; otherwise the allocation-free
        /// <c>StringBuilder.Append(string, startIndex, count)</c> overload is used. Invalid or empty
        /// segments are ignored.
        /// <para>
        /// Because <see cref="TextSegment"/> converts implicitly to <see cref="string"/>, the call syntax
        /// <c>sb.Append(segment)</c> binds to the instance method <see cref="StringBuilder.Append(string)"/>, which
        /// allocates a substring. Call <c>StringExtensions.Append(sb, segment)</c> explicitly to use this overload.
        /// </para>
        /// </remarks>
        /// <exception cref="NullReferenceException"><paramref name="sb"/> is <c>null</c>.</exception>
        public static StringBuilder Append(this StringBuilder sb, TextSegment segment)
        {
            if (sb == null) throw new NullReferenceException();
            if (segment.IsEmptyOrInvalid) return sb;

#if NETSTANDARD2_1_OR_GREATER || NET
            return sb.Append(segment.AsSpan());
#else
            return sb.Append(segment.UnderlyingString, segment.Offset, segment.Count);
#endif
        }


        /// <summary>
        /// Appends a path element to a base path, joining them with exactly one separator.
        /// </summary>
        /// <param name="pathBase">The base path.</param>
        /// <param name="pathExtension">The element to append. <c>null</c> is treated as an empty string.</param>
        /// <param name="seperator">The path separator.</param>
        /// <returns>The combined path.</returns>
        /// <remarks>
        /// A separator is inserted if <paramref name="pathBase"/> is not empty, does not end with the separator and
        /// <paramref name="pathExtension"/> does not start with it; this also applies to an empty
        /// <paramref name="pathExtension"/> (<c>"a".AddToPath("")</c> returns <c>"a\"</c>). If both sides provide a
        /// separator, only one is kept. An empty <paramref name="pathBase"/> returns <paramref name="pathExtension"/>
        /// unchanged. Unlike <see cref="Path.Combine(string, string)"/>, a rooted <paramref name="pathExtension"/>
        /// does not replace the base path.
        /// </remarks>
        /// <exception cref="NullReferenceException"><paramref name="pathBase"/> is <c>null</c>.</exception>
        public static string AddToPath(this string pathBase, string pathExtension, char seperator = '\\')
        {
            pathExtension ??= "";
            bool baseEndsWithSeperator = pathBase.Length > 0 && pathBase[pathBase.Length - 1] == seperator;
            bool extensionStartsWithSeperator = pathExtension.Length > 0 && pathExtension[0] == seperator;

            if (baseEndsWithSeperator && extensionStartsWithSeperator)
            {
#if NETCOREAPP3_0_OR_GREATER
                return string.Concat(pathBase.AsSpan(), pathExtension.AsSpan(1));
#else
                return pathBase + pathExtension.Substring(1);
#endif
            }
            if (pathBase.Length > 0 && !baseEndsWithSeperator && !extensionStartsWithSeperator)
            {
                return string.Concat(pathBase, seperator.ToString(), pathExtension);
            }
            return pathBase + pathExtension;
        }

        /// <summary>
        /// Removes the last element from a path.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <param name="seperator">The path separator.</param>
        /// <returns>
        /// The path without its last element. A trailing separator is preserved if (and only if) <paramref name="path"/>
        /// had one: <c>"a\b\c"</c> returns <c>"a\b"</c>, <c>"a\b\c\"</c> returns <c>"a\b\"</c>.
        /// A single element returns <c>""</c> (<c>"c"</c>, <c>"\c"</c>) or the separator (<c>"c\"</c>).
        /// </returns>
        /// <exception cref="NullReferenceException"><paramref name="path"/> is <c>null</c>.</exception>
        public static string RemoveLastPathElement(this string path, char seperator = '\\')
        {
            bool didEndWithSeperator = path.Length > 0 && path[path.Length - 1] == seperator;
            if (didEndWithSeperator)
            {
                path = path.TrimCharEnd(seperator);
            }

            var index = path.LastIndexOf(seperator);
            if (index == -1)
            {
                if (didEndWithSeperator) return seperator.ToString();
                else return "";
            }
            else
            {
                path = path.Substring(0, index + 1);

                // path is not empty here, it ends with the separator found at index.
                bool endsWithSeperator = path[path.Length - 1] == seperator;
                if (didEndWithSeperator && !endsWithSeperator) path += seperator;
                else if (!didEndWithSeperator && endsWithSeperator) path = path.TrimCharEnd(seperator);

                return path;
            }            
        }

        /// <summary>
        /// Returns the last element of a path, ignoring trailing separators.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <param name="seperator">The path separator.</param>
        /// <returns>
        /// The last element (<c>"a\b\c"</c> and <c>"a\b\c\"</c> both return <c>"c"</c>), the whole string if it
        /// contains no separator, or <c>""</c> if it consists only of separators or is empty.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is <c>null</c>.</exception>
        public static string GetLastPathElement(this string path, char seperator = '\\')
        {
            path = path.TrimCharEnd(seperator);

            var index = path.LastIndexOf(seperator);
            return path.Substring(index + 1);
        }

        /// <summary>
        /// Replaces every character that is invalid in a file name (see <see cref="Path.GetInvalidFileNameChars"/>,
        /// which is platform-specific) with <paramref name="replacementChar"/>.
        /// </summary>
        /// <param name="fileName">The file name to sanitize.</param>
        /// <param name="replacementChar">The replacement character. It is not validated itself.</param>
        /// <returns>The sanitized file name.</returns>
        /// <exception cref="NullReferenceException"><paramref name="fileName"/> is <c>null</c>.</exception>
        public static string MakeValidFilename(this string fileName, char replacementChar = '_')
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(c, replacementChar);
            }
            return fileName;
        }

        /// <summary>
        /// Replaces every character that is invalid in a path (see <see cref="Path.GetInvalidPathChars"/>, which is
        /// platform-specific) with <paramref name="replacementChar"/>. Separators and characters that are only invalid
        /// in file names (e.g. <c>'*'</c>, <c>'?'</c> on Windows) are kept.
        /// </summary>
        /// <param name="filePath">The path to sanitize.</param>
        /// <param name="replacementChar">The replacement character. It is not validated itself.</param>
        /// <returns>The sanitized path.</returns>
        /// <exception cref="NullReferenceException"><paramref name="filePath"/> is <c>null</c>.</exception>
        public static string MakeValidFilePath(this string filePath, char replacementChar = '_')
        {            
            foreach (char c in Path.GetInvalidPathChars())
            {
                filePath = filePath.Replace(c, replacementChar);
            }
            return filePath;
        }

        /// <summary>
        /// Wraps text by inserting <paramref name="nextLine"/> at word boundaries, so that lines do not exceed
        /// <paramref name="maxCharsPerLine"/> characters where possible.
        /// </summary>
        /// <param name="input">The text to wrap.</param>
        /// <param name="maxCharsPerLine">The maximum number of characters per line, including trailing whitespace.</param>
        /// <param name="nextLine">The line break to insert (e.g. <c>"\n"</c>). <c>null</c> inserts nothing.</param>
        /// <returns>The wrapped text, or <c>null</c> if <paramref name="input"/> is <c>null</c>.</returns>
        /// <remarks>
        /// A break is inserted directly before a word (a non-whitespace character following whitespace), so the
        /// whitespace stays at the end of the previous line. Words are never split: a word longer than
        /// <paramref name="maxCharsPerLine"/> occupies its own, longer line. Line breaks already contained in
        /// <paramref name="input"/> are treated like any other whitespace and do not reset the line length.
        /// </remarks>
        public static string TextWrap(this string input, int maxCharsPerLine, string nextLine)
        {
            if (input == null) return null;            
            bool whiteSpaceFound = false;
            List<int> potentialBreaks = new List<int>();
            for (int i = 0; i < input.Length; i++)
            {
                if (char.IsWhiteSpace(input[i])) whiteSpaceFound = true;
                else if (whiteSpaceFound)
                {
                    potentialBreaks.Add(i);
                    whiteSpaceFound = false;
                }
            }

            StringBuilder sb = new StringBuilder();
            int lastBreak = 0;
            for (int i = 0; i < potentialBreaks.Count; i++)
            {
                if (i + 1 == potentialBreaks.Count)
                {
                    if (input.Length - lastBreak > maxCharsPerLine)
                    {
#if !NETSTANDARD2_0  
                        sb.Append(input.AsSpan(lastBreak, potentialBreaks[i] - lastBreak));
#else
                        sb.Append(input.Substring(lastBreak, potentialBreaks[i] - lastBreak));
#endif                        
                        sb.Append(nextLine);
                        lastBreak = potentialBreaks[i];
                    }
                }
                else
                {
                    if (potentialBreaks[i + 1] - lastBreak > maxCharsPerLine)
                    {
#if !NETSTANDARD2_0  
                        sb.Append(input.AsSpan(lastBreak, potentialBreaks[i] - lastBreak));
#else
                        sb.Append(input.Substring(lastBreak, potentialBreaks[i] - lastBreak));
#endif
                        sb.Append(nextLine);
                        lastBreak = potentialBreaks[i];
                    }
                }
            }
#if !NETSTANDARD2_0
            sb.Append(input.AsSpan(lastBreak));
#else
            sb.Append(input.Substring(lastBreak));
#endif
            return sb.ToString();
        }

        /// <summary>
        /// Removes all leading and trailing occurrences of <paramref name="trimChar"/>.
        /// </summary>
        /// <param name="str">The string to trim.</param>
        /// <param name="trimChar">The character to remove.</param>
        /// <returns>The trimmed string; <c>""</c> if the string consists only of <paramref name="trimChar"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string TrimChar(this string str, char trimChar)
        {
            TextSegment segment = str;
            return segment.Trim(trimChar).ToString();
        }

        /// <summary>
        /// Removes all leading occurrences of <paramref name="trimChar"/>.
        /// </summary>
        /// <param name="str">The string to trim.</param>
        /// <param name="trimChar">The character to remove.</param>
        /// <returns>The trimmed string; <c>""</c> if the string consists only of <paramref name="trimChar"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string TrimCharStart(this string str, char trimChar)
        {
            TextSegment segment = str;
            return segment.TrimStart(trimChar).ToString();
        }

        /// <summary>
        /// Removes all trailing occurrences of <paramref name="trimChar"/>.
        /// </summary>
        /// <param name="str">The string to trim.</param>
        /// <param name="trimChar">The character to remove.</param>
        /// <returns>The trimmed string; <c>""</c> if the string consists only of <paramref name="trimChar"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string TrimCharEnd(this string str, char trimChar)
        {
            TextSegment segment = str;
            return segment.TrimEnd(trimChar).ToString();
        }

        /// <summary>
        /// Removes all trailing occurrences of the substring <paramref name="trimStr"/> (ordinal comparison),
        /// e.g. <c>"AbcXyzXyz".TrimEnd("Xyz")</c> returns <c>"Abc"</c>.
        /// </summary>
        /// <param name="str">The string to trim.</param>
        /// <param name="trimStr">The substring to remove. If <c>null</c> or empty, <paramref name="str"/> is returned unchanged.</param>
        /// <returns>The trimmed string.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string TrimEnd(this string str, string trimStr)
        {
            TextSegment segment = str;
            return segment.TrimEnd(trimStr).ToString();
        }

        /// <summary>
        /// Removes all leading occurrences of the substring <paramref name="trimStr"/> (ordinal comparison),
        /// e.g. <c>"AbcAbcXyz".TrimStart("Abc")</c> returns <c>"Xyz"</c>.
        /// </summary>
        /// <param name="str">The string to trim.</param>
        /// <param name="trimStr">The substring to remove. If <c>null</c> or empty, <paramref name="str"/> is returned unchanged.</param>
        /// <returns>The trimmed string.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string TrimStart(this string str, string trimStr)
        {
            TextSegment segment = str;
            return segment.TrimStart(trimStr).ToString();
        }

        private static InMemoryCache<string, PatternExtractor> extractionPatternCache = new InMemoryCache<string, PatternExtractor>(p => 50 + p.Size*25, 
            new InMemoryCache<string, PatternExtractor>.CacheSettings() 
            { 
                targetCacheSizeInByte = 80_000, 
                cacheSizeMarginInByte = 10_000, 
                maxUnusedTimeInSeconds = 60 * 60 * 24 * 30,
                cleanUpPeriodeInSeconds = 60 * 60
            });

        /// <summary>
        /// Extracts one value from <paramref name="str"/> using a placeholder pattern such as <c>"id={id};"</c>.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">
        /// The pattern: static text with placeholders in curly braces, e.g. <c>"x={x}, y={y}"</c>. Placeholder names are
        /// ignored, values are assigned in order. Two placeholders must be separated by at least one static character.
        /// </param>
        /// <param name="item1">The first extracted value, or <c>default</c> on failure.</param>
        /// <returns>
        /// <c>true</c> if all static parts were found in order and every value could be converted; <c>false</c> otherwise,
        /// also if the pattern has fewer placeholders than requested values.
        /// </returns>
        /// <remarks>
        /// The static parts are searched (ordinal) from left to right; the text before the first static part is
        /// not required to be empty. A value ends before the next static part, or at the end of the text if the pattern
        /// ends with a placeholder. Values are converted with <see cref="System.Globalization.CultureInfo.InvariantCulture"/>.
        /// Parsed patterns are cached in a bounded, thread-safe cache, so repeated calls with the same pattern are cheap.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> or <paramref name="pattern"/> is <c>null</c>.</exception>
        /// <exception cref="Exception">The pattern contains two placeholders without static text between them.</exception>
        public static bool TryExtract<T1>(this string str, string pattern, out T1 item1) 
            where T1 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1);
        }

        /// <summary>
        /// Extracts two values from <paramref name="str"/> using a placeholder pattern such as <c>"x={x}, y={y}"</c>.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least two placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2>(this string str, string pattern, out T1 item1, out T2 item2) 
            where T1 : IConvertible 
            where T2 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1, out item2);
        }

        /// <summary>
        /// Extracts three values from <paramref name="str"/> using a placeholder pattern.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <typeparam name="T3">The type of the third value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least three placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <param name="item3">The third extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2, T3>(this string str, string pattern, out T1 item1, out T2 item2, out T3 item3) 
            where T1 : IConvertible 
            where T2 : IConvertible
            where T3 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1, out item2, out item3);
        }

        /// <summary>
        /// Extracts four values from <paramref name="str"/> using a placeholder pattern.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <typeparam name="T3">The type of the third value.</typeparam>
        /// <typeparam name="T4">The type of the fourth value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least four placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <param name="item3">The third extracted value.</param>
        /// <param name="item4">The fourth extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2, T3, T4>(this string str, string pattern, out T1 item1, out T2 item2, out T3 item3, out T4 item4)
            where T1 : IConvertible
            where T2 : IConvertible
            where T3 : IConvertible
            where T4 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1, out item2, out item3, out item4);
        }

        /// <summary>
        /// Extracts five values from <paramref name="str"/> using a placeholder pattern.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <typeparam name="T3">The type of the third value.</typeparam>
        /// <typeparam name="T4">The type of the fourth value.</typeparam>
        /// <typeparam name="T5">The type of the fifth value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least five placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <param name="item3">The third extracted value.</param>
        /// <param name="item4">The fourth extracted value.</param>
        /// <param name="item5">The fifth extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2, T3, T4, T5>(this string str, string pattern, out T1 item1, out T2 item2, out T3 item3, out T4 item4, out T5 item5)
            where T1 : IConvertible
            where T2 : IConvertible
            where T3 : IConvertible
            where T4 : IConvertible
            where T5 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1, out item2, out item3, out item4, out item5);
        }

        /// <summary>
        /// Extracts six values from <paramref name="str"/> using a placeholder pattern.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <typeparam name="T3">The type of the third value.</typeparam>
        /// <typeparam name="T4">The type of the fourth value.</typeparam>
        /// <typeparam name="T5">The type of the fifth value.</typeparam>
        /// <typeparam name="T6">The type of the sixth value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least six placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <param name="item3">The third extracted value.</param>
        /// <param name="item4">The fourth extracted value.</param>
        /// <param name="item5">The fifth extracted value.</param>
        /// <param name="item6">The sixth extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2, T3, T4, T5, T6>(this string str, string pattern, out T1 item1, out T2 item2, out T3 item3, out T4 item4, out T5 item5, out T6 item6)
            where T1 : IConvertible
            where T2 : IConvertible
            where T3 : IConvertible
            where T4 : IConvertible
            where T5 : IConvertible
            where T6 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1, out item2, out item3, out item4, out item5, out item6);
        }

        /// <summary>
        /// Extracts seven values from <paramref name="str"/> using a placeholder pattern.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <typeparam name="T3">The type of the third value.</typeparam>
        /// <typeparam name="T4">The type of the fourth value.</typeparam>
        /// <typeparam name="T5">The type of the fifth value.</typeparam>
        /// <typeparam name="T6">The type of the sixth value.</typeparam>
        /// <typeparam name="T7">The type of the seventh value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least seven placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <param name="item3">The third extracted value.</param>
        /// <param name="item4">The fourth extracted value.</param>
        /// <param name="item5">The fifth extracted value.</param>
        /// <param name="item6">The sixth extracted value.</param>
        /// <param name="item7">The seventh extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2, T3, T4, T5, T6, T7>(this string str, string pattern, out T1 item1, out T2 item2, out T3 item3, out T4 item4, out T5 item5, out T6 item6, out T7 item7)
            where T1 : IConvertible
            where T2 : IConvertible
            where T3 : IConvertible
            where T4 : IConvertible
            where T5 : IConvertible
            where T6 : IConvertible
            where T7 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }
            return extractor.TryExtract(str, out item1, out item2, out item3, out item4, out item5, out item6, out item7);
        }

        /// <summary>
        /// Extracts eight values from <paramref name="str"/> using a placeholder pattern.
        /// See <see cref="TryExtract{T1}(string, string, out T1)"/> for the pattern syntax, culture and edge cases.
        /// </summary>
        /// <typeparam name="T1">The type of the first value.</typeparam>
        /// <typeparam name="T2">The type of the second value.</typeparam>
        /// <typeparam name="T3">The type of the third value.</typeparam>
        /// <typeparam name="T4">The type of the fourth value.</typeparam>
        /// <typeparam name="T5">The type of the fifth value.</typeparam>
        /// <typeparam name="T6">The type of the sixth value.</typeparam>
        /// <typeparam name="T7">The type of the seventh value.</typeparam>
        /// <typeparam name="T8">The type of the eighth value.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="pattern">The pattern with at least eight placeholders.</param>
        /// <param name="item1">The first extracted value.</param>
        /// <param name="item2">The second extracted value.</param>
        /// <param name="item3">The third extracted value.</param>
        /// <param name="item4">The fourth extracted value.</param>
        /// <param name="item5">The fifth extracted value.</param>
        /// <param name="item6">The sixth extracted value.</param>
        /// <param name="item7">The seventh extracted value.</param>
        /// <param name="item8">The eighth extracted value.</param>
        /// <returns><c>true</c> if all values were extracted and converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T1, T2, T3, T4, T5, T6, T7, T8>(this string str, string pattern, out T1 item1, out T2 item2, out T3 item3, out T4 item4, out T5 item5, out T6 item6, out T7 item7, out T8 item8)
            where T1 : IConvertible
            where T2 : IConvertible
            where T3 : IConvertible
            where T4 : IConvertible
            where T5 : IConvertible
            where T6 : IConvertible
            where T7 : IConvertible
            where T8 : IConvertible
        {
            if (!extractionPatternCache.TryGet(pattern, out var extractor))
            {
                extractor = new PatternExtractor(pattern);
                extractionPatternCache.Add(pattern, extractor);
            }            
            return extractor.TryExtract(str, out item1, out item2, out item3, out item4, out item5, out item6, out item7, out item8);
        }

        /// <summary>
        /// Extracts the value between <paramref name="startExtractAfter"/> and <paramref name="endExtractBefore"/> and
        /// converts it to <typeparamref name="T"/>, e.g. <c>"id=42;".TryExtract("id=", ";", out int id)</c>.
        /// See <see cref="TryExtract{T}(string, int, string, string, out T, out int, bool)"/> for details.
        /// </summary>
        /// <typeparam name="T">The target type.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="startExtractAfter">The start marker. If <c>null</c> or empty, extraction starts at the beginning.</param>
        /// <param name="endExtractBefore">The end marker. If <c>null</c> or empty, extraction ends at the end of the text.</param>
        /// <param name="extract">The converted value, or <c>default</c> on failure.</param>
        /// <returns><c>true</c> if both markers were found and the value could be converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T>(this string str, string startExtractAfter, string endExtractBefore, out T extract) where T : IConvertible
        {
            return str.TryExtract(0, startExtractAfter, endExtractBefore, out extract, out _);
        }

        /// <summary>
        /// Extracts the value between <paramref name="startExtractAfter"/> and <paramref name="endExtractBefore"/>,
        /// searching from <paramref name="startIndex"/>, and converts it to <typeparamref name="T"/>.
        /// See <see cref="TryExtract{T}(string, int, string, string, out T, out int, bool)"/> for details.
        /// </summary>
        /// <typeparam name="T">The target type.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="startIndex">The index where the search starts.</param>
        /// <param name="startExtractAfter">The start marker. If <c>null</c> or empty, extraction starts at <paramref name="startIndex"/>.</param>
        /// <param name="endExtractBefore">The end marker. If <c>null</c> or empty, extraction ends at the end of the text.</param>
        /// <param name="extract">The converted value, or <c>default</c> on failure.</param>
        /// <returns><c>true</c> if both markers were found and the value could be converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T>(this string str, int startIndex, string startExtractAfter, string endExtractBefore, out T extract) where T : IConvertible
        {
            return str.TryExtract(startIndex, startExtractAfter, endExtractBefore, out extract, out _);
        }

        /// <summary>
        /// Extracts the value between <paramref name="startExtractAfter"/> and <paramref name="endExtractBefore"/> and
        /// converts it to <typeparamref name="T"/>, also returning where a follow-up search can continue.
        /// See <see cref="TryExtract{T}(string, int, string, string, out T, out int, bool)"/> for details.
        /// </summary>
        /// <typeparam name="T">The target type.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="startExtractAfter">The start marker. If <c>null</c> or empty, extraction starts at the beginning.</param>
        /// <param name="endExtractBefore">The end marker. If <c>null</c> or empty, extraction ends at the end of the text.</param>
        /// <param name="extract">The converted value, or <c>default</c> on failure.</param>
        /// <param name="restStartIndex">The index where processing can continue (the start of the found end marker).</param>
        /// <returns><c>true</c> if both markers were found and the value could be converted; otherwise <c>false</c>.</returns>
        public static bool TryExtract<T>(this string str, string startExtractAfter, string endExtractBefore, out T extract, out int restStartIndex) where T : IConvertible
        {
            return str.TryExtract(0, startExtractAfter, endExtractBefore, out extract, out restStartIndex);
        }

        /// <summary>
        /// Extracts the value between <paramref name="startExtractAfter"/> and <paramref name="endExtractBefore"/>,
        /// searching from <paramref name="startIndex"/>, and converts it to <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The target type.</typeparam>
        /// <param name="str">The text to extract from.</param>
        /// <param name="startIndex">The index where the search starts.</param>
        /// <param name="startExtractAfter">The start marker. If <c>null</c> or empty, extraction starts at <paramref name="startIndex"/>.</param>
        /// <param name="endExtractBefore">
        /// The end marker, searched after the found start marker. If <c>null</c> or empty, extraction ends at the end of the text.
        /// </param>
        /// <param name="extract">The converted value, or <c>default</c> on failure.</param>
        /// <param name="restStartIndex">
        /// The index where processing can continue: the start of the found end marker, the end of the text if no end
        /// marker is used, or the position where the failed marker search started.
        /// </param>
        /// <param name="includeSearchStrings">If <c>true</c>, the markers are part of the extracted text.</param>
        /// <returns><c>true</c> if all markers were found and the value could be converted; otherwise <c>false</c>.</returns>
        /// <remarks>
        /// Markers are searched ordinal. The value is converted with <see cref="System.Globalization.CultureInfo.InvariantCulture"/>
        /// via <see cref="TextSegment.TryToType{T}(out T, IFormatProvider)"/> without allocating a substring for primitive types.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static bool TryExtract<T>(this string str, int startIndex, string startExtractAfter, string endExtractBefore, out T extract, out int restStartIndex, bool includeSearchStrings = false) where T : IConvertible
        {
            TextSegment segment = str;
            return segment.TryExtract(startIndex, startExtractAfter ?? TextSegment.Empty, endExtractBefore ?? TextSegment.Empty, out extract, out restStartIndex, includeSearchStrings);
        }

        /// <summary>
        /// Returns the part of the string between <paramref name="startAfter"/> and <paramref name="endBefore"/>
        /// (both excluded), e.g. <c>"a[b]c".Substring("[", "]")</c> returns <c>"b"</c>.
        /// </summary>
        /// <param name="str">The source string.</param>
        /// <param name="startAfter">The start marker. If <c>null</c> or empty, the result starts at the beginning.</param>
        /// <param name="endBefore">The end marker, searched after the start marker. If <c>null</c> or empty, the result ends at the end of the string.</param>
        /// <returns>The substring, or <c>null</c> if a marker was not found.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string Substring(this string str, string startAfter, string endBefore = null)
        {
            return str.Substring(0, startAfter ?? TextSegment.Empty, endBefore ?? TextSegment.Empty, out _);
        }

        /// <summary>
        /// Returns the part of the string between <paramref name="startAfter"/> and <paramref name="endBefore"/>,
        /// searching from <paramref name="startIndex"/>.
        /// </summary>
        /// <param name="str">The source string.</param>
        /// <param name="startIndex">The index where the search starts.</param>
        /// <param name="startAfter">The start marker. If <c>null</c> or empty, the result starts at <paramref name="startIndex"/>.</param>
        /// <param name="endBefore">The end marker, searched after the start marker. If <c>null</c> or empty, the result ends at the end of the string.</param>
        /// <param name="restStartIndex">
        /// The index where processing can continue: the start of the found end marker, the end of the string if no end
        /// marker is used, or the position where the failed marker search started.
        /// </param>
        /// <param name="includeSearchStrings">If <c>true</c>, the markers are included in the result.</param>
        /// <returns>The substring, or <c>null</c> if a marker was not found.</returns>
        /// <remarks>Markers are searched ordinal.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string Substring(this string str, int startIndex, string startAfter, string endBefore, out int restStartIndex, bool includeSearchStrings = false)
        {
            TextSegment segment = str;
            return segment.SubSegment(startIndex, startAfter ?? TextSegment.Empty, endBefore ?? TextSegment.Empty, out restStartIndex, includeSearchStrings);            
        }

        /// <summary>
        /// Replaces the first part of the string between <paramref name="startAfter"/> and <paramref name="endBefore"/>
        /// with <paramref name="replacement"/>, e.g. <c>"a[b]c".ReplaceBetween("[", "]", "x")</c> returns <c>"a[x]c"</c>.
        /// </summary>
        /// <param name="str">The source string.</param>
        /// <param name="startAfter">The start marker. If <c>null</c> or empty, the replaced part starts at the beginning.</param>
        /// <param name="endBefore">The end marker, searched after the start marker. If <c>null</c> or empty, the replaced part ends at the end of the string.</param>
        /// <param name="replacement">The replacement text. <c>null</c> is treated as an empty string.</param>
        /// <param name="removeAlsoSearchStrings">If <c>true</c>, the markers are replaced as well.</param>
        /// <returns>The resulting string, or <paramref name="str"/> unchanged if a marker was not found.</returns>
        /// <remarks>Markers are searched ordinal.</remarks>
        /// <exception cref="NullReferenceException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string ReplaceBetween(this string str, string startAfter, string endBefore, string replacement, bool removeAlsoSearchStrings = false)
        {
            int startPos = 0;
            int endPos = str.Length;
            int endSearchPos = 0;
            if (!startAfter.EmptyOrNull())
            {
                startPos = str.IndexOf(startAfter, StringComparison.Ordinal);
                if (startPos == -1) return str;
                endSearchPos = startPos + startAfter.Length;
                if (!removeAlsoSearchStrings) startPos = endSearchPos;
            }
            if (!endBefore.EmptyOrNull())
            {
                // The end marker is always searched after the start marker, even if the start marker is replaced too.
                endPos = str.IndexOf(endBefore, endSearchPos, StringComparison.Ordinal);
                if (endPos == -1) return str;
                if (removeAlsoSearchStrings) endPos += endBefore.Length;
            }

            return str.Substring(0, startPos) + replacement + str.Substring(endPos);
        }

        /// <summary>
        /// Replaces every part of the string between <paramref name="startAfter"/> and <paramref name="endBefore"/>
        /// with <paramref name="replacement"/>, e.g. <c>"[a][b]".ReplaceAllBetween("[", "]", "x")</c> returns <c>"[x][x]"</c>.
        /// </summary>
        /// <param name="str">The source string.</param>
        /// <param name="startAfter">The start marker. If <c>null</c> or empty, only a single replacement is done (see <see cref="ReplaceBetween"/>).</param>
        /// <param name="endBefore">The end marker. If <c>null</c> or empty, only a single replacement is done (see <see cref="ReplaceBetween"/>).</param>
        /// <param name="replacement">The replacement text. <c>null</c> is treated as an empty string.</param>
        /// <param name="removeAlsoSearchStrings">If <c>true</c>, the markers are replaced as well.</param>
        /// <returns>The resulting string, or <paramref name="str"/> unchanged if no marker pair was found.</returns>
        /// <remarks>
        /// Markers are searched ordinal, from left to right and without overlap; the search continues after the
        /// inserted replacement, so a replacement containing markers is not processed again. A start marker without
        /// a following end marker ends the processing.
        /// </remarks>
        /// <exception cref="NullReferenceException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string ReplaceAllBetween(this string str, string startAfter, string endBefore, string replacement, bool removeAlsoSearchStrings = false)
        {
            if (startAfter.EmptyOrNull() || endBefore.EmptyOrNull()) return ReplaceBetween(str, startAfter, endBefore, replacement, removeAlsoSearchStrings);
            int replacementLength = replacement?.Length ?? 0;
            int startPos = 0;
            while(true)
            {                
                startPos = str.IndexOf(startAfter, startPos, StringComparison.Ordinal);
                if (startPos == -1) return str;
                int endSearchPos = startPos + startAfter.Length;
                if (!removeAlsoSearchStrings) startPos = endSearchPos;
                int endPos = str.IndexOf(endBefore, endSearchPos, StringComparison.Ordinal);
                if (endPos == -1) return str;
                if (removeAlsoSearchStrings) endPos += endBefore.Length;
                str = str.Substring(0, startPos) + replacement + str.Substring(endPos);                
                startPos = removeAlsoSearchStrings ? 
                    startPos + replacementLength : 
                    startPos + replacementLength + endBefore.Length;
                if (startPos >= str.Length) return str;
            }
        }

        /// <summary>
        /// Inserts <paramref name="insertion"/> directly before the first (or last) occurrence of <paramref name="marker"/>.
        /// </summary>
        /// <param name="str">The source string.</param>
        /// <param name="marker">The marker to search (ordinal). If <c>null</c> or empty, <paramref name="insertion"/> is inserted at the beginning.</param>
        /// <param name="insertion">The text to insert.</param>
        /// <param name="backwardSearch">If <c>true</c>, the last occurrence of <paramref name="marker"/> is used.</param>
        /// <returns>The resulting string.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="marker"/> was not found.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="insertion"/> is <c>null</c>.</exception>
        /// <exception cref="NullReferenceException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string InsertBefore(this string str, string marker, string insertion, bool backwardSearch = false)
        {
            int startPos = 0;
            if (!marker.EmptyOrNull())
            {
                startPos = FindMarker(str, marker, backwardSearch);
            }
            return str.Insert(startPos, insertion);
        }

        /// <summary>
        /// Inserts <paramref name="insertion"/> directly after the first (or last) occurrence of <paramref name="marker"/>.
        /// </summary>
        /// <param name="str">The source string.</param>
        /// <param name="marker">The marker to search (ordinal). If <c>null</c> or empty, <paramref name="insertion"/> is inserted at the beginning.</param>
        /// <param name="insertion">The text to insert.</param>
        /// <param name="backwardSearch">If <c>true</c>, the last occurrence of <paramref name="marker"/> is used.</param>
        /// <returns>The resulting string.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="marker"/> was not found.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="insertion"/> is <c>null</c>.</exception>
        /// <exception cref="NullReferenceException"><paramref name="str"/> is <c>null</c>.</exception>
        public static string InsertAfter(this string str, string marker, string insertion, bool backwardSearch = false)
        {
            int startPos = 0;
            if (!marker.EmptyOrNull())
            {
                startPos = FindMarker(str, marker, backwardSearch) + marker.Length;
            }
            return str.Insert(startPos, insertion);
        }

        private static int FindMarker(string str, string marker, bool backwardSearch)
        {
            int pos = backwardSearch ? str.LastIndexOf(marker, StringComparison.Ordinal) : str.IndexOf(marker, StringComparison.Ordinal);
            if (pos == -1) throw new ArgumentOutOfRangeException(nameof(marker), "The marker was not found.");
            return pos;
        }

        /// <summary>
        /// Checks whether <paramref name="searchStr"/> occurs completely before the first occurrence of <paramref name="endBefore"/>.
        /// </summary>
        /// <param name="str">The string to search.</param>
        /// <param name="searchStr">The string to look for. An empty string is always found.</param>
        /// <param name="endBefore">The end marker. If <c>null</c> or empty, the whole string is searched.</param>
        /// <returns><c>true</c> if <paramref name="searchStr"/> is found before <paramref name="endBefore"/>.</returns>
        /// <remarks>Both strings are searched ordinal.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="endBefore"/> is not empty and was not found.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="searchStr"/> is <c>null</c>.</exception>
        /// <exception cref="NullReferenceException"><paramref name="str"/> is <c>null</c>.</exception>
        public static bool ContainsBefore(this string str, string searchStr, string endBefore)
        {
            int endPos = str.Length;
            if (!endBefore.EmptyOrNull())
            {
                endPos = str.IndexOf(endBefore, StringComparison.Ordinal);
            }

            return str.IndexOf(searchStr, 0, endPos, StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// Converts the string to <typeparamref name="T"/> without allocating intermediate strings for primitive types.
        /// </summary>
        /// <typeparam name="T">The target type, e.g. <see cref="int"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="DateTime"/> or <see cref="string"/>.</typeparam>
        /// <param name="str">The string to convert.</param>
        /// <param name="provider">
        /// The format provider. If <c>null</c>, the current thread's culture is used (unlike the <c>TryExtract</c> methods,
        /// which always use the invariant culture).
        /// </param>
        /// <returns>The converted value.</returns>
        /// <exception cref="InvalidCastException">The string cannot be converted to <typeparamref name="T"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="str"/> is <c>null</c>.</exception>
        public static T ConvertTo<T>(this string str, IFormatProvider provider = null) where T : IConvertible
        {            
            TextSegment segment = str;
            if (segment.TryToType<T>(out T result, provider)) return result;
            throw new InvalidCastException($"Cannot convert string '{str}' to type {typeof(T).Name}.");
        }

        /// <summary>
        /// Returns the content of the <see cref="StringBuilder"/> and clears it afterwards, so the builder can be reused.
        /// </summary>
        /// <param name="sb">The builder.</param>
        /// <returns>The builder's content; <c>""</c> if it was empty.</returns>
        /// <remarks>The builder keeps its capacity.</remarks>
        /// <exception cref="NullReferenceException"><paramref name="sb"/> is <c>null</c>.</exception>
        public static string GetStringAndClear(this StringBuilder sb)
        {
            string str = sb.ToString();
            sb.Clear();
            return str;
        }

#if NETSTANDARD2_0
        /// <summary>
        /// Splits the string at <paramref name="seperator"/>. Polyfill for the .NET Standard 2.1+ instance method
        /// <c>string.Split(char, StringSplitOptions)</c>.
        /// </summary>
        /// <param name="str">The string to split.</param>
        /// <param name="seperator">The separator character.</param>
        /// <param name="options">The split options.</param>
        /// <returns>The parts of the string.</returns>
        public static string[] Split(this string str, char seperator, StringSplitOptions options)
        {
            return str.Split(seperator.ToSingleEntryArray(), options);
        }

        /// <summary>
        /// Splits the string at <paramref name="seperator"/> into at most <paramref name="count"/> parts. Polyfill for the
        /// .NET Standard 2.1+ instance method <c>string.Split(char, int, StringSplitOptions)</c>.
        /// </summary>
        /// <param name="str">The string to split.</param>
        /// <param name="seperator">The separator character.</param>
        /// <param name="count">The maximum number of parts.</param>
        /// <param name="options">The split options.</param>
        /// <returns>The parts of the string.</returns>
        public static string[] Split(this string str, char seperator, int count, StringSplitOptions options)
        {
            return str.Split(seperator.ToSingleEntryArray(), count, options);
        }
#endif

    }

}

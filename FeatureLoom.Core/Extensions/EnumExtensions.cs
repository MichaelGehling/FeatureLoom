using FeatureLoom.Helpers;
using System;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Cached, allocation-free enum helpers (based on <see cref="EnumHelper{T}"/>) and case-insensitive string-to-enum parsing.
    /// </summary>
    public static class EnumExtensions
    {
        /// <summary>
        /// Gets the name of the enum value from a cache.
        /// </summary>
        /// <param name="enumValue">The enum value.</param>
        /// <returns>The value's name.</returns>
        public static string ToName<T>(this T enumValue) where T : struct, Enum => EnumHelper<T>.ToName(enumValue);

        /// <summary>
        /// Gets the name of the enum value as a cached UTF-8 encoded byte array.
        /// WARNING: The returned array is the shared cached instance and MUST NOT be modified.
        /// </summary>
        /// <param name="enumValue">The enum value.</param>
        /// <returns>The shared UTF-8 encoded name.</returns>
        public static byte[] ToUtf8Name<T>(this T enumValue) where T : struct, Enum => EnumHelper<T>.ToUtf8Name(enumValue);

        /// <summary>
        /// Converts the enum value to its underlying value as <see cref="int"/>.
        /// </summary>
        /// <param name="enumValue">The enum value.</param>
        /// <returns>The integer value.</returns>
        /// <exception cref="NotSupportedException">The underlying type is uint, long or ulong; use <see cref="ToLong{T}(T)"/> instead.</exception>
        public static int ToInt<T>(this T enumValue) where T : struct, Enum => EnumHelper<T>.ToInt(enumValue);

        /// <summary>
        /// Checks whether the value shares at least one bit with <paramref name="enumFlag"/>.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="Enum.HasFlag(Enum)"/>, a combined flag matches if any of its bits is set, and a zero flag never matches.
        /// </remarks>
        /// <param name="enumValue">The value to check.</param>
        /// <param name="enumFlag">The flag(s) to look for.</param>
        /// <returns>True if any bit of <paramref name="enumFlag"/> is set in <paramref name="enumValue"/>.</returns>
        public static bool IsFlagSet<T>(this T enumValue, T enumFlag) where T : struct, Enum => EnumHelper<T>.IsFlagSet(enumValue, enumFlag);

        /// <summary>
        /// Checks whether all bits of <paramref name="flags"/> are set, like <see cref="Enum.HasFlag(Enum)"/> but without boxing.
        /// </summary>
        /// <param name="enumValue">The value to check.</param>
        /// <param name="flags">The flag(s) that must all be set; zero always matches.</param>
        /// <returns>True if every bit of <paramref name="flags"/> is set in <paramref name="enumValue"/>.</returns>
        public static bool HasAllFlags<T>(this T enumValue, T flags) where T : struct, Enum => EnumHelper<T>.HasAllFlags(enumValue, flags);

        /// <summary>
        /// Returns the value with all bits of <paramref name="flags"/> set. The value itself is not changed.
        /// </summary>
        /// <param name="enumValue">The original value.</param>
        /// <param name="flags">The flag(s) to add.</param>
        /// <returns>The combined value.</returns>
        public static T WithFlags<T>(this T enumValue, T flags) where T : struct, Enum => EnumHelper<T>.WithFlags(enumValue, flags);

        /// <summary>
        /// Returns the value with all bits of <paramref name="flags"/> cleared. The value itself is not changed.
        /// </summary>
        /// <param name="enumValue">The original value.</param>
        /// <param name="flags">The flag(s) to remove.</param>
        /// <returns>The value without the flags.</returns>
        public static T WithoutFlags<T>(this T enumValue, T flags) where T : struct, Enum => EnumHelper<T>.WithoutFlags(enumValue, flags);

        /// <summary>
        /// Returns the underlying value as <see cref="long"/>; works for all underlying types.
        /// </summary>
        /// <param name="enumValue">The enum value.</param>
        /// <returns>The value; ulong values above <see cref="long.MaxValue"/> wrap around.</returns>
        public static long ToLong<T>(this T enumValue) where T : struct, Enum => EnumHelper<T>.ToLong(enumValue);

        /// <summary>
        /// Returns the underlying value as <see cref="ulong"/>, intended for ulong-based enums.
        /// </summary>
        /// <param name="enumValue">The enum value.</param>
        /// <returns>The value; negative values of signed underlying types in two's complement.</returns>
        public static ulong ToUlong<T>(this T enumValue) where T : struct, Enum => EnumHelper<T>.ToUlong(enumValue);

        /// <summary>
        /// Parses a name or numeric value case-insensitively.
        /// </summary>
        /// <param name="value">The text to parse.</param>
        /// <returns>The parsed value. Numeric strings may yield undefined values.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="value"/> cannot be parsed.</exception>
        public static T ToEnum<T>(this string value) where T : Enum
        {
            return (T)Enum.Parse(typeof(T), value, true);
        }

        /// <summary>
        /// Parses a name or numeric value case-insensitively, returning a fallback on failure.
        /// </summary>
        /// <param name="value">The text to parse (may be null).</param>
        /// <param name="returnIfFailed">The value returned if parsing fails.</param>
        /// <returns>The parsed value or <paramref name="returnIfFailed"/>. Numeric strings may yield undefined values.</returns>
        public static T ToEnum<T>(this string value, T returnIfFailed) where T : struct, Enum
        {
            if (Enum.TryParse<T>(value, true, out T result))
            {
                return result;
            }
            else return returnIfFailed;
        }

        /// <summary>
        /// Parses a name or numeric value case-insensitively into a nullable enum.
        /// </summary>
        /// <remarks>Never returns null; use the overload with fallback to get null on failure.</remarks>
        /// <param name="value">The text to parse.</param>
        /// <returns>The parsed value.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="value"/> cannot be parsed.</exception>
        public static T? ToNullableEnum<T>(this string value) where T : struct, Enum
        {
            return (T?)Enum.Parse(typeof(T), value, true);
        }

        /// <summary>
        /// Parses a name or numeric value case-insensitively, returning a fallback (e.g. null) on failure.
        /// </summary>
        /// <param name="value">The text to parse (may be null).</param>
        /// <param name="returnIfFailed">The value returned if parsing fails.</param>
        /// <returns>The parsed value or <paramref name="returnIfFailed"/>.</returns>
        public static T? ToNullableEnum<T>(this string value, T? returnIfFailed) where T : struct, Enum
        {
            if (!typeof(T).IsEnum) throw new Exception("This method is only for Enums");

            if (Enum.TryParse<T>(value, true, out T result))
            {
                return result;
            }
            else return returnIfFailed;
        }

        /// <summary>
        /// Compares two enum values by their underlying values without boxing.
        /// </summary>
        /// <remarks>
        /// Extension syntax (<c>a.CompareTo(b)</c>) binds to the boxing instance method <see cref="Enum.CompareTo(object)"/>;
        /// call <c>EnumExtensions.CompareTo(a, b)</c> to use this method.
        /// </remarks>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>Negative if <paramref name="left"/> is less, zero if equal, positive if greater.</returns>
        public static int CompareTo<T>(this T left, T right) where T : struct, Enum => EnumHelper<T>.Compare(left, right);

        /// <summary>Checks whether both enum values are equal, without boxing.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True if the underlying values are equal.</returns>
        public static bool EqualTo<T>(this T left, T right) where T : struct, Enum => EnumHelper<T>.Compare(left, right) == 0;

        /// <summary>Checks whether <paramref name="left"/> is greater than <paramref name="right"/>, comparing underlying values without boxing.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True if <paramref name="left"/> is greater.</returns>
        public static bool GreaterThan<T>(this T left, T right) where T : struct, Enum => EnumHelper<T>.Compare(left, right) > 0;

        /// <summary>Checks whether <paramref name="left"/> is less than <paramref name="right"/>, comparing underlying values without boxing.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True if <paramref name="left"/> is less.</returns>
        public static bool LessThan<T>(this T left, T right) where T : struct, Enum => EnumHelper<T>.Compare(left, right) < 0;

        /// <summary>Checks whether <paramref name="left"/> is greater than or equal to <paramref name="right"/>, comparing underlying values without boxing.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True if <paramref name="left"/> is greater or equal.</returns>
        public static bool GreaterThanOrEqualTo<T>(this T left, T right) where T : struct, Enum => EnumHelper<T>.Compare(left, right) >= 0;

        /// <summary>Checks whether <paramref name="left"/> is less than or equal to <paramref name="right"/>, comparing underlying values without boxing.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True if <paramref name="left"/> is less or equal.</returns>
        public static bool LessThanOrEqualTo<T>(this T left, T right) where T : struct, Enum => EnumHelper<T>.Compare(left, right) <= 0;
    }
}
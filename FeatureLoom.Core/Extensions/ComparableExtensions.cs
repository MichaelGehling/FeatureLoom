using System;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Range limiting helpers for <see cref="IComparable{T}"/> values.
    /// </summary>
    public static class ComparableExtensions
    {
        /// <summary>
        /// Limits a value to the range [<paramref name="min"/>, <paramref name="max"/>].
        /// </summary>
        /// <remarks>Unlike <c>Math.Clamp</c>, no exception is thrown if <paramref name="min"/> is greater than <paramref name="max"/>; the lower bound wins.</remarks>
        /// <param name="value">The value; must not be null.</param>
        /// <param name="min">The lower bound.</param>
        /// <param name="max">The upper bound.</param>
        /// <returns><paramref name="min"/> if the value is not greater than it, <paramref name="max"/> if the value is not less than it, otherwise the value.</returns>
        public static T Clamp<T>(this T value, T min, T max) where T : IComparable<T>
        {
            if (value.CompareTo(min) <= 0) return min;
            if (value.CompareTo(max) >= 0) return max;
            return value;
        }

        /// <summary>
        /// Limits a value to be at least <paramref name="min"/>.
        /// </summary>
        /// <param name="value">The value; must not be null.</param>
        /// <param name="min">The lower bound.</param>
        /// <returns><paramref name="min"/> if the value is not greater than it, otherwise the value.</returns>
        public static T ClampLow<T>(this T value, T min) where T : IComparable<T>
        {
            if (value.CompareTo(min) <= 0) return min;
            return value;
        }

        /// <summary>
        /// Limits a value to be at most <paramref name="max"/>.
        /// </summary>
        /// <param name="value">The value; must not be null.</param>
        /// <param name="max">The upper bound.</param>
        /// <returns><paramref name="max"/> if the value is not less than it, otherwise the value.</returns>
        public static T ClampHigh<T>(this T value, T max) where T : IComparable<T>
        {
            if (value.CompareTo(max) >= 0) return max;
            return value;
        }
    }
}
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Helpers to replace null by empty values and to perform null-safe checks and calls.
    /// </summary>
    public static class NullHandlingExtensions
    {
        /// <summary>
        /// Returns the enumerable, or an empty enumerable if it is null.
        /// </summary>
        /// <param name="enumarable">The enumerable (may be null).</param>
        /// <returns>The enumerable or a shared empty enumerable.</returns>
        public static IEnumerable<T> EmptyIfNull<T>(this IEnumerable<T> enumarable)
        {
            return enumarable ?? Enumerable.Empty<T>();
        }

        /// <summary>
        /// Returns the enumerable, or an empty enumerable if it is null.
        /// </summary>
        /// <param name="enumarable">The enumerable (may be null).</param>
        /// <returns>The enumerable or a shared empty enumerable.</returns>
        public static IEnumerable EmptyIfNull(this IEnumerable enumarable)
        {
            return enumarable ?? Enumerable.Empty<object>();
        }

        /// <summary>
        /// Returns the array, or an empty array if it is null.
        /// </summary>
        /// <param name="array">The array (may be null).</param>
        /// <returns>The array or the shared <see cref="Array.Empty{T}"/> instance.</returns>
        public static T[] EmptyIfNull<T>(this T[] array)
        {
            return array ?? Array.Empty<T>();
        }

        /// <summary>
        /// Returns the collection, or an empty read-only collection if it is null.
        /// </summary>
        /// <param name="array">The collection (may be null).</param>
        /// <returns>The collection or the shared <see cref="Array.Empty{T}"/> instance, which does not support adding items.</returns>
        public static ICollection<T> EmptyIfNull<T>(this ICollection<T> array)
        {
            return array ?? Array.Empty<T>();
        }

        /// <summary>
        /// Returns the string, or an empty string if it is null.
        /// </summary>
        /// <param name="str">The string (may be null).</param>
        /// <returns>The string or <see cref="string.Empty"/>.</returns>
        public static string EmptyIfNull(this string str)
        {
            return str ?? "";
        }

        /// <summary>
        /// Returns the object, or a new instance created with the parameterless constructor if it is null.
        /// </summary>
        /// <param name="obj">The object (may be null).</param>
        /// <returns>The object or a new instance.</returns>
        public static T NewIfNull<T>(this T obj) where T : class, new()
        {
            return obj ?? new T();
        }

        /// <summary>
        /// Checks whether the string is null or empty. Whitespace is not considered empty.
        /// </summary>
        /// <param name="str">The string.</param>
        /// <returns>True if the string is null or empty.</returns>
        public static bool EmptyOrNull(this string str)
        {
            return str == null || str == "";
        }

        /// <summary>
        /// Checks whether the array is null or has no elements.
        /// </summary>
        /// <param name="array">The array.</param>
        /// <returns>True if the array is null or empty.</returns>
        public static bool EmptyOrNull<T>(this T[] array)
        {
            return array == null || array.Length == 0;
        }

        /// <summary>
        /// Checks whether the collection is null or has no elements.
        /// </summary>
        /// <param name="collection">The collection.</param>
        /// <returns>True if the collection is null or empty.</returns>
        public static bool EmptyOrNull<T>(this ICollection<T> collection)
        {
            return collection == null || collection.Count == 0;
        }

        /// <summary>
        /// Checks whether the enumerable is null or has no elements.
        /// </summary>
        /// <remarks>Starts an enumeration to check for a first element; for one-shot enumerables that element is consumed.</remarks>
        /// <param name="enumarable">The enumerable.</param>
        /// <returns>True if the enumerable is null or empty.</returns>
        public static bool EmptyOrNull<T>(this IEnumerable<T> enumarable)
        {
            return enumarable == null || !enumarable.Any();
        }

        /// <summary>
        /// Checks whether the enumerable is null or has no elements.
        /// </summary>
        /// <remarks>Starts an enumeration to check for a first element; for one-shot enumerables that element is consumed.</remarks>
        /// <param name="enumarable">The enumerable.</param>
        /// <returns>True if the enumerable is null or empty.</returns>
        public static bool EmptyOrNull(this IEnumerable enumarable)
        {
            return enumarable == null || !enumarable.Cast<object>().Any();
        }

        /// <summary>
        /// Adds the item to the collection if neither the item nor the collection is null.
        /// </summary>
        /// <param name="list">The collection (may be null).</param>
        /// <param name="item">The item (may be null).</param>
        public static void AddIfNotNull<T>(this ICollection<T> list, T item) where T : class
        {
            if (item != null) list?.Add(item);
        }

        /// <summary>
        /// Invokes the action with the item if neither the item nor the action is null.
        /// </summary>
        /// <param name="action">The action (may be null).</param>
        /// <param name="item">The item (may be null).</param>
        public static void InvokeIfNotNull<T>(this Action<T> action, T item) where T : class
        {
            if (item != null) action?.Invoke(item);
        }

        /// <summary>
        /// Returns the element at the index, or null if the index is out of range.
        /// </summary>
        /// <param name="list">The list; must not be null.</param>
        /// <param name="index">The index.</param>
        /// <returns>The element or null.</returns>
        public static T ItemOrNull<T>(this IList<T> list, int index) where T : class
        {
            if (index >= 0 && index < list.Count) return list[index];
            else return null;
        }
    }
}
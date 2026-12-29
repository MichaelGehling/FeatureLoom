using System.Collections.Generic;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Polyfills for BCL members missing in .NET Standard 2.0. The members only exist in the netstandard2.0 build;
    /// on other targets the equivalent BCL members are used.
    /// </summary>
    public static class NetStandardCompatibilityExtensions
    {

#if NETSTANDARD2_0
        /// <summary>
        /// Adds the key and value if the key does not exist yet.
        /// </summary>
        /// <param name="dict">The dictionary.</param>
        /// <param name="key">The key.</param>
        /// <param name="value">The value.</param>
        /// <returns>True if the entry was added; false if the key already existed.</returns>
        public static bool TryAdd<K, V>(this Dictionary<K, V> dict, K key, V value)
        {
            if (!dict.ContainsKey(key))
            {
                dict.Add(key, value);
                return true;
            }
            else return false;
        }

        /// <summary>
        /// Removes and returns the oldest item if the queue is not empty.
        /// </summary>
        /// <param name="queue">The queue.</param>
        /// <param name="item">The dequeued item, or default if the queue was empty.</param>
        /// <returns>True if an item was dequeued.</returns>
        public static bool TryDequeue<T>(this Queue<T> queue, out T item)
        {
            if (queue.Count > 0)
            {
                item = queue.Dequeue();
                return true;
            }
            else
            {
                item = default;
                return false;
            }
        }

        /// <summary>
        /// Splits the string at the separator into at most <paramref name="count"/> parts; the last part contains the unsplit remainder.
        /// </summary>
        /// <param name="str">The string to split.</param>
        /// <param name="seperator">The separator character.</param>
        /// <param name="count">The maximum number of parts.</param>
        /// <returns>The parts.</returns>
        public static string[] Split(this string str, char seperator, int count)
        {
            return str.Split(seperator.ToSingleEntryArray(), count);
        }
#endif
    }
}
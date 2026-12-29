using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using System.Linq;
using System.Collections;
using FeatureLoom.Collections;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Helpers for enumerables, lists and arrays.
    /// </summary>
    public static class CollectionExtensions
    {
        /// <summary>
        /// Checks whether all items of a non-generic enumerable satisfy a condition.
        /// </summary>
        /// <param name="items">The items to check.</param>
        /// <param name="check">The condition.</param>
        /// <returns>True if all items satisfy the condition or there are no items.</returns>
        public static bool All(this IEnumerable items, Func<object, bool> check)
        {
            foreach(object item in items)
            {
                if (!check(item)) return false;
            }
            return true;
        }

        /// <summary>
        /// Lazily projects the items of a non-generic enumerable.
        /// </summary>
        /// <param name="source">The items to project.</param>
        /// <param name="selector">The projection.</param>
        /// <returns>A lazily evaluated sequence of projected items.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> or <paramref name="selector"/> is null (thrown immediately).</exception>
        public static IEnumerable<T> Select<T>(this IEnumerable source, Func<object, T> selector)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (selector == null) throw new ArgumentNullException(nameof(selector));

            return SelectIterator(source, selector);
        }

        private static IEnumerable<T> SelectIterator<T>(IEnumerable source, Func<object, T> selector)
        {
            foreach (var item in source)
            {
                yield return selector(item);
            }
        }

        /// <summary>
        /// Lazily skips the first <paramref name="count"/> items of a non-generic enumerable.
        /// </summary>
        /// <param name="source">The items.</param>
        /// <param name="count">The number of items to skip.</param>
        /// <returns>A lazily evaluated sequence of the remaining items.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is null (thrown immediately).</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative (thrown immediately).</exception>
        public static IEnumerable Skip(this IEnumerable source, int count)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");

            return SkipIterator(source, count);
        }

        private static IEnumerable SkipIterator(IEnumerable source, int count)
        {
            var enumerator = source.GetEnumerator();
            try
            {
                // Skip the specified number of elements
                while (count > 0 && enumerator.MoveNext())
                {
                    count--;
                }

                // Yield the remaining elements
                while (enumerator.MoveNext())
                {
                    yield return enumerator.Current;
                }
            }
            finally
            {
                if (enumerator is IDisposable disposable)
                    disposable.Dispose();
            }
        }

        /// <summary>
        /// Returns a generic enumerator for an array.
        /// </summary>
        /// <param name="array">The array.</param>
        /// <returns>An enumerator over the array's elements.</returns>
        public static IEnumerator<T> GetEnumerator<T>(this T[] array) => ((IEnumerable<T>)array).GetEnumerator();

        /// <summary>
        /// Wraps the enumerable as a read-only <see cref="ICollection{T}"/>. The enumerable is materialized on first access.
        /// </summary>
        /// <param name="enumerable">The enumerable to wrap.</param>
        /// <returns>A read-only collection.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="enumerable"/> is null.</exception>
        public static ICollection<T> ToCollection<T>(this IEnumerable<T> enumerable) => new EnumerableAsCollection<T>(enumerable);

        /// <summary>
        /// Removes all elements matching the predicate from the list.
        /// </summary>
        /// <remarks>The list is traversed from the end, so the predicate is invoked in reverse order.</remarks>
        /// <param name="list">The list to modify.</param>
        /// <param name="predicate">Returns true for elements to remove.</param>
        /// <returns>The number of removed elements.</returns>
        public static int RemoveWhere<T>(this IList<T> list, Predicate<T> predicate)
        {
            int numRemoved = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (predicate(list[i]))
                {
                    list.RemoveAt(i);
                    numRemoved++;
                }
            }
            return numRemoved;
        }

        /// <summary>
        /// Creates a new array containing only the given item.
        /// </summary>
        /// <param name="item">The item (may be null).</param>
        /// <returns>A new array of length 1.</returns>
        public static T[] ToSingleEntryArray<T>(this T item)
        {
            return new T[] { item };
        }

        /// <summary>
        /// Finds the position of the first element equal to <paramref name="elementToFind"/>, using <see cref="EqualityComparer{T}.Default"/>.
        /// </summary>
        /// <param name="self">The elements to search.</param>
        /// <param name="elementToFind">The element to find (may be null).</param>
        /// <returns>The zero-based position of the first match, or -1 if not found.</returns>
        public static int IndexOf<T, TEnum>(this TEnum self, T elementToFind) where TEnum : IEnumerable<T>
        {
            var comparer = EqualityComparer<T>.Default;
            int i = 0;
            foreach (T element in self)
            {
                if (comparer.Equals(element, elementToFind)) return i;
                i++;
            }
            return -1;
        }

        /// <summary>
        /// Checks whether an element equal to <paramref name="elementToFind"/> exists, using <see cref="EqualityComparer{T}.Default"/>.
        /// </summary>
        /// <param name="self">The elements to search.</param>
        /// <param name="elementToFind">The element to find (may be null).</param>
        /// <returns>True if a matching element exists.</returns>
        public static bool Contains<T, TEnum>(this TEnum self, T elementToFind) where TEnum : IEnumerable<T>
        {
            var comparer = EqualityComparer<T>.Default;
            foreach (T element in self)
            {
                if (comparer.Equals(element, elementToFind)) return true;
            }
            return false;
        }

        /// <summary>
        /// Checks whether an element equal to <paramref name="elementToFind"/> exists, using <see cref="EqualityComparer{T}.Default"/>
        /// and index access instead of an enumerator.
        /// </summary>
        /// <param name="self">The elements to search.</param>
        /// <param name="elementToFind">The element to find (may be null).</param>
        /// <returns>True if a matching element exists.</returns>
        public static bool Contains<T>(this IReadOnlyList<T> self, T elementToFind)
        {
            var comparer = EqualityComparer<T>.Default;
            for(int i = 0; i < self.Count; i++) if (comparer.Equals(self[i], elementToFind)) return true;
            return false;
        }

        /// <summary>
        /// Copies the elements of a read-only list into a new array.
        /// </summary>
        /// <param name="self">The list to copy.</param>
        /// <returns>A new array with all elements.</returns>
        public static T[] ToArray<T>(this IReadOnlyList<T> self)
        {
            var array = new T[self.Count];            
            for(int i = 0; i< array.Length; i++)
            {
                array[i] = self[i];
            }
            return array;
        }

        /// <summary>
        /// Concatenates the string representations of all non-null items.
        /// </summary>
        /// <param name="collection">The items. Null results in an empty string.</param>
        /// <param name="delimiter">Inserted between items; null or empty for no delimiter. Null items are skipped without delimiter.</param>
        /// <returns>The concatenated string.</returns>
        public static string AllItemsToString<T>(this IEnumerable<T> collection, string delimiter = null)
        {
            // Checked for null only: an emptiness check would enumerate the collection twice.
            if (collection == null) return "";
            StringBuilder sb = new StringBuilder();
            bool isFirst = true;
            foreach (var item in collection)
            {
                if (item == null) continue;
                if (!isFirst && delimiter != null) sb.Append(delimiter);
                else isFirst = false;
                sb.Append(item.ToString());
            }
            return sb.ToString();
        }

        /// <summary>
        /// Concatenates the string representations of all non-null items.
        /// </summary>
        /// <remarks>The type arguments cannot be inferred and must be specified explicitly.</remarks>
        /// <param name="collection">The items. Null results in an empty string.</param>
        /// <param name="delimiter">Inserted between items; null or empty for no delimiter. Null items are skipped without delimiter.</param>
        /// <returns>The concatenated string.</returns>
        public static string AllItemsToString<T, TEnum>(this TEnum collection, string delimiter = null) where TEnum : IEnumerable<T>
        {
            // Checked for null only: an emptiness check would enumerate the collection twice.
            if (collection == null) return "";
            StringBuilder sb = new StringBuilder();
            bool isFirst = true;
            foreach (var item in collection)
            {
                if (item == null) continue;
                if (!isFirst && delimiter != null) sb.Append(delimiter);
                else isFirst = false;
                sb.Append(item.ToString());
            }
            return sb.ToString();
        }

        /// <summary>
        /// Copies up to <paramref name="count"/> items from the source into an array. Copying stops early if the source has fewer items.
        /// </summary>
        /// <param name="source">The items to copy.</param>
        /// <param name="targetArray">The target array.</param>
        /// <param name="count">The maximum number of items to copy.</param>
        /// <param name="targetOffset">The index in <paramref name="targetArray"/> where copying starts.</param>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> or <paramref name="targetArray"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="targetOffset"/> or <paramref name="count"/> does not fit into <paramref name="targetArray"/>.</exception>
        public static void CopyToArray<T>(this IEnumerable<T> source, T[] targetArray, int count, int targetOffset = 0)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (targetArray == null) throw new ArgumentNullException(nameof(targetArray));
            if (targetOffset < 0 || targetOffset > targetArray.Length) throw new ArgumentOutOfRangeException(nameof(targetOffset));
            if (count < 0 || count > targetArray.Length - targetOffset) throw new ArgumentOutOfRangeException(nameof(count));

            using (var enumerator = source.GetEnumerator())
            {
                int i = 0;
                while (i < count && enumerator.MoveNext())
                {
                    targetArray[targetOffset + i++] = enumerator.Current;
                }
            }
        }

        /// <summary>
        /// Creates a copy of the array with an element appended.
        /// </summary>
        /// <param name="array">The source array; it is not modified.</param>
        /// <param name="newElement">The element to append.</param>
        /// <returns>A new array.</returns>
        public static T[] AddToCopy<T>(this T[] array, T newElement)
        {
            T[] newArray = new T[array.Length + 1];
            Array.Copy(array, newArray, array.Length);
            newArray[newArray.Length - 1] = newElement;
            return newArray;
        }

        /// <summary>
        /// Creates a copy of the array without the first occurrence of an element.
        /// </summary>
        /// <param name="array">The source array; it is not modified.</param>
        /// <param name="elementToRemove">The element to remove.</param>
        /// <returns>A new array; an unchanged copy if the element was not found.</returns>
        public static T[] RemoveFromCopy<T>(this T[] array, T elementToRemove)
        {
            int index = array.IndexOf(elementToRemove);
            if (index == -1) return array.ToArray();
            return RemoveIndexFromCopy(array, index);
        }

        /// <summary>
        /// Creates a copy of the array without the element at the given index.
        /// </summary>
        /// <param name="array">The source array; it is not modified.</param>
        /// <param name="indexToRemove">The index of the element to remove.</param>
        /// <returns>A new array; an unchanged copy if the index is out of range.</returns>
        public static T[] RemoveIndexFromCopy<T>(this T[] array, int indexToRemove)
        {
            if (indexToRemove < 0 || indexToRemove >= array.Length) return array.ToArray();
            T[] newArray = new T[array.Length - 1];
            if (indexToRemove > 0) Array.Copy(array, 0, newArray, 0, indexToRemove);
            if (indexToRemove+1 < array.Length) Array.Copy(array, indexToRemove+1, newArray, indexToRemove, array.Length-indexToRemove-1);
            return newArray;
        }


        /// <summary>
        /// Starts an asynchronous action for every item concurrently and returns a task that completes when all actions completed.
        /// </summary>
        /// <remarks>The type arguments usually cannot be inferred and must be specified explicitly.</remarks>
        /// <param name="items">The items. Null results in a completed task.</param>
        /// <param name="asyncAction">The action started for each item.</param>
        /// <returns>A task completing when all started actions completed.</returns>
        public static Task ForeachAsync<T, TEnum>(this TEnum items, Func<T, Task> asyncAction) where TEnum : IEnumerable<T>
        {
            // Checked for null only: an emptiness check would enumerate the items twice.
            if (items == null) return Task.CompletedTask;

            List<Task> tasks = new List<Task>();
            foreach (var item in items)
            {
                tasks.Add(asyncAction(item));
            }
            if (tasks.Count == 0) return Task.CompletedTask;
            return Task.WhenAll(tasks);
        }

        /// <summary>
        /// Finds the first item matching the predicate.
        /// </summary>
        /// <param name="items">The items to search.</param>
        /// <param name="predicate">The condition.</param>
        /// <param name="item">The first matching item, or default if none matched.</param>
        /// <returns>True if a matching item was found.</returns>
        public static bool TryFindFirst<T, TEnum>(this TEnum items, Func<T, bool> predicate, out T item) where TEnum : IEnumerable<T>
        {
            item = default;
            foreach(var itemToCheck in items)
            {
                if (predicate(itemToCheck))
                {
                    item = itemToCheck;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Finds the first item matching the predicate.
        /// </summary>
        /// <param name="items">The items to search.</param>
        /// <param name="predicate">The condition.</param>
        /// <param name="item">The first matching item, or default if none matched.</param>
        /// <returns>True if a matching item was found.</returns>
        public static bool TryFindFirst<T>(this IEnumerable<T> items, Func<T, bool> predicate, out T item)
        {
            item = default;
            foreach (var itemToCheck in items)
            {
                if (predicate(itemToCheck))
                {
                    item = itemToCheck;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Replaces list elements matching the predicate with <paramref name="item"/>.
        /// </summary>
        /// <param name="list">The list to modify.</param>
        /// <param name="item">The replacement.</param>
        /// <param name="predicate">Returns true for elements to replace.</param>
        /// <param name="replaceOnlyFirst">If true, only the first matching element is replaced.</param>
        /// <returns>True if at least one element was replaced.</returns>
        public static bool Replace<T>(this IList<T> list, T item, Predicate<T> predicate, bool replaceOnlyFirst = false)
        {
            bool replaced = false;
            for(int i=0; i < list.Count; i++)
            {
                if (predicate(list[i]))
                {
                    list[i] = item;
                    replaced = true;
                }

                if (replaced && replaceOnlyFirst) break;
            }
            return replaced;
        }

        /// <summary>
        /// Tries to convert all items to <typeparamref name="T2"/>, by cast or via <see cref="OtherExtensions.TryConvertTo{TIN, TOUT}(TIN, out TOUT, IFormatProvider)"/>.
        /// </summary>
        /// <remarks>
        /// The type arguments must be specified explicitly. Non-collection sources are enumerated twice (count and conversion).
        /// On failure, <paramref name="convertedItems"/> contains the items converted so far followed by default values.
        /// </remarks>
        /// <param name="items">The items to convert.</param>
        /// <param name="convertedItems">The converted items.</param>
        /// <returns>True if all items could be converted.</returns>
        public static bool TryConvertAll<T1,T2,TEnum>(this TEnum items, out T2[] convertedItems) where T1 : IConvertible where TEnum : IEnumerable<T1>
        {
            convertedItems = new T2[items.Count()];
            int i = 0;
            foreach(var item in items)
            {
                if (item is T2 casted) convertedItems[i++] = casted;
                else if (item.TryConvertTo(out T2 converted)) convertedItems[i++] = converted;
                else return false;
            }
            return true;                
        }

        /// <summary>
        /// Tries to convert all items of a non-generic enumerable to <typeparamref name="T"/>, by cast or, for <see cref="IConvertible"/> items,
        /// via <see cref="OtherExtensions.TryConvertTo{TIN, TOUT}(TIN, out TOUT, IFormatProvider)"/>.
        /// </summary>
        /// <param name="items">The items to convert.</param>
        /// <param name="convertedItems">The converted items, or null if any item could not be converted.</param>
        /// <returns>True if all items could be converted.</returns>
        public static bool TryConvertAll<T, TEnum>(this TEnum items, out T[] convertedItems) where TEnum : IEnumerable
        {
            List<T> convertedList = new List<T>();
            convertedItems = null;
            foreach (var item in items)
            {
                if (item is T casted) convertedList.Add(casted);
                else if (item is IConvertible convertible && convertible.TryConvertTo(out T converted)) convertedList.Add(converted);
                else return false;
            }
            convertedItems = convertedList.ToArray();
            return true;
        }

        /// <summary>
        /// Copies the items of a non-generic enumerable into a new object array.
        /// </summary>
        /// <param name="items">The items.</param>
        /// <returns>A new array with all items.</returns>
        public static object[] ToArray(this IEnumerable items)
        {
            List<object> convertedList = new List<object>();
            foreach (var item in items)
            {
                convertedList.Add(item);
            }
            return convertedList.ToArray();            
        }


        /// <summary>
        /// Outputs the first element of the list.
        /// </summary>
        /// <param name="list">The list (may be null).</param>
        /// <param name="item0">The first element, or default on failure.</param>
        /// <returns>True if the list contains at least one element.</returns>
        public static bool TryElementsOut<T>(this IList<T> list, out T item0)
        {
            item0 = default;
            if (list.EmptyOrNull() || list.Count < 1) return false;
            item0 = list[0];
            return true;
        }

        /// <summary>
        /// Outputs the first two elements of the list.
        /// </summary>
        /// <param name="list">The list (may be null).</param>
        /// <param name="item0">The first element, or default on failure.</param>
        /// <param name="item1">The second element, or default on failure.</param>
        /// <returns>True if the list contains at least two elements.</returns>
        public static bool TryElementsOut<T>(this IList<T> list, out T item0, out T item1)
        {
            item0 = default;
            item1 = default;
            if (list.EmptyOrNull() || list.Count < 2) return false;
            item0 = list[0];
            item1 = list[1];
            return true;
        }

        /// <summary>
        /// Outputs the first three elements of the list.
        /// </summary>
        /// <param name="list">The list (may be null).</param>
        /// <param name="item0">The first element, or default on failure.</param>
        /// <param name="item1">The second element, or default on failure.</param>
        /// <param name="item2">The third element, or default on failure.</param>
        /// <returns>True if the list contains at least three elements.</returns>
        public static bool TryElementsOut<T>(this IList<T> list, out T item0, out T item1, out T item2)
        {
            item0 = default;
            item1 = default;
            item2 = default;
            if (list.EmptyOrNull() || list.Count < 3) return false;
            item0 = list[0];
            item1 = list[1];
            item2 = list[2];
            return true;
        }

        /// <summary>
        /// Outputs the first four elements of the list.
        /// </summary>
        /// <param name="list">The list (may be null).</param>
        /// <param name="item0">The first element, or default on failure.</param>
        /// <param name="item1">The second element, or default on failure.</param>
        /// <param name="item2">The third element, or default on failure.</param>
        /// <param name="item3">The fourth element, or default on failure.</param>
        /// <returns>True if the list contains at least four elements.</returns>
        public static bool TryElementsOut<T>(this IList<T> list, out T item0, out T item1, out T item2, out T item3)
        {
            item0 = default;
            item1 = default;
            item2 = default;
            item3 = default;
            if (list.EmptyOrNull() || list.Count < 4) return false;
            item0 = list[0];
            item1 = list[1];
            item2 = list[2];
            item3 = list[3];
            return true;
        }
#if NETSTANDARD2_0
        /// <summary>
        /// Pops the top element if the stack is not empty (polyfill for the method available since .NET Standard 2.1).
        /// </summary>
        /// <param name="stack">The stack.</param>
        /// <param name="value">The popped element, or default if the stack was empty.</param>
        /// <returns>True if an element was popped.</returns>
        public static bool TryPop<T>(this Stack<T> stack, out T value)
        {
            value = default;
            if (stack.Count == 0) return false;
            value = stack.Pop();
            return true;
        }

        /// <summary>
        /// Returns the top element without removing it, if the stack is not empty (polyfill for the method available since .NET Standard 2.1).
        /// </summary>
        /// <param name="stack">The stack.</param>
        /// <param name="value">The top element, or default if the stack is empty.</param>
        /// <returns>True if the stack is not empty.</returns>
        public static bool TryPeek<T>(this Stack<T> stack, out T value)
        {
            value = default;
            if (stack.Count == 0) return false;
            value = stack.Peek();
            return true;
        }
#endif

    }
}
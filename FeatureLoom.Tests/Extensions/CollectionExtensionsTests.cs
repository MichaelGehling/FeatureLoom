using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Extensions
{
    public class CollectionExtensionsTests
    {
        [Theory]
        [InlineData(0, new[] { 2, 3, 4 })]
        [InlineData(1, new[] { 1, 3, 4 })]
        [InlineData(2, new[] { 1, 2, 4 })]
        [InlineData(3, new[] { 1, 2, 3 })]
        public void RemoveIndexFromCopyKeepsOrderOfRemainingElements(int index, int[] expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var source = new[] { 1, 2, 3, 4 };
            var result = source.RemoveIndexFromCopy(index);

            Assert.Equal(expected, result);
            Assert.Equal(new[] { 1, 2, 3, 4 }, source);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(4)]
        public void RemoveIndexFromCopyReturnsUnchangedCopyForInvalidIndex(int index)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var source = new[] { 1, 2, 3, 4 };
            var result = source.RemoveIndexFromCopy(index);

            Assert.Equal(source, result);
            Assert.NotSame(source, result);
        }

        [Fact]
        public void RemoveFromCopyRemovesMiddleElement()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var result = new[] { "a", "b", "c" }.RemoveFromCopy("b");

            Assert.Equal(new[] { "a", "c" }, result);
        }

        [Fact]
        public void CopyToArrayCopiesIntoOffset()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var target = new int[5];
            new[] { 1, 2, 3 }.CopyToArray(target, 3, 2);

            Assert.Equal(new[] { 0, 0, 1, 2, 3 }, target);
        }

        [Fact]
        public void CopyToArrayCopiesOnlyAvailableItems()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var target = new int[4];
            new[] { 1, 2 }.CopyToArray(target, 4);

            Assert.Equal(new[] { 1, 2, 0, 0 }, target);
        }

        [Theory]
        [InlineData(4, 2)] // count does not fit behind the offset
        [InlineData(-1, 0)]
        [InlineData(6, 0)]
        public void CopyToArrayRejectsCountThatDoesNotFit(int count, int offset)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var target = new int[5];
            Assert.Throws<ArgumentOutOfRangeException>(() => new[] { 1, 2, 3, 4, 5, 6 }.CopyToArray(target, count, offset));
            Assert.Equal(new int[5], target);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(6)]
        public void CopyToArrayRejectsInvalidOffset(int offset)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var target = new int[5];
            Assert.Throws<ArgumentOutOfRangeException>(() => new[] { 1 }.CopyToArray(target, 0, offset));
        }

        [Fact]
        public void CopyToArrayRejectsNullArguments()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentNullException>(() => ((int[])null).CopyToArray(new int[1], 1));
            Assert.Throws<ArgumentNullException>(() => new[] { 1 }.CopyToArray(null, 1));
        }

        [Fact]
        public void NonGenericAllSelectSkipAndToArrayWork()
        {
            using var testContext = TestHelper.PrepareTestContext();

            IEnumerable items = new ArrayList { 1, 2, 3 };

            Assert.True(items.All(o => (int)o > 0));
            Assert.False(items.All(o => (int)o > 1));
            Assert.True(new ArrayList().All(o => false));
            Assert.Equal(new[] { 2, 4, 6 }, items.Select(o => (int)o * 2));
            Assert.Equal(new object[] { 2, 3 }, items.Skip(1).Cast<object>());
            Assert.Empty(items.Skip(5).Cast<object>());
            Assert.Equal(new object[] { 1, 2, 3 }, items.Skip(0).Cast<object>());
            Assert.Equal(new object[] { 1, 2, 3 }, items.ToArray());
            Assert.Empty(new ArrayList().ToArray());
        }

        [Fact]
        public void NonGenericSelectAndSkipValidateEagerly()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Throws<ArgumentNullException>(() => ((IEnumerable)null).Select(o => o));
            Assert.Throws<ArgumentNullException>(() => new ArrayList().Select<object>(null));
            Assert.Throws<ArgumentNullException>(() => ((IEnumerable)null).Skip(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayList().Skip(-1));
        }

        [Fact]
        public void GetEnumeratorReturnsGenericArrayEnumerator()
        {
            using var testContext = TestHelper.PrepareTestContext();

            using IEnumerator<int> enumerator = CollectionExtensions.GetEnumerator(new[] { 1, 2 });
            Assert.True(enumerator.MoveNext());
            Assert.Equal(1, enumerator.Current);
            Assert.True(enumerator.MoveNext());
            Assert.Equal(2, enumerator.Current);
            Assert.False(enumerator.MoveNext());
        }

        [Fact]
        public void ToCollectionWrapsEnumerable()
        {
            using var testContext = TestHelper.PrepareTestContext();

            ICollection<int> collection = Enumerable.Range(1, 3).ToCollection();

            Assert.Equal(3, collection.Count);
            Assert.True(collection.Contains(2));
            Assert.True(collection.IsReadOnly);
            Assert.Equal(new[] { 1, 2, 3 }, collection);
        }

        [Fact]
        public void RemoveWhereRemovesAllMatches()
        {
            using var testContext = TestHelper.PrepareTestContext();

            IList<int> list = new List<int> { 1, 2, 3, 4, 5, 6 };

            Assert.Equal(3, list.RemoveWhere(i => i % 2 == 0));
            Assert.Equal(new[] { 1, 3, 5 }, list);
            Assert.Equal(0, list.RemoveWhere(i => i > 10));
            Assert.Equal(new[] { 1, 3, 5 }, list);
        }

        [Fact]
        public void ToSingleEntryArrayWrapsItem()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal(new[] { "a" }, "a".ToSingleEntryArray());
            Assert.Equal(new string[] { null }, ((string)null).ToSingleEntryArray());
        }

        [Theory]
        [InlineData(1, 0)]
        [InlineData(3, 2)]
        [InlineData(2, 1)]
        [InlineData(9, -1)]
        public void IndexOfAndContainsFindElements(int element, int expectedIndex)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var array = new[] { 1, 2, 3, 2 };
            IReadOnlyList<int> readOnlyList = array;

            Assert.Equal(expectedIndex, array.IndexOf(element));
            Assert.Equal(expectedIndex >= 0, array.Contains(element));
            Assert.Equal(expectedIndex >= 0, CollectionExtensions.Contains(readOnlyList, element));
        }

        [Fact]
        public void IndexOfAndContainsHandleNull()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var array = new[] { "a", null, "b" };
            IReadOnlyList<string> readOnlyList = array;

            Assert.Equal(1, array.IndexOf((string)null));
            Assert.True(array.Contains((string)null));
            Assert.True(CollectionExtensions.Contains(readOnlyList, null));
            Assert.False(CollectionExtensions.Contains(readOnlyList, "c"));
        }

#if NET
        [Fact]
        public void IndexOfAndContainsDoNotBoxEachElement()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // Regression: object.Equals boxed both values for every compared element.
            var array = Enumerable.ToArray(Enumerable.Range(0, 1000));
            IReadOnlyList<int> readOnlyList = array;
            array.IndexOf(999);
            array.Contains(999);
            CollectionExtensions.Contains(readOnlyList, 999);

            long before = GC.GetAllocatedBytesForCurrentThread();
            array.IndexOf(999);
            array.Contains(999);
            CollectionExtensions.Contains(readOnlyList, 999);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Only the array enumerators may be allocated.
            Assert.True(allocated < 1000, $"Allocated {allocated} bytes");
        }
#endif

        [Fact]
        public void ToArrayCopiesReadOnlyList()
        {
            using var testContext = TestHelper.PrepareTestContext();

            IReadOnlyList<int> list = new List<int> { 1, 2, 3 };
            var result = CollectionExtensions.ToArray(list);

            Assert.Equal(new[] { 1, 2, 3 }, result);
            Assert.Empty(CollectionExtensions.ToArray((IReadOnlyList<int>)new List<int>()));
        }

        [Theory]
        [InlineData(null, "abc")]
        [InlineData(",", "a,b,c")]
        [InlineData("", "abc")]
        public void AllItemsToStringJoinsItemsAndSkipsNull(string delimiter, string expected)
        {
            using var testContext = TestHelper.PrepareTestContext();

            var items = new[] { "a", null, "b", "c" };

            Assert.Equal(expected, items.AllItemsToString(delimiter));
            Assert.Equal(expected, items.AllItemsToString<string, string[]>(delimiter));
        }

        [Fact]
        public void AllItemsToStringHandlesNullAndEmpty()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.Equal("", ((IEnumerable<int>)null).AllItemsToString(","));
            Assert.Equal("", new int[0].AllItemsToString(","));
            Assert.Equal("", ((int[])null).AllItemsToString<int, int[]>(","));
            Assert.Equal("", new string[] { null }.AllItemsToString(","));
            Assert.Equal("1;2", new[] { 1, 2 }.AllItemsToString(";"));
        }

        [Fact]
        public void AllItemsToStringEnumeratesOnlyOnce()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // Regression: the emptiness check enumerated the source a second time.
            Assert.Equal("1,2", new OneShotEnumerable<int>(1, 2).AllItemsToString(","));
            Assert.Equal("1,2", new OneShotEnumerable<int>(1, 2).AllItemsToString<int, OneShotEnumerable<int>>(","));
        }

        [Fact]
        public void AddToCopyAppendsElement()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var source = new[] { 1, 2 };
            var result = source.AddToCopy(3);

            Assert.Equal(new[] { 1, 2, 3 }, result);
            Assert.Equal(new[] { 1, 2 }, source);
            Assert.Equal(new[] { 7 }, new int[0].AddToCopy(7));
        }

        [Fact]
        public void RemoveFromCopyRemovesOnlyFirstOccurrenceOrCopies()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var source = new[] { "a", "b", "a" };

            Assert.Equal(new[] { "b", "a" }, source.RemoveFromCopy("a"));
            var unchanged = source.RemoveFromCopy("x");
            Assert.Equal(source, unchanged);
            Assert.NotSame(source, unchanged);
            Assert.Empty(new[] { "a" }.RemoveFromCopy("a"));
        }

        [Fact]
        public async Task ForeachAsyncRunsActionForAllItems()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var results = new System.Collections.Concurrent.ConcurrentBag<int>();
            await new[] { 1, 2, 3 }.ForeachAsync<int, int[]>(async i => { await Task.Yield(); results.Add(i); });

            Assert.Equal(new[] { 1, 2, 3 }, results.OrderBy(i => i));
            Assert.True(((int[])null).ForeachAsync<int, int[]>(i => throw new InvalidOperationException()).IsCompleted);
            Assert.True(new int[0].ForeachAsync<int, int[]>(i => throw new InvalidOperationException()).IsCompleted);
        }

        [Fact]
        public async Task ForeachAsyncEnumeratesOnlyOnce()
        {
            using var testContext = TestHelper.PrepareTestContext();

            // Regression: the emptiness check enumerated the source a second time.
            int sum = 0;
            await new OneShotEnumerable<int>(1, 2).ForeachAsync<int, OneShotEnumerable<int>>(i => { sum += i; return Task.CompletedTask; });

            Assert.Equal(3, sum);
        }

        [Fact]
        public void TryFindFirstFindsFirstMatch()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var items = new[] { 1, 2, 3, 4 };
            IEnumerable<int> enumerable = items;

            Assert.True(items.TryFindFirst((int i) => i > 2, out int found));
            Assert.Equal(3, found);
            Assert.False(items.TryFindFirst((int i) => i > 5, out found));
            Assert.Equal(0, found);

            Assert.True(enumerable.TryFindFirst(i => i % 2 == 0, out found));
            Assert.Equal(2, found);
            Assert.False(enumerable.TryFindFirst(i => i > 5, out found));
            Assert.Equal(0, found);
        }

        [Fact]
        public void ReplaceReplacesMatches()
        {
            using var testContext = TestHelper.PrepareTestContext();

            IList<int> list = new List<int> { 1, 2, 1, 2 };

            Assert.True(list.Replace(9, i => i == 2, replaceOnlyFirst: true));
            Assert.Equal(new[] { 1, 9, 1, 2 }, list);
            Assert.True(list.Replace(0, i => i == 1));
            Assert.Equal(new[] { 0, 9, 0, 2 }, list);
            Assert.False(list.Replace(5, i => i == 7));
        }

        [Fact]
        public void TryConvertAllConvertibleConvertsItems()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True(new[] { 1, 2 }.TryConvertAll<int, long, int[]>(out long[] longs));
            Assert.Equal(new long[] { 1, 2 }, longs);
            Assert.True(new[] { "1", "2" }.TryConvertAll<string, int, string[]>(out int[] ints));
            Assert.Equal(new[] { 1, 2 }, ints);
            Assert.False(new[] { "1", "x" }.TryConvertAll<string, int, string[]>(out ints));
        }

        [Fact]
        public void TryConvertAllNonGenericConvertsItems()
        {
            using var testContext = TestHelper.PrepareTestContext();

            Assert.True(new ArrayList { 1, "2", 3L }.TryConvertAll<int, ArrayList>(out int[] ints));
            Assert.Equal(new[] { 1, 2, 3 }, ints);
            Assert.False(new ArrayList { 1, new object() }.TryConvertAll<int, ArrayList>(out ints));
            Assert.Null(ints);
        }

        [Fact]
        public void TryElementsOutReturnsLeadingElements()
        {
            using var testContext = TestHelper.PrepareTestContext();

            IList<int> list = new[] { 1, 2, 3, 4 };

            Assert.True(list.TryElementsOut(out int a));
            Assert.Equal(1, a);
            Assert.True(list.TryElementsOut(out a, out int b));
            Assert.Equal((1, 2), (a, b));
            Assert.True(list.TryElementsOut(out a, out b, out int c));
            Assert.Equal((1, 2, 3), (a, b, c));
            Assert.True(list.TryElementsOut(out a, out b, out c, out int d));
            Assert.Equal((1, 2, 3, 4), (a, b, c, d));
        }

        [Fact]
        public void TryElementsOutFailsForTooShortOrNullList()
        {
            using var testContext = TestHelper.PrepareTestContext();

            IList<int> list = new[] { 1, 2, 3 };

            Assert.False(((IList<int>)null).TryElementsOut(out int a));
            Assert.False(new int[0].TryElementsOut(out a));
            Assert.False(new[] { 1 }.TryElementsOut(out a, out int b));
            Assert.Equal((0, 0), (a, b));
            Assert.False(new[] { 1, 2 }.TryElementsOut(out a, out b, out int c));
            Assert.False(list.TryElementsOut(out a, out b, out c, out int d));
            Assert.Equal((0, 0, 0, 0), (a, b, c, d));
        }

#if CORE_NETSTANDARD2_0
        [Fact]
        public void TryPopAndTryPeekNetStandard20()
        {
            using var testContext = TestHelper.PrepareTestContext();

            var stack = new Stack<int>();
            Assert.False(CollectionExtensions.TryPeek(stack, out int value));
            Assert.False(CollectionExtensions.TryPop(stack, out value));
            stack.Push(1);
            stack.Push(2);
            Assert.True(CollectionExtensions.TryPeek(stack, out value));
            Assert.Equal(2, value);
            Assert.True(CollectionExtensions.TryPop(stack, out value));
            Assert.Equal(2, value);
            Assert.Single(stack);
        }
#endif

        private sealed class OneShotEnumerable<T> : IEnumerable<T>
        {
            private readonly T[] items;
            private bool enumerated;

            public OneShotEnumerable(params T[] items) => this.items = items;

            public IEnumerator<T> GetEnumerator()
            {
                if (enumerated) throw new InvalidOperationException("Enumerated twice.");
                enumerated = true;
                return ((IEnumerable<T>)items).GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}

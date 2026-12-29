using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Collections;

public class LazyHashSetTests
{
    [Fact]
    public void ReadOperationsOnUninitializedSetReturnDefaults()
    {
        var set = new LazyHashSet<int>();
        Assert.Equal(0, set.Count);
        Assert.False(set.Contains(42));
        Assert.Empty(set);
    }

    [Fact]
    public void Add_AllocatesAndAddsElement()
    {
        var set = new LazyHashSet<string>();
        Assert.Equal(0, set.Count);

        bool added = set.Add("foo");
        Assert.True(added);
        Assert.Equal(1, set.Count);
        Assert.True(set.Contains("foo"));
    }

    [Fact]
    public void Remove_ReturnsFalseIfNotPresentOrUninitialized()
    {
        var set = new LazyHashSet<int>();
        Assert.False(set.Remove(1));

        set.Add(1);
        Assert.True(set.Remove(1));
        Assert.False(set.Contains(1));
    }

    [Fact]
    public void Clear_DoesNothingIfUninitialized()
    {
        var set = new LazyHashSet<int>();
        set.Clear(); // Should not throw
        Assert.Equal(0, set.Count);

        set.Add(1);
        set.Clear();
        Assert.Equal(0, set.Count);
    }

    [Fact]
    public void UnionWith_AllocatesAndUnions()
    {
        var set = new LazyHashSet<int>();
        set.UnionWith(new[] { 1, 2, 3 });
        Assert.Equal(3, set.Count);
        Assert.True(set.Contains(2));
    }

    [Fact]
    public void IntersectWith_DoesNothingIfUninitialized()
    {
        var set = new LazyHashSet<int>();
        set.IntersectWith(new[] { 1, 2, 3 }); // Should not throw
        Assert.Equal(0, set.Count);

        set.UnionWith(new[] { 1, 2, 3 });
        set.IntersectWith(new[] { 2, 3, 4 });
        Assert.Equal(2, set.Count);
        Assert.True(set.Contains(2));
        Assert.True(set.Contains(3));
        Assert.False(set.Contains(1));
    }

    [Fact]
    public void ExceptWith_DoesNothingIfUninitialized()
    {
        var set = new LazyHashSet<int>();
        set.ExceptWith(new[] { 1, 2 }); // Should not throw

        set.UnionWith(new[] { 1, 2, 3 });
        set.ExceptWith(new[] { 2 });
        Assert.Equal(2, set.Count);
        Assert.False(set.Contains(2));
    }

    [Fact]
    public void SetEqualsAndOverlapsBehaveAsExpected()
    {
        var set = new LazyHashSet<int>();
        Assert.True(set.SetEquals(new int[0]));
        Assert.False(set.Overlaps(new[] { 1 }));

        set.Add(1);
        set.Add(2);
        Assert.True(set.SetEquals(new[] { 2, 1 }));
        Assert.True(set.Overlaps(new[] { 2, 3 }));
    }

    [Fact]
    public void ImplicitConversionToAndFromHashSetWorks()
    {
        var hashSet = new HashSet<string> { "a", "b" };
        LazyHashSet<string> lazy = hashSet;
        Assert.True(lazy.Contains("a"));
        Assert.Equal(2, lazy.Count);

        HashSet<string> extracted = lazy;
        Assert.Same(hashSet, extracted);
    }

    [Fact]
    public void SetRelations_OnUninitializedSet_BehaveLikeEmptySet()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var set = new LazyHashSet<int>();
        int[] none = Array.Empty<int>();
        int[] some = { 1 };

        Assert.True(set.IsSubsetOf(none));
        Assert.True(set.IsSubsetOf(some));
        Assert.True(set.IsSupersetOf(none));
        Assert.False(set.IsSupersetOf(some));
        Assert.False(set.IsProperSupersetOf(none));
        Assert.False(set.IsProperSupersetOf(some));
        Assert.False(set.IsProperSubsetOf(none));
        Assert.True(set.IsProperSubsetOf(some));
        Assert.False(set.Overlaps(some));
        Assert.True(set.SetEquals(none));
        Assert.False(set.SetEquals(some));
        Assert.False(set.IsReadOnly);

        var target = new int[1];
        set.CopyTo(target, 0);
        Assert.Equal(0, target[0]);
        Assert.Empty(((IEnumerable)set).Cast<int>());
    }

    [Fact]
    public void SetRelations_OnInitializedSet_DelegateToHashSet()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var set = new LazyHashSet<int>();
        set.UnionWith(new[] { 1, 2 });

        Assert.True(set.IsSubsetOf(new[] { 1, 2, 3 }));
        Assert.True(set.IsProperSubsetOf(new[] { 1, 2, 3 }));
        Assert.True(set.IsSupersetOf(new[] { 1 }));
        Assert.True(set.IsProperSupersetOf(new[] { 1 }));
        Assert.False(set.IsProperSupersetOf(new[] { 1, 2 }));

        var target = new int[3];
        set.CopyTo(target, 1);
        Assert.Equal(new[] { 1, 2 }, target.Skip(1).OrderBy(x => x));
        Assert.Equal(new[] { 1, 2 }, EnumerateNonGeneric(set).Cast<int>().OrderBy(x => x));
    }

    private static List<object> EnumerateNonGeneric(IEnumerable enumerable)
    {
        var items = new List<object>();
        var enumerator = enumerable.GetEnumerator();
        while (enumerator.MoveNext()) items.Add(enumerator.Current);
        return items;
    }

    [Fact]
    public void SymmetricExceptWith_OnUninitializedSet_YieldsOther()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var set = new LazyHashSet<int>();
        set.SymmetricExceptWith(new[] { 1, 2, 2 });
        Assert.Equal(new[] { 1, 2 }, set.OrderBy(x => x));

        set.SymmetricExceptWith(new[] { 2, 3 });
        Assert.Equal(new[] { 1, 3 }, set.OrderBy(x => x));
    }

    [Fact]
    public void ExplicitCollectionAdd_AllocatesSet()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var set = new LazyHashSet<int>();
        ICollection<int> collection = set;
        collection.Add(5);
        Assert.Contains(5, collection);
    }
}
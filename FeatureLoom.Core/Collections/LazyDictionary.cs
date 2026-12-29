using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace FeatureLoom.Collections;

/// <summary>
/// A lightweight, allocation-on-demand dictionary wrapper that implements <see cref="IDictionary{TKey, TValue}"/>.
/// <para>
/// <b>LazyDictionary&lt;TKey, TValue&gt;</b> only allocates the underlying <see cref="Dictionary{TKey, TValue}"/>
/// when a write operation (such as Add, indexer set, or Remove) is performed.
/// Read operations (such as <see cref="Count"/>, <see cref="ContainsKey"/>, or enumeration) are safe and return sensible
/// defaults (e.g., 0, false, or an empty enumerator) if the dictionary has not been created.
/// </para>
/// <para>
/// This is useful for optional or rarely-used dictionaries, reducing memory usage in scenarios where
/// many instances may never need to store any items. The struct supports implicit conversion to and
/// from <see cref="Dictionary{TKey, TValue}"/> for easy interoperability.
/// </para>
/// <para>
/// <b>Note:</b> This struct is not thread-safe. Copying a <c>LazyDictionary&lt;TKey, TValue&gt;</c> copies the wrapper,
/// but both wrappers will reference the same underlying dictionary if it has been created.
/// </para>
/// </summary>
public struct LazyDictionary<TKey, TValue> : IDictionary<TKey, TValue>
{
    private LazyUnsafeValue<Dictionary<TKey, TValue>> dict;

    /// <summary>
    /// Gets the underlying <see cref="Dictionary{TKey, TValue}"/> instance, allocating it if necessary.
    /// </summary>
    public Dictionary<TKey, TValue> GetDictionary()
    {
        return dict.Obj;
    }

    /// <summary>
    /// Gets or sets the value for a key. Setting allocates the underlying dictionary if necessary.
    /// </summary>
    /// <exception cref="KeyNotFoundException">Get: the key does not exist (or the dictionary was not created yet).</exception>
    public TValue this[TKey key]
    {
        get
        {
            if (!dict.Exists) throw new KeyNotFoundException();
            return dict.Obj[key];
        }
        set
        {
            dict.Obj[key] = value;
        }
    }

    /// <summary>Gets the keys; an empty collection if the dictionary was not created yet.</summary>
    public ICollection<TKey> Keys => dict.Exists ? (ICollection<TKey>)dict.Obj.Keys : Array.Empty<TKey>();
    /// <summary>Gets the values; an empty collection if the dictionary was not created yet.</summary>
    public ICollection<TValue> Values => dict.Exists ? (ICollection<TValue>)dict.Obj.Values : Array.Empty<TValue>();
    /// <summary>Gets the number of entries; 0 if the dictionary was not created yet.</summary>
    public int Count => dict.Exists ? dict.Obj.Count : 0;
    /// <summary>Always false.</summary>
    public bool IsReadOnly => false;

    /// <summary>Adds an entry, allocating the underlying dictionary if necessary.</summary>
    /// <exception cref="ArgumentException">The key already exists.</exception>
    public void Add(TKey key, TValue value)
    {
        dict.Obj.Add(key, value);
    }

    /// <summary>Determines whether the key exists; false if the dictionary was not created yet.</summary>
    public bool ContainsKey(TKey key)
    {
        if (!dict.Exists) return false;
        return dict.Obj.ContainsKey(key);
    }

    /// <summary>Removes the entry with the key; false if it does not exist or the dictionary was not created yet.</summary>
    public bool Remove(TKey key)
    {
        if (!dict.Exists) return false;
        return dict.Obj.Remove(key);
    }

    /// <summary>Tries to get the value for a key without allocating the underlying dictionary.</summary>
    public bool TryGetValue(TKey key, out TValue value)
    {
        if (!dict.Exists)
        {
            value = default;
            return false;
        }
        return dict.Obj.TryGetValue(key, out value);
    }

    /// <summary>Adds an entry, allocating the underlying dictionary if necessary.</summary>
    /// <exception cref="ArgumentException">The key already exists.</exception>
    public void Add(KeyValuePair<TKey, TValue> item)
    {
        dict.Obj.Add(item.Key, item.Value);
    }

    /// <summary>Removes all entries; does nothing if the dictionary was not created yet.</summary>
    public void Clear()
    {
        if (!dict.Exists) return;
        dict.Obj.Clear();
    }

    /// <summary>Determines whether the exact key/value pair exists; false if the dictionary was not created yet.</summary>
    public bool Contains(KeyValuePair<TKey, TValue> item)
    {
        if (!dict.Exists) return false;
        return ((ICollection<KeyValuePair<TKey, TValue>>)dict.Obj).Contains(item);
    }

    /// <summary>Copies the entries to an array; does nothing if the dictionary was not created yet.</summary>
    public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex)
    {
        if (!dict.Exists) return;
        ((ICollection<KeyValuePair<TKey, TValue>>)dict.Obj).CopyTo(array, arrayIndex);
    }

    /// <summary>Removes the exact key/value pair; false if it does not exist or the dictionary was not created yet.</summary>
    public bool Remove(KeyValuePair<TKey, TValue> item)
    {
        if (!dict.Exists) return false;
        return ((ICollection<KeyValuePair<TKey, TValue>>)dict.Obj).Remove(item);
    }

    /// <summary>Returns an enumerator over the entries; an empty one if the dictionary was not created yet.</summary>
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        if (!dict.Exists) return Enumerable.Empty<KeyValuePair<TKey, TValue>>().GetEnumerator();
        return dict.Obj.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        if (!dict.Exists) return Enumerable.Empty<KeyValuePair<TKey, TValue>>().GetEnumerator();
        return dict.Obj.GetEnumerator();
    }

    /// <summary>Implicitly converts to the underlying <see cref="Dictionary{TKey, TValue}"/>, allocating it if necessary.</summary>
    public static implicit operator Dictionary<TKey, TValue>(LazyDictionary<TKey, TValue> lazy) => lazy.GetDictionary();

    /// <summary>Implicitly wraps an existing <see cref="Dictionary{TKey, TValue}"/>.</summary>
    public static implicit operator LazyDictionary<TKey, TValue>(Dictionary<TKey, TValue> obj)
    {
        var lazy = new LazyDictionary<TKey, TValue>();
        lazy.dict.Obj = obj;
        return lazy;
    }
}
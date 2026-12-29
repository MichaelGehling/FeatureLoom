using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace FeatureLoom.Extensions;

/// <summary>
/// Lookup-and-update helpers for <see cref="Dictionary{TKey, TValue}"/> that avoid redundant hash lookups where possible.
/// </summary>
/// <remarks>Like <see cref="Dictionary{TKey, TValue}"/> itself, these methods are not thread-safe.</remarks>
public static class DictionaryExtensions
{
    /// <summary>
    /// Returns the value for <paramref name="key"/>, adding <paramref name="value"/> first if the key is missing.
    /// </summary>
    /// <param name="dict">The dictionary.</param>
    /// <param name="key">The key.</param>
    /// <param name="value">The value to add if the key is missing.</param>
    /// <returns>The existing or the added value.</returns>
    public static V GetOrAdd<K,V>(this Dictionary<K,V> dict, K key, V value) where K : notnull
    {
#if NET5_0_OR_GREATER
        ref var refValue = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, key, out var exists);
        if (exists) return refValue;
        refValue = value;
        return value;
#else
        if (dict.TryGetValue(key, out var v)) return v;
        dict[key] = value;
        return value;
#endif
    }

    /// <summary>
    /// Returns the value for <paramref name="key"/>, adding <paramref name="value"/> first if the key is missing.
    /// </summary>
    /// <param name="dict">The dictionary.</param>
    /// <param name="key">The key.</param>
    /// <param name="value">The value to add if the key is missing.</param>
    /// <param name="existed">True if the key already existed.</param>
    /// <returns>The existing or the added value.</returns>
    public static V GetOrAdd<K, V>(this Dictionary<K, V> dict, K key, V value, out bool existed) where K : notnull
    {
#if NET5_0_OR_GREATER
        ref var refValue = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, key, out existed);
        if (existed) return refValue;
        refValue = value;
        return value;
#else
        existed = dict.TryGetValue(key, out var v);
        if (existed) return v;
        dict[key] = value;
        return value;
#endif
    }

    /// <summary>
    /// Returns the value for <paramref name="key"/>, creating and adding it first if the key is missing.
    /// </summary>
    /// <remarks>
    /// The creator is only invoked if the key is missing. It may modify the dictionary. If it throws, the dictionary is left unchanged.
    /// </remarks>
    /// <param name="dict">The dictionary.</param>
    /// <param name="key">The key.</param>
    /// <param name="valueCreator">Creates the value for a missing key.</param>
    /// <param name="valueCreatorInput">The input passed to <paramref name="valueCreator"/>, allowing a non-capturing lambda.</param>
    /// <returns>The existing or the created value.</returns>
    public static V GetOrCreate<K, V, VI>(this Dictionary<K, V> dict, K key, Func<VI, V> valueCreator, VI valueCreatorInput) where K : notnull
    {
#if NET5_0_OR_GREATER
        ref var refValue = ref CollectionsMarshal.GetValueRefOrNullRef(dict, key);
        if (!Unsafe.IsNullRef(ref refValue)) return refValue;

        // Not added before the creator ran: a throwing creator must not leave a default entry behind,
        // and a creator that modifies the dictionary would invalidate a ref obtained beforehand.
        V value = valueCreator(valueCreatorInput);
        dict[key] = value;
        return value;
#else
        if (dict.TryGetValue(key, out var v)) return v;

        V value = valueCreator(valueCreatorInput);
        dict[key] = value;
        return value;
#endif
    }

    /// <summary>
    /// Returns the value for <paramref name="key"/>, creating and adding it first if the key is missing.
    /// </summary>
    /// <remarks>
    /// The creator is only invoked if the key is missing. It may modify the dictionary. If it throws, the dictionary is left unchanged.
    /// </remarks>
    /// <param name="dict">The dictionary.</param>
    /// <param name="key">The key.</param>
    /// <param name="valueCreator">Creates the value for a missing key.</param>
    /// <param name="valueCreatorInput">The input passed to <paramref name="valueCreator"/>, allowing a non-capturing lambda.</param>
    /// <param name="existed">True if the key already existed.</param>
    /// <returns>The existing or the created value.</returns>
    public static V GetOrCreate<K, V, VI>(this Dictionary<K, V> dict, K key, Func<VI, V> valueCreator, VI valueCreatorInput, out bool existed) where K : notnull
    {
#if NET5_0_OR_GREATER
        ref var refValue = ref CollectionsMarshal.GetValueRefOrNullRef(dict, key);
        existed = !Unsafe.IsNullRef(ref refValue);
        if (existed) return refValue;

        // See GetOrCreate without existed parameter.
        V value = valueCreator(valueCreatorInput);
        dict[key] = value;
        return value;
#else
        existed = dict.TryGetValue(key, out var v);
        if (existed) return v;

        V value = valueCreator(valueCreatorInput);
        dict[key] = value;
        return value;
#endif
    }

    /// <summary>
    /// Replaces the value of an existing key. Missing keys are not added.
    /// </summary>
    /// <param name="dict">The dictionary.</param>
    /// <param name="key">The key.</param>
    /// <param name="value">The new value.</param>
    /// <returns>True if the key existed and was updated.</returns>
    public static bool TryUpdate<K,V>(this Dictionary<K,V> dict, K key, V value)
    {
#if NET5_0_OR_GREATER
        ref var refValue = ref CollectionsMarshal.GetValueRefOrNullRef(dict, key);
        if (Unsafe.IsNullRef(ref refValue)) return false; // key not found
        refValue = value;
        return true;
#else
        if (!dict.ContainsKey(key)) return false;
        dict[key] = value;
        return true;
#endif
    }

    /// <summary>
    /// Replaces the value of an existing key with a newly created value. Missing keys are not added and the creator is not invoked.
    /// </summary>
    /// <remarks>
    /// The creator must not modify the dictionary: on .NET 5+ the value is written through a reference obtained before the creator runs.
    /// If the creator throws, the dictionary is left unchanged.
    /// </remarks>
    /// <param name="dict">The dictionary.</param>
    /// <param name="key">The key.</param>
    /// <param name="valueCreator">Creates the new value.</param>
    /// <param name="valueCreatorInput">The input passed to <paramref name="valueCreator"/>, allowing a non-capturing lambda.</param>
    /// <returns>True if the key existed and was updated.</returns>
    public static bool TryUpdate<K, V, VI>(this Dictionary<K, V> dict, K key, Func<VI, V> valueCreator, VI valueCreatorInput)
    {
#if NET5_0_OR_GREATER
        ref var refValue = ref CollectionsMarshal.GetValueRefOrNullRef(dict, key);
        if (Unsafe.IsNullRef(ref refValue)) return false; // key not found
        refValue = valueCreator(valueCreatorInput);
        return true;
#else
        if (!dict.ContainsKey(key)) return false;
        dict[key] = valueCreator(valueCreatorInput);
        return true;
#endif
    }
}

using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Collections;

/// <summary>
/// A bounded buffer of items with consecutive, ever-increasing IDs (starting at 0). Writers append items; readers fetch
/// items by ID and can wait for new ones. When the buffer is full, the oldest items are dropped.
/// </summary>
/// <typeparam name="T">The item type.</typeparam>
/// <seealso cref="CircularLogBuffer{T}"/>
public interface ILogBuffer<T> : IWriteLogBuffer<T>, IReadLogBuffer<T>
{

}

/// <summary>
/// The writing side of an <see cref="ILogBuffer{T}"/>.
/// </summary>
/// <typeparam name="T">The item type.</typeparam>
public interface IWriteLogBuffer<T>
{
    /// <summary>Appends an item and returns its ID.</summary>
    /// <param name="item">The item to add.</param>
    /// <returns>The ID assigned to the item.</returns>
    long Add(T item);

    /// <summary>Appends multiple items in one operation; they get consecutive IDs.</summary>
    /// <typeparam name="IEnum">The enumerable type (generic to avoid boxing of struct enumerables).</typeparam>
    /// <param name="items">The items to add.</param>
    void AddRange<IEnum>(IEnum items) where IEnum : IEnumerable<T>;

    /// <summary>Removes all items and restarts the IDs at 0.</summary>
    void Reset();
}

/// <summary>
/// The reading side of an <see cref="ILogBuffer{T}"/>.
/// </summary>
/// <typeparam name="T">The item type.</typeparam>
public interface IReadLogBuffer<T>
{
    /// <summary>The number of items currently available.</summary>
    int CurrentSize { get; }

    /// <summary>The ID of the most recently added item, or -1 if nothing was added yet.</summary>
    long LatestId { get; }

    /// <summary>The maximum number of items the buffer can hold.</summary>
    int MaxSize { get; }

    /// <summary>The ID of the oldest available item, or -1 if the buffer is empty.</summary>
    long OldestAvailableId { get; }

    /// <summary>A wait handle that is signaled whenever new items are added.</summary>
    IAsyncWaitHandle WaitHandle { get; }

    /// <summary>
    /// Returns up to <paramref name="maxItems"/> available items, starting at <paramref name="firstRequestedId"/> or at the
    /// oldest available item if the requested ones were already dropped.
    /// </summary>
    /// <param name="firstRequestedId">The ID of the first requested item.</param>
    /// <param name="maxItems">The maximum number of items to return.</param>
    /// <param name="firstProvidedId">The ID of the first returned item, or -1 if nothing is returned.</param>
    /// <param name="lastProvidedId">The exclusive end: the ID to request next, or -1 if nothing is returned.</param>
    /// <returns>The items in ID order.</returns>
    T[] GetAllAvailable(long firstRequestedId, int maxItems, out long firstProvidedId, out long lastProvidedId);

    /// <summary>
    /// Returns all available items, starting at <paramref name="firstRequestedId"/> or at the oldest available item if the
    /// requested ones were already dropped.
    /// </summary>
    /// <param name="firstRequestedId">The ID of the first requested item.</param>
    /// <param name="firstProvidedId">The ID of the first returned item, or -1 if nothing is returned.</param>
    /// <param name="lastProvidedId">The exclusive end: the ID to request next, or -1 if nothing is returned.</param>
    /// <returns>The items in ID order.</returns>
    T[] GetAllAvailable(long firstRequestedId, out long firstProvidedId, out long lastProvidedId);

    /// <summary>Returns the most recently added item.</summary>
    /// <exception cref="System.ArgumentOutOfRangeException">The buffer is empty.</exception>
    T GetLatest();

    /// <summary>Tries to get the item with the given ID.</summary>
    /// <param name="number">The item ID.</param>
    /// <param name="result">The item, if it is still available.</param>
    /// <returns>True if the item is available; false if it was not added yet or was already dropped.</returns>
    bool TryGetFromId(long number, out T result);        

    /// <summary>Waits until an item with the given ID was added (completes immediately if it already was).</summary>
    /// <param name="number">The item ID to wait for.</param>
    /// <param name="ct">Ends the wait without an exception when cancelled.</param>
    Task WaitForIdAsync(long number, CancellationToken ct = default);
}
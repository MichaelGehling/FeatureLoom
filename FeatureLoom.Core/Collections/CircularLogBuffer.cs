using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Collections;

/// <summary>
/// A thread-safe circular buffer for storing log entries with unique, incrementing IDs.
/// When the buffer is full, new entries overwrite the oldest ones.
/// </summary>
/// <typeparam name="T">Type of items to store in the buffer.</typeparam>
public sealed class CircularLogBuffer<T> : ILogBuffer<T>
{
    private T[] buffer;
    private int nextIndex = 0; // Index where the next item will be written
    private long counter = 0; // Total number of items ever added (used for IDs)
    private bool cycled = false; // Indicates if the buffer has wrapped around at least once
    private LazyValue<AsyncManualResetEvent> newEntryEvent = new();
    private MicroValueLock myLock;
    private bool threadSafe = true;

    /// <summary>
    /// Initializes a new instance of the CircularLogBuffer class.
    /// </summary>
    /// <param name="bufferSize">The maximum number of items the buffer can hold. Must be at least 1.</param>
    /// <param name="threadSafe">Whether to enable thread safety (default: true).</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="bufferSize"/> is less than 1.</exception>
    public CircularLogBuffer(int bufferSize, bool threadSafe = true)
    {
        if (bufferSize < 1) throw new ArgumentOutOfRangeException(nameof(bufferSize), "The buffer size must be at least 1.");
        buffer = new T[bufferSize];
        this.threadSafe = threadSafe;        
    }

    /// <summary>
    /// Gets the current number of items in the buffer.
    /// </summary>
    public int CurrentSize => cycled ? buffer.Length : nextIndex;

    /// <summary>
    /// Gets the maximum number of items the buffer can hold.
    /// </summary>
    public int MaxSize => buffer.Length;

    /// <summary>
    /// Gets the ID of the most recently added item.
    /// </summary>
    public long LatestId => counter - 1;

    /// <summary>
    /// Gets the ID of the oldest available item in the buffer.
    /// Inclusive of the actual oldest element when any items are present.
    /// Returns -1 when the buffer is empty.
    /// </summary>
    public long OldestAvailableId => CurrentSize == 0 ? -1 : counter - CurrentSize;

    /// <summary>
    /// Gets an async wait handle that is signaled when a new entry is added.
    /// </summary>
    public IAsyncWaitHandle WaitHandle
    {
        get
        {
            return newEntryEvent.Obj;
        }
    }

    /// <summary>
    /// Adds an item to the buffer and returns its assigned ID.
    /// </summary>
    /// <param name="item">The item to add.</param>
    /// <returns>The ID assigned to the added item.</returns>
    public long Add(T item)
    {
        long result;
        if (threadSafe) myLock.Enter(true);
        try
        {
            buffer[nextIndex++] = item;
            if (nextIndex >= buffer.Length)
            {
                nextIndex = 0;
                cycled = true;
            }
            result = counter++;
        }
        finally
        {
            if (threadSafe) myLock.Exit();
        }

        newEntryEvent.ObjIfExists?.PulseAll();
        return result;
    }

    /// <summary>
    /// Adds a range of items to the buffer.
    /// </summary>
    /// <typeparam name="IEnum">Type of the enumerable collection.</typeparam>
    /// <param name="items">The items to add.</param>
    public void AddRange<IEnum>(IEnum items) where IEnum : IEnumerable<T>
    {
        if (threadSafe) myLock.Enter(true);
        try
        {
            foreach (var item in items)
            {
                buffer[nextIndex++] = item;
                if (nextIndex >= buffer.Length)
                {
                    nextIndex = 0;
                    cycled = true;
                }
                counter++;
            }
        }
        finally
        {
            if (threadSafe) myLock.Exit();
        }

        newEntryEvent.ObjIfExists?.PulseAll();
    }

    /// <summary>
    /// Resets the buffer, removing all items and resetting IDs. References to the removed items are released.
    /// </summary>
    public void Reset()
    {
        if (threadSafe) myLock.Enter(true);
        try
        {
            Array.Clear(buffer, 0, buffer.Length);
            cycled = false;
            counter = 0;
            nextIndex = 0;
        }
        finally
        {
            if (threadSafe) myLock.Exit();
        }
    }

    /// <summary>
    /// Checks if the buffer contains the specified item.
    /// </summary>
    /// <param name="item">The item to search for.</param>
    /// <returns>True if the item is found; otherwise, false.</returns>
    public bool Contains(T item)
    {
        if (threadSafe) myLock.EnterReadOnly(true);
        try
        {
            int until = cycled ? buffer.Length : nextIndex;
            for (int i = 0; i < until; i++)
            {
                if (buffer[i]?.Equals(item) ?? buffer[i] == null && item == null) return true;
            }
            return false;
        }
        finally
        {
            if (threadSafe) myLock.ExitReadOnly();
        }
    }

    /// <summary>
    /// Gets the most recently added item in the buffer.
    /// </summary>
    /// <returns>The latest item.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the buffer is empty.</exception>
    public T GetLatest()
    {
        if (threadSafe) myLock.EnterReadOnly(true);
        try
        {
            if (nextIndex == 0)
            {
                if (cycled) return buffer[buffer.Length - 1];
                else throw new ArgumentOutOfRangeException();
            }
            else return buffer[nextIndex - 1];
        }
        finally
        {
            if (threadSafe) myLock.ExitReadOnly();
        }
    }

    /// <summary>
    /// Tries to get an item by its assigned ID.
    /// </summary>
    /// <param name="number">The ID of the item to retrieve.</param>
    /// <param name="result">The retrieved item, if found.</param>
    /// <returns>True if the item was found; otherwise, false.</returns>
    public bool TryGetFromId(long number, out T result)
    {
        result = default;
        if (number < 0) return false;

        if (threadSafe) myLock.EnterReadOnly(true);
        try
        {
            if (number > LatestId || number < OldestAvailableId) return false;

            int offset = (int)(counter - number);
            int index = (nextIndex - offset + buffer.Length) % buffer.Length;
            result = buffer[index];
            return true;
        }
        finally
        {
            if (threadSafe) myLock.ExitReadOnly();
        }
    }

    /// <summary>
    /// Gets all available items starting from a requested ID.
    /// </summary>
    /// <param name="firstRequestedId">The first requested ID.</param>
    /// <param name="firstProvidedId">The first ID actually provided, or -1 if nothing is provided.</param>
    /// <param name="lastProvidedId">The exclusive end: the ID following the last provided item, which is the ID to request next. -1 if nothing is provided.</param>
    /// <returns>An array of available items.</returns>
    public T[] GetAllAvailable(long firstRequestedId, out long firstProvidedId, out long lastProvidedId) => GetAllAvailable(firstRequestedId, buffer.Length, out firstProvidedId, out lastProvidedId);

    /// <summary>
    /// Gets up to a maximum number of available items starting from a requested ID.
    /// </summary>
    /// <param name="firstRequestedId">The first requested ID.</param>
    /// <param name="maxItems">The maximum number of items to return. Negative values are treated as 0.</param>
    /// <param name="firstProvidedId">The first ID actually provided, or -1 if nothing is provided.</param>
    /// <param name="lastProvidedId">The exclusive end: the ID following the last provided item, which is the ID to request next. -1 if nothing is provided.</param>
    /// <returns>An array of available items.</returns>
    public T[] GetAllAvailable(long firstRequestedId, int maxItems, out long firstProvidedId, out long lastProvidedId)
    {
        if (firstRequestedId >= counter)
        {
            firstProvidedId = -1;
            lastProvidedId = -1;
            return Array.Empty<T>();
        }

        if (threadSafe) myLock.EnterReadOnly(true);
        try
        {
            if (firstRequestedId >= counter)
            {
                firstProvidedId = -1;
                lastProvidedId = -1;
                return Array.Empty<T>();
            }

            firstProvidedId = firstRequestedId < OldestAvailableId ? OldestAvailableId : firstRequestedId;

            int availableFromFirst = (int)(counter - firstProvidedId);
            int numberToCopy = availableFromFirst.ClampHigh(maxItems).ClampHigh(CurrentSize).ClampLow(0);
            lastProvidedId = firstProvidedId + numberToCopy;

            int skipCount = (int)(firstProvidedId - OldestAvailableId);
            T[] result = new T[numberToCopy];
            CopyToInternal(result, 0, numberToCopy, skipCount);
            return result;
        }
        finally
        {
            if (threadSafe) myLock.ExitReadOnly();
        }
    }

    /// <summary>
    /// Asynchronously waits until the buffer contains an item with the specified ID.
    /// </summary>
    /// <param name="number">The ID to wait for.</param>
    /// <param name="ct">A cancellation token to observe while waiting.</param>
    /// <returns>A task that completes when the item is available or the operation is cancelled.</returns>
    public async Task WaitForIdAsync(long number, CancellationToken ct = default)
    {
        while (number > LatestId && !ct.IsCancellationRequested)
        {
            // Register the waiter before re-checking, so an item added in between can't be missed.
            var waitTask = newEntryEvent.Obj.WaitAsync(ct);
            if (number <= LatestId) break;
            await waitTask.ConfiguredAwait();
        }
    }

    /// <summary>
    /// Copies the contents of the buffer to an array, starting at the specified array index.
    /// </summary>
    /// <param name="array">The destination array.</param>
    /// <param name="arrayIndex">The zero-based index in the destination array at which copying begins.</param>
    public void CopyTo(T[] array, int arrayIndex)
    {
        if (threadSafe) myLock.EnterReadOnly(true);
        try
        {
            var leftSpace = array.Length - arrayIndex;
            int copyLength = leftSpace > CurrentSize ? CurrentSize : leftSpace;
            int skipCount = CurrentSize - copyLength; // preserve previous semantics: newest 'copyLength' items
            CopyToInternal(array, arrayIndex, copyLength, skipCount);
        }
        finally
        {
            if (threadSafe) myLock.ExitReadOnly();
        }
    }

    /// <summary>
    /// Copies a specified number of items from the buffer to an array, starting at the specified array index.
    /// </summary>
    /// <param name="array">The destination array.</param>
    /// <param name="arrayIndex">The zero-based index in the destination array at which copying begins.</param>
    /// <param name="copyLength">The number of items to copy.</param>
    public void CopyTo(T[] array, int arrayIndex, int copyLength)
    {
        if (threadSafe) myLock.EnterReadOnly(true);
        try
        {
            int skipCount = CurrentSize - copyLength; // previous semantics (tail)
            CopyToInternal(array, arrayIndex, copyLength, skipCount);
        }
        finally
        {
            if (threadSafe) myLock.ExitReadOnly();
        }
    }

    /// <summary>
    /// Copies a logical slice of the buffer into the destination array.
    /// Items are copied in chronological (oldest -> newest) order starting after skipping <paramref name="skipCount"/> oldest elements.
    /// </summary>
    /// <param name="array">Destination array.</param>
    /// <param name="arrayIndex">Starting index in destination.</param>
    /// <param name="copyLength">Number of elements to copy.</param>
    /// <param name="skipCount">Number of oldest elements to skip before copying.</param>
    private void CopyToInternal(T[] array, int arrayIndex, int copyLength, int skipCount)
    {
        var leftSpace = array.Length - arrayIndex;
        if (leftSpace < copyLength ||
            copyLength < 0 ||
            skipCount < 0 ||
            skipCount + copyLength > CurrentSize) throw new ArgumentOutOfRangeException();

        // Fast path when not cycled: physical order matches logical order.
        if (!cycled)
        {
            // Oldest is buffer[0]
            Array.Copy(buffer, skipCount, array, arrayIndex, copyLength);
            return;
        }

        // When cycled, logical oldest starts at nextIndex.
        int backBufferSize = buffer.Length - nextIndex; // oldest segment length
        int logicalStart = skipCount;
        int remaining = copyLength;
        int writePos = arrayIndex;

        // Portion in back (oldest) segment
        if (logicalStart < backBufferSize)
        {
            int takeFromBack = Math.Min(backBufferSize - logicalStart, remaining);
            int backStart = nextIndex + logicalStart;
            Array.Copy(buffer, backStart, array, writePos, takeFromBack);
            writePos += takeFromBack;
            remaining -= takeFromBack;
            logicalStart += takeFromBack;
        }

        // Portion in front (newest) segment
        if (remaining > 0)
        {
            int frontOffset = logicalStart - backBufferSize;
            Array.Copy(buffer, frontOffset, array, writePos, remaining);
        }
    }
}
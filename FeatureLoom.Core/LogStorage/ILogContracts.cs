using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Collections;

namespace FeatureLoom.LogStorage;

/// <summary>Converts payloads to and from bytes. Replaceable per log.</summary>
public interface ILogEntryCodec<T>
{
    /// <summary>Writes the encoded payload to <paramref name="target"/>.</summary>
    void Encode(T payload, Stream target);

    /// <summary>Decodes a payload from <paramref name="data"/>.</summary>
    bool TryDecode(ByteSegment data, out T payload);
}

/// <summary>
/// Appends entries to a single log. Exactly one writer per log.
/// A payload is stored as its actual type, not as the declared type <c>T</c>, so e.g. the items of an <c>object[]</c> keep their types.
/// The declared type is only used if it is registered explicitly while the actual type isn't, for null, and for types that can't be found
/// again by their name (e.g. anonymous types). Registered types (see <see cref="LogPayloadTypeRegistry"/>) derive index metadata from the payload;
/// other types are registered implicitly with JSON encoding if allowed, otherwise rejected.
/// </summary>
public interface ILogWriter : IDisposable
{
    /// <summary>Schema of the log.</summary>
    LogIndexSchema Schema { get; }

    /// <summary>Prepared payload types of the log.</summary>
    LogPayloadTypeRegistry PayloadTypes { get; }

    /// <summary>Buffers an entry for writing and returns its id.</summary>
    /// <exception cref="InvalidOperationException">Neither the actual type nor <typeparamref name="T"/> is registered and implicit types are not allowed.</exception>
    LogEntryId Append<T>(T payload);

    /// <summary>Appends an entry and waits until it is written.</summary>
    /// <exception cref="InvalidOperationException">Neither the actual type nor <typeparamref name="T"/> is registered and implicit types are not allowed.</exception>
    Task<LogEntryId> AppendAsync<T>(T payload, CancellationToken cancellationToken = default);

    /// <summary>Flags an entry as deleted.</summary>
    Task<bool> TryDeleteAsync(LogEntryId id, CancellationToken cancellationToken = default);

    /// <summary>Writes all buffered entries.</summary>
    Task FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes the active segment and starts a new one. An empty active segment is kept.</summary>
    Task RolloverAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads and queries entries. Readers may run concurrently with the writer.
/// Payload queries for <c>T</c> return the entries of all types that are assignable to <c>T</c>: derived classes, implementations of an interface,
/// or everything for <c>object</c>. Entries whose type is unknown to the reader are skipped: types with an explicit name or an own codec must be
/// registered in <see cref="PayloadTypes"/>, others are found by name if implicit types are allowed and their assembly is loaded.
/// Queries without a <see cref="LogQuery"/> cover all entries.
/// </summary>
public interface ILogReader : IDisposable
{
    /// <summary>Schema of the log (of the newest segment for multi-segment logs).</summary>
    LogIndexSchema Schema { get; }

    /// <summary>Prepared payload types of the log.</summary>
    LogPayloadTypeRegistry PayloadTypes { get; }

    /// <summary>Reads a single entry by id. Not found if the entry isn't of type <typeparamref name="T"/>.</summary>
    Task<(bool found, LogEntry<T> entry)> TryReadAsync<T>(LogEntryId id, CancellationToken cancellationToken = default);

    /// <summary>Queries entries of type <typeparamref name="T"/> (including derived types) with payloads.</summary>
    Task<IReadOnlyList<LogEntry<T>>> QueryAsync<T>(LogQuery query = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the next batch of entries of type <typeparamref name="T"/>: for paging through large results and for following a log.
    /// Start without <paramref name="continuation"/>, then pass <see cref="LogBatch{T}.Continuation"/> of the previous batch
    /// together with the same query.
    /// </summary>
    /// <remarks>
    /// Forward queries read up to the end of the log at the time of the call. After the last batch (<see cref="LogBatch{T}.HasMore"/> is false),
    /// the continuation stays valid: later calls return the entries appended since then. Reverse queries never return entries appended
    /// after the first batch. Ranges without matches are not scanned again by the next call.
    /// </remarks>
    /// <param name="query">Filter criteria; not modified; null for all entries. <see cref="LogQuery.Limit"/> is the maximum batch size (default: 1000).</param>
    /// <param name="continuation">Position returned by the previous batch; null for the first one.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ArgumentException"><see cref="LogQuery.Limit"/> is not positive.</exception>
    Task<LogBatch<T>> ReadBatchAsync<T>(LogQuery query = null, LogEntryId? continuation = null, CancellationToken cancellationToken = default);

    /// <summary>Queries index metadata of all payload types, without reading payloads.</summary>
    Task<IReadOnlyList<LogEntryInfo>> QueryInfoAsync(LogQuery query = null, CancellationToken cancellationToken = default);

    /// <summary>Counts matching entries using the index only.</summary>
    Task<long> CountAsync(LogQuery query = null, CancellationToken cancellationToken = default);

#if NETSTANDARD2_1_OR_GREATER || NET
    /// <summary>Streams matching entries of type <typeparamref name="T"/>.</summary>
    IAsyncEnumerable<LogEntry<T>> QueryStreamAsync<T>(LogQuery query = null, CancellationToken cancellationToken = default);
#endif
}

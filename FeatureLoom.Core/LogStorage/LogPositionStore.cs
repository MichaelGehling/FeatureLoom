using System;
using System.IO;
using System.Threading.Tasks;
using FeatureLoom.Storages;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Persists the read position of a log consumer (e.g. <c>MessageLogReader</c>), so it can resume after a restart.
/// </summary>
/// <remarks>
/// Store positions outside the log folder: readers never write to it, and it may be a read-only archive.
/// </remarks>
public interface ILogPositionStore
{
    /// <summary>Loads the stored position.</summary>
    /// <returns>False if no position was stored yet.</returns>
    /// <exception cref="InvalidDataException">A position is stored but can't be read; the consumer must not silently start elsewhere.</exception>
    Task<(bool found, LogEntryId position)> TryLoadAsync();

    /// <summary>Stores <paramref name="position"/>, replacing the previous one.</summary>
    /// <returns>False if the position could not be stored.</returns>
    Task<bool> TrySaveAsync(LogEntryId position);
}

/// <summary>
/// <see cref="ILogPositionStore"/> that keeps the position under a uri of a FeatureLoom storage (see <see cref="Storage"/>),
/// e.g. a <see cref="TextFileStorage"/> or a <see cref="MemoryStorage"/>.
/// </summary>
public sealed class StorageLogPositionStore : ILogPositionStore
{
    private readonly IStorageReader reader;
    private readonly IStorageWriter writer;
    private readonly string uri;

    /// <summary>Uses the reader and writer registered for <paramref name="category"/> (see <see cref="Storage.GetReader"/>).</summary>
    /// <param name="category">Storage category.</param>
    /// <param name="uri">Uri of the position within the category, e.g. the consumer name.</param>
    public StorageLogPositionStore(string category, string uri) : this(Storage.GetReader(category), Storage.GetWriter(category), uri)
    {
    }

    /// <summary>Uses the given storage reader and writer (usually the same <see cref="IStorageReaderWriter"/>).</summary>
    /// <param name="reader">Storage the position is loaded from.</param>
    /// <param name="writer">Storage the position is saved to.</param>
    /// <param name="uri">Uri of the position within the storage, e.g. the consumer name.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public StorageLogPositionStore(IStorageReader reader, IStorageWriter writer, string uri)
    {
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        this.uri = uri ?? throw new ArgumentNullException(nameof(uri));
    }

    /// <inheritdoc/>
    public async Task<(bool found, LogEntryId position)> TryLoadAsync()
    {
        // Storages report missing and unreadable entries the same way; only a missing one may fall back to a start position.
        if (!reader.Exists(uri)) return (false, default);
        var (found, value) = await reader.TryReadAsync<ulong>(uri).ConfiguredAwait();
        if (!found) throw new InvalidDataException($"The log position '{uri}' of storage category '{reader.Category}' can't be read.");
        return (true, new LogEntryId(value));
    }

    /// <inheritdoc/>
    public Task<bool> TrySaveAsync(LogEntryId position) => writer.TryWriteAsync(uri, position.Value);
}

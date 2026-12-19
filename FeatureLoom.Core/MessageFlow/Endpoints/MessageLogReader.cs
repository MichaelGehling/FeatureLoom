using FeatureLoom.Collections;
using FeatureLoom.Logging;
using FeatureLoom.Extensions;
using FeatureLoom.LogStorage;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// Reads messages from an <see cref="IReadLogBuffer{T}"/> like the <see cref="MessageLog{T}"/>, or from a LogStorage log via a
/// <see cref="LogReader"/>, in ascending id order and forwards them to connected sinks according to the configured <see cref="ForwardingMethod"/>.
/// </summary>
/// <remarks>
/// Reading from a <see cref="LogReader"/> replays all persisted entries of <typeparamref name="T"/> from <see cref="Position"/> on and then
/// follows new entries, also when the log is written by another process. Persist <see cref="Position"/> to resume after a restart without
/// gaps or duplicates, or let an <see cref="ILogPositionStore"/> do it (see <see cref="PositionSaveInterval"/>).
/// </remarks>
/// <typeparam name="T">The message type.</typeparam>
public sealed class MessageLogReader<T> : IMessageSource<T>
{
    /// <summary>
    /// Helper that implements typed source forwarding and sink management.
    /// </summary>
    TypedSourceHelper<T> sourceHelper = new TypedSourceHelper<T>();

    /// <summary>
    /// The message log buffer to read from (null when reading from storage).
    /// </summary>
    IReadLogBuffer<T> messageSource;

    /// <summary>
    /// The log storage to read from (null when reading from a buffer).
    /// </summary>
    readonly LogReader storage;

    readonly int batchSize;

    // Raw value of the storage position; read atomically by other threads while the loop runs.
    long position;

    readonly ILogPositionStore positionStore;
    static readonly TimeSpan MinIdleSaveRetryDelay = TimeSpan.FromMilliseconds(100);
    TimeSpan positionSaveInterval = TimeSpan.FromSeconds(1);
    // Only accessed by the reader loop.
    bool positionLoaded;
    LogEntryId savedPosition;
    DateTime lastPositionSave;

    /// <summary>
    /// The next log id to attempt reading and forwarding.
    /// </summary>
    long NextMessageId { get; set; } = 0;

    /// <summary>
    /// Cancellation token used to stop the reader loop.
    /// </summary>
    CancellationToken CancellationToken { get; set; } = CancellationToken.None;

    /// <summary>
    /// The task representing the running reader loop. Completed when stopped or canceled.
    /// </summary>
    Task executionTask = Task.CompletedTask;

    /// <summary>
    /// Controls how messages are forwarded to connected sinks.
    /// </summary>
    ForwardingMethod ForwardingMethod { get; set; }

    /// <summary>
    /// Indicates whether there are no connected sinks.
    /// </summary>
    public bool NoConnectedSinks => sourceHelper.NoConnectedSinks;

    /// <summary>
    /// Creates a new <see cref="MessageLogReader{T}"/> bound to the specified log buffer.
    /// </summary>
    /// <param name="messageSource">The readable log buffer that provides messages.</param>
    /// <param name="forwardingMethod">The forwarding strategy (synchronous, by-ref, or asynchronous).</param>
    public MessageLogReader(IReadLogBuffer<T> messageSource, ForwardingMethod forwardingMethod = ForwardingMethod.Synchronous)
    {
        this.messageSource = messageSource;
        ForwardingMethod = forwardingMethod;
    }

    /// <summary>
    /// Creates a new <see cref="MessageLogReader{T}"/> that reads the entries of payload type <typeparamref name="T"/> from a LogStorage log.
    /// </summary>
    /// <remarks>
    /// Entries of other payload types and deleted entries are skipped. The reader does not own <paramref name="storage"/>:
    /// dispose it after the reader loop has completed.
    /// </remarks>
    /// <param name="storage">Reader of the log.</param>
    /// <param name="startPosition">
    /// Id of the first entry to read (inclusive; it need not exist). Default: the start of the log.
    /// Use <see cref="LogReader.GetEndId"/> to forward only new entries, or a previously persisted <see cref="Position"/> to resume.
    /// </param>
    /// <param name="forwardingMethod">The forwarding strategy (synchronous, by-ref, or asynchronous).</param>
    /// <param name="batchSize">Maximum number of entries read from the storage per query.</param>
    /// <param name="positionStore">
    /// Optional store of <see cref="Position"/>. The first <see cref="Run(CancellationToken)"/> continues from the stored position, if any (it takes precedence
    /// over <paramref name="startPosition"/>); the position is saved every <see cref="PositionSaveInterval"/> and when the loop ends.
    /// After a crash, messages forwarded since the last save are forwarded again (at-least-once).
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="storage"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is not positive.</exception>
    public MessageLogReader(LogReader storage, LogEntryId startPosition = default, ForwardingMethod forwardingMethod = ForwardingMethod.Synchronous, int batchSize = 256, ILogPositionStore positionStore = null)
    {
        if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be greater than zero.");
        this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
        this.batchSize = batchSize;
        this.positionStore = positionStore;
        position = (long)startPosition.Value;
        ForwardingMethod = forwardingMethod;
    }

    /// <summary>
    /// Storage position: id of the next entry to read (inclusive). Advances after each forwarded message and past skipped entries.
    /// Persist it to resume reading later with the same position. Always the default id when reading from a buffer.
    /// </summary>
    public LogEntryId Position => new LogEntryId((ulong)Interlocked.Read(ref position));

    /// <summary>
    /// How often the position is saved to the position store (if any) while it changes; also applies while waiting for new entries.
    /// <see cref="TimeSpan.Zero"/> saves after every batch. Default: 1 second. Failed saves are logged as warnings and retried after the
    /// interval (while waiting for new entries after at least 100 ms).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan PositionSaveInterval
    {
        get => positionSaveInterval;
        set
        {
            if (value < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(value), "The interval must not be negative.");
            positionSaveInterval = value;
        }
    }

    private void SetPosition(LogEntryId value) => Interlocked.Exchange(ref position, (long)value.Value);

    /// <summary>
    /// Gets the task representing the current execution of the reader loop.
    /// </summary>
    public Task ExecutionTask => executionTask;

    /// <summary>
    /// Starts the reader loop. If already running, throws an exception.
    /// </summary>
    /// <param name="ct">Cancellation token to stop the reader.</param>
    /// <returns>The started execution task.</returns>
    /// <exception cref="Exception">Thrown if the reader is already running.</exception>
    /// <remarks>
    /// On start, aligns <see cref="NextMessageId"/> to <see cref="IReadLogBuffer{T}.OldestAvailableId"/>
    /// to avoid immediate missed-message warnings when starting late.
    /// When reading from storage, the task completes normally on cancellation and faults on storage errors; <see cref="Position"/>
    /// then points to the first message not forwarded (and is saved to the position store, if any). It also faults if a stored
    /// position can't be loaded.
    /// </remarks>
    public Task Run(CancellationToken ct)
    {
        if (!executionTask.IsCompleted) throw new Exception("MessageLogReader is already running!");
        CancellationToken = ct;

        if (storage != null)
        {
            executionTask = RunOnStorage();
            return executionTask;
        }

        // Align to current oldest ID at start to avoid immediate missed-message warnings when starting late.
        if (NextMessageId < messageSource.OldestAvailableId) NextMessageId = messageSource.OldestAvailableId;

        executionTask = Run();
        return executionTask;
    }

    /// <summary>
    /// Reader loop:
    /// - Skips over expired ids and logs warnings.
    /// - Reads available messages by <see cref="NextMessageId"/> and forwards them.
    /// - Waits for the next id when no message is available.
    /// </summary>
    /// <returns>A task that completes when cancellation is requested.</returns>
    private async Task Run()
    {
        while (!CancellationToken.IsCancellationRequested)
        {
            while (!CancellationToken.IsCancellationRequested && NextMessageId < messageSource.OldestAvailableId)
            {
                var oldest = messageSource.OldestAvailableId;
                OptLog.WARNING()?.Build($"Missed messages with log Ids {NextMessageId.ToString()} - {(oldest - 1).ToString()}");
                NextMessageId = oldest;
            }

            while (!CancellationToken.IsCancellationRequested && messageSource.TryGetFromId(NextMessageId, out T message))
            {
                if (ForwardingMethod == ForwardingMethod.Synchronous) sourceHelper.Forward(message);
                if (ForwardingMethod == ForwardingMethod.SynchronousByRef) sourceHelper.Forward(in message);
                if (ForwardingMethod == ForwardingMethod.Asynchronous) await sourceHelper.ForwardAsync(message).ConfiguredAwait();

                // Advance to next message ID after successful retrieval/forwarding.
                NextMessageId++;
            }

            await messageSource.WaitForIdAsync(NextMessageId, CancellationToken).ConfiguredAwait();
        }
    }

    /// <summary>
    /// Storage reader loop: reads entries in batches from <see cref="Position"/> up to the current end of the log, forwards them,
    /// then waits for new entries.
    /// </summary>
    private async Task RunOnStorage()
    {
        var ct = CancellationToken;
        if (positionStore != null && !positionLoaded)
        {
            var (found, stored) = await positionStore.TryLoadAsync().ConfiguredAwait();
            if (found) SetPosition(stored);
            positionLoaded = true;
            savedPosition = Position;
            lastPositionSave = AppTime.CoarseNow;
        }

        var query = new LogQuery { Limit = batchSize };
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var from = Position;
                // A stable upper bound: everything below it exists, so a short batch means the range is done (other entries skipped).
                var end = storage.GetEndId();
                if (end <= from)
                {
                    var timeout = Timeout.InfiniteTimeSpan;
                    // Don't leave a changed position unsaved while idle: wake up when it is due.
                    if (positionStore != null && from != savedPosition)
                    {
                        var remaining = positionSaveInterval - (AppTime.CoarseNow - lastPositionSave);
                        if (remaining <= TimeSpan.Zero)
                        {
                            await SavePositionAsync().ConfiguredAwait();
                            // A failed save is retried later; the minimum avoids spinning with a zero interval.
                            remaining = positionSaveInterval > MinIdleSaveRetryDelay ? positionSaveInterval : MinIdleSaveRetryDelay;
                        }
                        if (from != savedPosition) timeout = remaining;
                    }
                    await storage.WaitForEntriesAsync(from, timeout, ct).ConfiguredAwait();
                    continue;
                }

                query.FromId = from;
                query.ToId = end;
                var entries = await storage.QueryAsync<T>(query, ct).ConfiguredAwait();
                for (int i = 0; i < entries.Count; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    var message = entries[i].Payload;
                    if (ForwardingMethod == ForwardingMethod.Synchronous) sourceHelper.Forward(message);
                    else if (ForwardingMethod == ForwardingMethod.SynchronousByRef) sourceHelper.Forward(in message);
                    else if (ForwardingMethod == ForwardingMethod.Asynchronous) await sourceHelper.ForwardAsync(message).ConfiguredAwait();
                    SetPosition(new LogEntryId(entries[i].Info.Id.Value + 1));
                }
                if (entries.Count < batchSize) SetPosition(end);
                if (positionStore != null && AppTime.CoarseNow - lastPositionSave >= positionSaveInterval) await SavePositionAsync().ConfiguredAwait();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (positionStore != null && Position != savedPosition) await SavePositionAsync().ConfiguredAwait();
        }
    }

    // Save failures only cause messages to be forwarded again after a restart, so they don't stop the reader.
    private async Task SavePositionAsync()
    {
        var current = Position;
        lastPositionSave = AppTime.CoarseNow;
        try
        {
            if (await positionStore.TrySaveAsync(current).ConfiguredAwait()) savedPosition = current;
            else OptLog.WARNING()?.Build($"Saving the log position {current} failed.");
        }
        catch (Exception e)
        {
            OptLog.WARNING()?.Build($"Saving the log position {current} failed.", e);
        }
    }

    /// <summary>
    /// Gets the type of messages sent by this source.
    /// </summary>
    public Type SentMessageType => ((ITypedMessageSource)sourceHelper).SentMessageType;

    /// <summary>
    /// Gets the number of connected sinks.
    /// </summary>
    public int CountConnectedSinks => ((IMessageSource)sourceHelper).CountConnectedSinks;

    /// <summary>
    /// Connects a sink to receive forwarded messages.
    /// </summary>
    /// <param name="sink">The sink to connect.</param>
    /// <param name="weakReference">Whether to keep a weak reference to the sink.</param>
    public void ConnectTo(IMessageSink sink, bool weakReference = false)
    {
        ((IMessageSource)sourceHelper).ConnectTo(sink, weakReference);
    }

    /// <summary>
    /// Connects a message flow connection and returns the source.
    /// </summary>
    /// <param name="sink">The sink or connection endpoint.</param>
    /// <param name="weakReference">Whether to keep a weak reference to the sink.</param>
    /// <returns>The source instance to allow fluent chaining.</returns>
    public IMessageSource ConnectTo(IMessageFlowConnection sink, bool weakReference = false)
    {
        return ((IMessageSource)sourceHelper).ConnectTo(sink, weakReference);
    }

    /// <summary>
    /// Disconnects all sinks from this source.
    /// </summary>
    public void DisconnectAll()
    {
        ((IMessageSource)sourceHelper).DisconnectAll();
    }

    /// <summary>
    /// Disconnects the specified sink.
    /// </summary>
    /// <param name="sink">The sink to disconnect.</param>
    public void DisconnectFrom(IMessageSink sink)
    {
        ((IMessageSource)sourceHelper).DisconnectFrom(sink);
    }

    /// <summary>
    /// Returns a snapshot of currently connected sinks.
    /// </summary>
    /// <returns>An array of connected sinks.</returns>
    public IMessageSink[] GetConnectedSinks()
    {
        return ((IMessageSource)sourceHelper).GetConnectedSinks();
    }

    /// <summary>
    /// Checks whether the specified sink is connected.
    /// </summary>
    /// <param name="sink">The sink to check.</param>
    /// <returns>True if connected; otherwise false.</returns>
    public bool IsConnected(IMessageSink sink)
    {
        return ((IMessageSource)sourceHelper).IsConnected(sink);
    }
}

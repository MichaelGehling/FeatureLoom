using FeatureLoom.MessageFlow;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;
using FeatureLoom.Serialization;
using FeatureLoom.Time;
using System;

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Keeps a <see cref="SharedData{T}"/> value synchronized between several instances that share the same
    /// <see cref="Uri"/> and are connected via message flow (locally or e.g. over a network connection).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every local write to <see cref="Data"/> is serialized to JSON and sent as <see cref="DistributedDataUpdate"/>
    /// via <see cref="UpdateSender"/>. Updates arriving at <see cref="UpdateReceiver"/> with the same uri are applied if
    /// they are newer than the current state; applied updates notify the local subscribers of
    /// <see cref="SharedData{T}.UpdateNotifications"/> but are not sent on again.
    /// </para>
    /// <para>
    /// States are ordered by <c>(timestamp, originatorId)</c> (last writer wins, the originator id breaks ties).
    /// A local write always gets a stamp that is newer than every state seen before, also within the same clock
    /// tick, so connected instances converge to the same value. A new instance starts with its creation time and
    /// loses every tie, so it accepts updates from the same clock tick but ignores older ones.
    /// </para>
    /// <para>
    /// Updates are sent synchronously after the local lock has been released. Writes and incoming updates may
    /// happen concurrently on several threads.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type of the shared value. It must be serializable by <see cref="JsonHelper.DefaultSerializer"/>.</typeparam>
    public class DistributedData<T>
    {
        // Loses every tie, so an update from the creation's clock tick is accepted.
        private const long InitialOriginatorId = long.MinValue;

        private SharedData<T> sharedData;
        private string uri;
        // Both fields are only accessed while holding the write lock of sharedData.
        private DateTime timestamp = AppTime.Now;
        private long timestampOriginatorId = InitialOriginatorId;
        private Sender<DistributedDataUpdate> updateSender = new Sender<DistributedDataUpdate>();
        private ProcessingEndpoint<DistributedDataUpdate> updateProcessor;
        private ProcessingEndpoint<SharedDataUpdateNotification> changePublisher;
        private readonly long originatorId = CreateOriginatorId();

        /// <summary>
        /// Distributes an existing <see cref="SharedData{T}"/>.
        /// </summary>
        /// <param name="sharedData">The shared data to distribute.</param>
        /// <param name="uri">Identifies the data; only updates with the same uri are applied.</param>
        public DistributedData(SharedData<T> sharedData, string uri)
        {
            Init(sharedData, uri);
        }

        /// <summary>
        /// Creates a new <see cref="SharedData{T}"/> with the default value and distributes it.
        /// </summary>
        /// <param name="uri">Identifies the data; only updates with the same uri are applied.</param>
        public DistributedData(string uri)
        {
            Init(new SharedData<T>(default), uri);
        }

        /// <summary>
        /// Sends a <see cref="DistributedDataUpdate"/> for every local change of <see cref="Data"/>.
        /// </summary>
        public IMessageSource UpdateSender => updateSender;

        /// <summary>
        /// Receives <see cref="DistributedDataUpdate"/> messages from other instances. Other messages are ignored.
        /// </summary>
        public IMessageSink UpdateReceiver => updateProcessor;

        /// <summary>The distributed shared data. Use its read and write access to work with the value.</summary>
        public SharedData<T> Data => sharedData;

        /// <summary>Identifies the data; only updates with the same uri are applied.</summary>
        public string Uri => uri;

        /// <summary>
        /// The timestamp of the current state: the creation time, the time of the last local write or the timestamp
        /// of the last applied update.
        /// </summary>
        public DateTime Timestamp
        {
            get
            {
                using (sharedData.GetReadAccess()) return timestamp;
            }
        }

        private static long CreateOriginatorId()
        {
            long id;
            do id = RandomGenerator.Int64();
            while (id == InitialOriginatorId);
            return id;
        }

        private void Init(SharedData<T> sharedData, string uri)
        {
            this.sharedData = sharedData;
            this.uri = uri;
            updateProcessor = new ProcessingEndpoint<DistributedDataUpdate>(ProcessUpdate);
            changePublisher = new ProcessingEndpoint<SharedDataUpdateNotification>(PublishChange);
            sharedData.UpdateNotifications.ConnectTo(changePublisher);
        }

        private bool IsNewerThanCurrentState(DateTime updateTimestamp, long updateOriginatorId)
        {
            return updateTimestamp > timestamp || (updateTimestamp == timestamp && updateOriginatorId > timestampOriginatorId);
        }

        private bool ProcessUpdate(DistributedDataUpdate update)
        {
            if (update == null || update.uri != this.uri) return false;

            // Writing with the own originator id lets PublishChange ignore the resulting notification.
            var data = sharedData.GetWriteAccess(this.originatorId);
            bool applied = false;
            try
            {
                if (!IsNewerThanCurrentState(update.timestamp, update.originatorId)) return false;
                if (!JsonHelper.DefaultDeserializer.TryDeserialize(update.serializedData, out T value))
                {
                    OptLog.ERROR()?.Build($"Failed deserializing data from distribution! Uri={uri}");
                    return false;
                }
                data.SetValue(value);
                timestamp = update.timestamp;
                timestampOriginatorId = update.originatorId;
                applied = true;
                return true;
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build($"Failed deserializing data from distribution! Uri={uri}", e);
                return false;
            }
            finally
            {
                if (!applied) data.SuppressPublishUpdate();
                data.Dispose();
            }
        }

        private bool PublishChange(SharedDataUpdateNotification change)
        {
            if (change.originatorId == this.originatorId) return false;

            DistributedDataUpdate update;
            // The write lock makes stamping and serializing atomic. Sending happens after releasing it:
            // sending synchronously into another instance while holding a lock deadlocks concurrent writers.
            var data = sharedData.GetWriteAccess(this.originatorId);
            try
            {
                data.SuppressPublishUpdate();
                DateTime now = AppTime.Now;
                if (now <= timestamp) now = timestamp.AddTicks(1);
                timestamp = now;
                timestampOriginatorId = this.originatorId;

                if (updateSender.CountConnectedSinks == 0) return false;
                string json = JsonHelper.DefaultSerializer.Serialize(data.Value);
                update = new DistributedDataUpdate(json, uri, now, this.originatorId);
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build($"Failed serializing data for distribution! Uri={uri}", e);
                return false;
            }
            finally
            {
                data.Dispose();
            }

            try
            {
                updateSender.Send(update);
                return true;
            }
            catch (Exception e)
            {
                OptLog.ERROR()?.Build($"Failed sending data for distribution! Uri={uri}", e);
                return false;
            }
        }
    }

    /// <summary>
    /// A serialized state of a <see cref="DistributedData{T}"/>, exchanged between instances with the same uri.
    /// </summary>
    public class DistributedDataUpdate
    {
        /// <summary>The value serialized as JSON.</summary>
        public readonly string serializedData;
        /// <summary>Identifies the distributed data.</summary>
        public readonly string uri;
        /// <summary>The time of the change.</summary>
        public readonly DateTime timestamp;
        /// <summary>Identifies the sending instance; breaks ties between updates with the same <see cref="timestamp"/>.</summary>
        public readonly long originatorId;

        /// <summary>
        /// Creates an update without originator id (0).
        /// </summary>
        /// <param name="serializedData">The value serialized as JSON.</param>
        /// <param name="uri">Identifies the distributed data.</param>
        /// <param name="timestamp">The time of the change.</param>
        public DistributedDataUpdate(string serializedData, string uri, DateTime timestamp)
            : this(serializedData, uri, timestamp, 0)
        {
        }

        /// <summary>
        /// Creates an update.
        /// </summary>
        /// <param name="serializedData">The value serialized as JSON.</param>
        /// <param name="uri">Identifies the distributed data.</param>
        /// <param name="timestamp">The time of the change.</param>
        /// <param name="originatorId">Identifies the sending instance.</param>
        public DistributedDataUpdate(string serializedData, string uri, DateTime timestamp, long originatorId)
        {
            this.serializedData = serializedData;
            this.uri = uri;
            this.timestamp = timestamp;
            this.originatorId = originatorId;
        }
    }
}
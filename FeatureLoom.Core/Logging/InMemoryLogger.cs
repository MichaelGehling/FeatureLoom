using FeatureLoom.Collections;
using FeatureLoom.MessageFlow;
using FeatureLoom.Synchronization;
using System.Threading.Tasks;

namespace FeatureLoom.Logging
{
    /// <summary>
    /// A message sink that keeps the most recent <see cref="LogMessage"/>s in a circular buffer, e.g. for tests or for
    /// showing recent log entries in a UI. Other message types are ignored.
    /// </summary>
    public class InMemoryLogger : IMessageSink
    {
        private CircularLogBuffer<LogMessage> buffer;

        /// <summary>
        /// Creates an in-memory logger.
        /// </summary>
        /// <param name="bufferSize">The number of messages kept; older messages are overwritten.</param>
        public InMemoryLogger(int bufferSize)
        {
            buffer = new CircularLogBuffer<LogMessage>(bufferSize);
        }

        /// <inheritdoc/>
        public void Post<M>(in M message)
        {
            if (message is LogMessage logMessage) buffer.Add(logMessage);
        }

        /// <inheritdoc/>
        public void Post<M>(M message)
        {
            Post(in message);
        }

        /// <inheritdoc/>
        public Task PostAsync<M>(M message)
        {
            Post(in message);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Returns the buffered messages, oldest first.
        /// </summary>
        /// <returns>A new array with all messages still available in the buffer.</returns>
        public LogMessage[] GetAllLogMessages()
        {
            return buffer.GetAllAvailable(0, out _, out _);            
        }
    }
}
using FeatureLoom.MessageFlow;
using System;
using FeatureLoom.Storages;
using FeatureLoom.Extensions;
using FeatureLoom.DependencyInversion;

namespace FeatureLoom.Logging
{
    /// <summary>
    /// The logging hub behind the static <see cref="Log"/> facade (accessed via <c>Service&lt;LogService&gt;</c>).
    /// All messages go into <see cref="LogSink"/> and are distributed to two sources:
    /// <see cref="QueuedLogSource"/> delivers asynchronously via a queue (default: <see cref="DefaultConsoleLogger"/>), so slow sinks do not block the caller;
    /// <see cref="SyncLogSource"/> delivers synchronously in the caller's thread (default: <see cref="DefaultFileLogger"/>, which queues internally).
    /// Further sinks can be connected to both sources.
    /// </summary>
    public class LogService
    {
        /// <summary>The console logger connected to <see cref="QueuedLogSource"/> on construction. Replacing the property does not rewire the connection.</summary>
        public ConsoleLogger DefaultConsoleLogger { get; set; }
        /// <summary>The file logger connected to <see cref="SyncLogSource"/> on construction. Replacing the property does not rewire the connection.</summary>
        public FileLogger DefaultFileLogger { get; set; }

        readonly Forwarder<LogMessage> logSink = new Forwarder<LogMessage>();
        readonly QueueForwarder queueLogForwarder = new QueueForwarder(1, 1000, 10, 100_000, TimeSpan.Zero, true);
        readonly Forwarder<LogMessage> syncLogForwarder = new Forwarder<LogMessage>();
        readonly Config settings = new Config();

        /// <summary>
        /// Creates the service with a default <see cref="ConsoleLogger"/> and a default <see cref="FileLogger"/> (which starts writing to <c>logs/log.txt</c>).
        /// </summary>
        public LogService()
        {
            DefaultConsoleLogger = new ConsoleLogger();
            DefaultFileLogger = new FileLogger();

            logSink.ConnectTo(queueLogForwarder);
            logSink.ConnectTo(syncLogForwarder);
            queueLogForwarder.ConnectTo(DefaultConsoleLogger);
            syncLogForwarder.ConnectTo(DefaultFileLogger);
        }

        /// <summary>Source that forwards all log messages asynchronously via a queue. Use it for sinks that may be slow (e.g. console, network).</summary>
        public IMessageSource QueuedLogSource => queueLogForwarder;
        /// <summary>Source that forwards all log messages synchronously in the logging thread. Connected sinks must be fast and non-blocking.</summary>
        public IMessageSource<LogMessage> SyncLogSource => syncLogForwarder;
        /// <summary>Entry point of the logging flow; messages posted here are distributed to both sources.</summary>
        public IMessageSink<LogMessage> LogSink => logSink;
        /// <summary>The settings of this service.</summary>
        public Config Settings => settings;

        /// <summary>Sends a prepared log message into <see cref="LogSink"/>.</summary>
        /// <param name="msg">The message to send.</param>
        public void SendLogMessage(in LogMessage msg)
        {
            logSink.Post(in msg);
        }

        /// <summary>Logs a message with level <see cref="Loglevel.IMPORTANT"/> that passes every level filter.</summary>
        /// <param name="contextHandle">Handle of the object the message relates to; used as log context.</param>
        /// <param name="shortText">The message text.</param>
        /// <param name="detailText">Optional details.</param>
        /// <param name="addStackTrace">If true, the current stack trace is appended to the details.</param>
        /// <param name="caller">Filled in by the compiler.</param>
        /// <param name="sourceFile">Filled in by the compiler.</param>
        /// <param name="sourceLine">Filled in by the compiler.</param>
        public void FORCE(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.IMPORTANT, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message with level <see cref="Loglevel.CRITICAL"/>. A stack trace is also added if <see cref="Config.addStackTraceToErrors"/> is set.</summary>
        /// <inheritdoc cref="FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public void CRITICAL(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace || settings.addStackTraceToErrors) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.CRITICAL, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message with level <see cref="Loglevel.ERROR"/>. A stack trace is also added if <see cref="Config.addStackTraceToErrors"/> is set.</summary>
        /// <inheritdoc cref="FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public void ERROR(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace || settings.addStackTraceToErrors) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.ERROR, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message with level <see cref="Loglevel.WARNING"/>.</summary>
        /// <inheritdoc cref="FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public void WARNING(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.WARNING, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message with level <see cref="Loglevel.INFO"/>.</summary>
        /// <inheritdoc cref="FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public void INFO(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.INFO, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message with level <see cref="Loglevel.DEBUG"/>.</summary>
        /// <inheritdoc cref="FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public void DEBUG(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.DEBUG, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message with level <see cref="Loglevel.TRACE"/>.</summary>
        /// <inheritdoc cref="FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public void TRACE(ObjectHandle contextHandle,
                          string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.TRACE, shortText, detailText, contextHandle.ToString(), caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.IMPORTANT"/> that passes every level filter.</summary>
        /// <param name="shortText">The message text.</param>
        /// <param name="detailText">Optional details.</param>
        /// <param name="addStackTrace">If true, the current stack trace is appended to the details.</param>
        /// <param name="caller">Filled in by the compiler.</param>
        /// <param name="sourceFile">Filled in by the compiler.</param>
        /// <param name="sourceLine">Filled in by the compiler.</param>
        public void FORCE(string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.IMPORTANT, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.CRITICAL"/>. A stack trace is also added if <see cref="Config.addStackTraceToErrors"/> is set.</summary>
        /// <inheritdoc cref="FORCE(string, string, bool, string, string, int)"/>
        public void CRITICAL(string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace || settings.addStackTraceToErrors) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.CRITICAL, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.ERROR"/>. A stack trace is also added if <see cref="Config.addStackTraceToErrors"/> is set.</summary>
        /// <inheritdoc cref="FORCE(string, string, bool, string, string, int)"/>
        public void ERROR(string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace || settings.addStackTraceToErrors) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.ERROR, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.WARNING"/>.</summary>
        /// <inheritdoc cref="FORCE(string, string, bool, string, string, int)"/>
        public void WARNING(string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.WARNING, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.INFO"/>.</summary>
        /// <inheritdoc cref="FORCE(string, string, bool, string, string, int)"/>
        public void INFO(string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.INFO, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.DEBUG"/>.</summary>
        /// <inheritdoc cref="FORCE(string, string, bool, string, string, int)"/>
        public void DEBUG(string shortText,
                          string detailText = "",
                          bool addStackTrace = false,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.DEBUG, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        /// <summary>Logs a message without context with level <see cref="Loglevel.TRACE"/>.</summary>
        /// <inheritdoc cref="FORCE(string, string, bool, string, string, int)"/>
        public void TRACE(string shortText,
                                 string detailText = "",
                                 bool addStackTrace = false,
                                 [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                                 [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                                 [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            if (addStackTrace) detailText = AppendStackTrace(detailText);
            SendLogMessage(new LogMessage(Loglevel.TRACE, shortText, detailText, default, caller, sourceFile, sourceLine));
        }

        private static readonly string[] loggingFrameMarkers = { "System.Environment.", "FeatureLoom.Logging.LogService.", "FeatureLoom.Logging.Log." };

        private static string AppendStackTrace(string detailText)
        {
            string stackTrace = Environment.StackTrace;
            // Skip the leading frames of Environment, LogService and the Log facade, so the trace starts at the caller.
            int start = 0;
            while (start < stackTrace.Length)
            {
                int end = stackTrace.IndexOf('\n', start);
                if (end < 0) end = stackTrace.Length;
                if (!ContainsAny(stackTrace, start, end - start, loggingFrameMarkers)) break;
                start = end + 1;
            }
            if (start > 0) stackTrace = start < stackTrace.Length ? stackTrace.Substring(start) : "";
            return detailText.EmptyOrNull() ? stackTrace : detailText + "\n" + stackTrace;
        }

        private static bool ContainsAny(string text, int start, int length, string[] markers)
        {
            foreach (var marker in markers)
            {
                if (text.IndexOf(marker, start, length, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// Executes an action and logs an exception it throws.
        /// </summary>
        /// <param name="actionDescription">Description of the action used in the log messages; null uses "Action".</param>
        /// <param name="action">The action to execute.</param>
        /// <param name="logActionStart">If true, an INFO message is logged before the action starts.</param>
        /// <param name="logActionFinished">If true, an INFO message is logged after the action finished without exception.</param>
        /// <param name="rethrowException">If true, the exception is rethrown after logging; otherwise it is swallowed.</param>
        /// <param name="exceptionLogLevel">The level of the message logged for an exception.</param>
        public void LogOnException(string actionDescription, Action action, bool logActionStart = false, bool logActionFinished = false, bool rethrowException = true, Loglevel exceptionLogLevel = Loglevel.ERROR)
        {
            actionDescription = actionDescription ?? "Action";
            if (logActionStart) INFO($"Starting: {actionDescription}.");
            try
            {
                action();
            }
            catch (Exception e)
            {
                SendLogMessage(new LogMessage(exceptionLogLevel, $"Exception occured while: {actionDescription}! {(rethrowException ? "" : "(Process will continue.)")}", e.ToString()));
                if (rethrowException) throw;
            }

            if (logActionFinished) INFO($"Finished: {actionDescription}.");
        }

        /// <summary>
        /// Settings of the <see cref="LogService"/>. They are read on every call, but not loaded from storage automatically;
        /// call <c>Log.Settings.TryUpdateFromStorage(false)</c> to load them.
        /// </summary>
        public class Config : Configuration
        {
            /// <summary>If true, every ERROR and CRITICAL message gets the current stack trace appended to its details.</summary>
            public bool addStackTraceToErrors = false;
        }
    }
}
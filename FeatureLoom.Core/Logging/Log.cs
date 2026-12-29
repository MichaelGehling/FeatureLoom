using FeatureLoom.MessageFlow;
using FeatureLoom.Helpers;
using System;
using FeatureLoom.Storages;
using FeatureLoom.Extensions;
using System.Runtime.CompilerServices;
using FeatureLoom.DependencyInversion;

namespace FeatureLoom.Logging
{
    /// <summary>
    /// Static facade for simple logging via the current <see cref="LogService"/> instance (<c>Service&lt;LogService&gt;.Instance</c>).
    /// Every call creates and sends a <see cref="LogMessage"/>; level filtering happens in the connected loggers.
    /// For logging with near-zero cost for disabled levels use <see cref="OptLog"/>.
    /// </summary>
    public static class Log
    {
        /// <inheritdoc cref="LogService.DefaultConsoleLogger"/>
        public static ConsoleLogger DefaultConsoleLogger { get => Service<LogService>.Instance.DefaultConsoleLogger; set => Service<LogService>.Instance.DefaultConsoleLogger = value; }
        /// <inheritdoc cref="LogService.DefaultFileLogger"/>
        public static FileLogger DefaultFileLogger { get => Service<LogService>.Instance.DefaultFileLogger; set => Service<LogService>.Instance.DefaultFileLogger = value; }

        /// <inheritdoc cref="LogService.LogSink"/>
        public static IMessageSink<LogMessage> LogSink => Service<LogService>.Instance.LogSink;

        /// <inheritdoc cref="LogService.QueuedLogSource"/>
        public static IMessageSource QueuedLogSource => Service<LogService>.Instance.QueuedLogSource;

        /// <inheritdoc cref="LogService.Settings"/>
        public static LogService.Config Settings => Service<LogService>.Instance.Settings;

        /// <inheritdoc cref="LogService.SyncLogSource"/>
        public static IMessageSource<LogMessage> SyncLogSource => Service<LogService>.Instance.SyncLogSource;

        /// <inheritdoc cref="LogService.CRITICAL(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void CRITICAL(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.CRITICAL(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.CRITICAL(string, string, bool, string, string, int)"/>
        public static void CRITICAL(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.CRITICAL(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.DEBUG(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void DEBUG(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.DEBUG(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.DEBUG(string, string, bool, string, string, int)"/>
        public static void DEBUG(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.DEBUG(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.ERROR(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void ERROR(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.ERROR(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.ERROR(string, string, bool, string, string, int)"/>
        public static void ERROR(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.ERROR(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.FORCE(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void FORCE(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.FORCE(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.FORCE(string, string, bool, string, string, int)"/>
        public static void FORCE(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.FORCE(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.INFO(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void INFO(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.INFO(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.INFO(string, string, bool, string, string, int)"/>
        public static void INFO(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.INFO(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.LogOnException(string, Action, bool, bool, bool, Loglevel)"/>
        public static void LogOnException(string actionDescription, Action action, bool logActionStart = false, bool logActionFinished = false, bool rethrowException = true, Loglevel exceptionLogLevel = Loglevel.ERROR)
        {
            Service<LogService>.Instance.LogOnException(actionDescription, action, logActionStart, logActionFinished, rethrowException, exceptionLogLevel);
        }

        /// <inheritdoc cref="LogService.SendLogMessage(in LogMessage)"/>
        public static void SendLogMessage(in LogMessage msg)
        {
            Service<LogService>.Instance.SendLogMessage(in msg);
        }

        /// <inheritdoc cref="LogService.TRACE(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void TRACE(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.TRACE(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.TRACE(string, string, bool, string, string, int)"/>
        public static void TRACE(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.TRACE(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.WARNING(ObjectHandle, string, string, bool, string, string, int)"/>
        public static void WARNING(ObjectHandle contextHandle, string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.WARNING(contextHandle, shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }

        /// <inheritdoc cref="LogService.WARNING(string, string, bool, string, string, int)"/>
        public static void WARNING(string shortText, string detailText = "", bool addStackTrace = false, [CallerMemberName] string caller = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            Service<LogService>.Instance.WARNING(shortText, detailText, addStackTrace, caller, sourceFile, sourceLine);
        }
    }
}
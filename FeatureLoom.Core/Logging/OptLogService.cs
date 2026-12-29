#nullable enable

using FeatureLoom.Collections;
using FeatureLoom.DependencyInversion;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;
using FeatureLoom.Serialization;
using FeatureLoom.Storages;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace FeatureLoom.Logging;


/// <summary>
/// The service behind the static <see cref="OptLog"/> facade (accessed via <c>Service&lt;OptLogService&gt;</c>).
/// It decides already at the call site whether a message would be logged: the level methods (e.g. <see cref="ERROR"/>)
/// return a pooled <see cref="FilteredLogger"/> if the message passes, or null otherwise. Used with the null-conditional
/// operator (<c>OptLog.DEBUG()?.Build($"...")</c>), a disabled message costs neither formatting nor allocation.
/// <para>
/// Filtering: a level up to <see cref="Settings.globalLogLevel"/> is logged unless a blacklist filter matches;
/// a less important level is only logged if a whitelist filter matches. Passed messages are sent via <see cref="LogService"/>.
/// </para>
/// </summary>
public class OptLogService
{
    /// <summary>
    /// Settings of the <see cref="OptLogService"/>, applied via <see cref="ApplySettings"/>.
    /// They are not loaded from storage automatically; to use the storage, load them explicitly before applying them:
    /// <code>var settings = new OptLogService.Settings(); settings.TryUpdateFromStorage(false); OptLog.ApplySettings(settings);</code>
    /// </summary>
    public class Settings : Configuration
    {
        /// <summary>Filters that enable messages with a level less important than <see cref="globalLogLevel"/>.</summary>
        public List<LogFilterSettings> whiteListFilterSettings = new List<LogFilterSettings>();
        /// <summary>Filters that suppress messages with a level up to <see cref="globalLogLevel"/>.</summary>
        public List<LogFilterSettings> blackListFilterSettings = new List<LogFilterSettings>();
        /// <summary>Least important level that is logged by default.</summary>
        public Loglevel globalLogLevel = Loglevel.INFO;
        /// <summary>Levels that automatically get the current stack trace appended to the details.</summary>
        public List<Loglevel> logLevelsToAddStackTrace = new List<Loglevel> { Loglevel.ERROR, Loglevel.CRITICAL };
        /// <summary>If true, calling <c>Build</c> on a null logger (missing <c>?.</c>) logs a warning.</summary>
        public bool logOnWrongUsage = true;
    }
    internal Settings settings = new Settings();
    
    LazyValue<AsyncLocal<string?>> roamingContext;
    LogFilter[] whiteListFilters_IMPORTANT = [];
    LogFilter[] blackListFilters_IMPORTANT = [];
    LogFilter[] whiteListFilters_CRITICAL = [];
    LogFilter[] blackListFilters_CRITICAL = [];
    LogFilter[] whiteListFilters_ERROR = [];
    LogFilter[] blackListFilters_ERROR = [];
    LogFilter[] whiteListFilters_WARNING = [];
    LogFilter[] blackListFilters_WARNING = [];
    LogFilter[] whiteListFilters_INFO = [];
    LogFilter[] blackListFilters_INFO = [];
    LogFilter[] whiteListFilters_DEBUG = [];
    LogFilter[] blackListFilters_DEBUG = [];
    LogFilter[] whiteListFilters_TRACE = [];
    LogFilter[] blackListFilters_TRACE = [];
    int globalLogLevel = Loglevel.INFO.ToInt();
    static int loglevel_IMPORTANT = Loglevel.IMPORTANT.ToInt();
    static int loglevel_CRITICAL = Loglevel.CRITICAL.ToInt();
    static int loglevel_ERROR = Loglevel.ERROR.ToInt();
    static int loglevel_WARNING = Loglevel.WARNING.ToInt();
    static int loglevel_INFO = Loglevel.INFO.ToInt();
    static int loglevel_DEBUG = Loglevel.DEBUG.ToInt();
    static int loglevel_TRACE = Loglevel.TRACE.ToInt();

    MicroLock filtersLock = new MicroLock();

    /// <summary>Creates the service with the given settings.</summary>
    /// <param name="settings">The settings; null uses the defaults.</param>
    public OptLogService(Settings settings)
    {
        ApplySettings(settings);        
        SharedPool<FilteredLogger>.TryInit(() => new FilteredLogger(), logger => logger.Reset());
    }

    /// <summary>Creates the service with default settings.</summary>
    public OptLogService()
    {
        ApplySettings(null);
        SharedPool<FilteredLogger>.TryInit(() => new FilteredLogger(), logger => logger.Reset());
    }

    /// <summary>
    /// Replaces the current settings, including all filters previously added via <see cref="AddWhiteListFilter"/> or <see cref="AddBlackListFilter"/>.
    /// </summary>
    /// <param name="settings">The new settings; null uses the defaults.</param>
    public void ApplySettings(Settings? settings)
    {
        if (settings == null) settings = new Settings();
        this.settings = settings;
        globalLogLevel = settings.globalLogLevel.ToInt();
        using (filtersLock.Lock())
        {
            // Materialized once, so all levels share the same filter instances.
            var whiteListFilters = settings.whiteListFilterSettings.Select(filterSettings => new LogFilter(this, filterSettings)).ToArray();
            whiteListFilters_IMPORTANT = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.IMPORTANT)).ToArray();
            whiteListFilters_CRITICAL = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.CRITICAL)).ToArray();
            whiteListFilters_ERROR = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.ERROR)).ToArray();
            whiteListFilters_WARNING = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.WARNING)).ToArray();
            whiteListFilters_INFO = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.INFO)).ToArray();
            whiteListFilters_DEBUG = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.DEBUG)).ToArray();
            whiteListFilters_TRACE = whiteListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.TRACE)).ToArray();

            var blackListFilters = settings.blackListFilterSettings.Select(filterSettings => new LogFilter(this, filterSettings)).ToArray();
            blackListFilters_IMPORTANT = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.IMPORTANT)).ToArray();
            blackListFilters_CRITICAL = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.CRITICAL)).ToArray();
            blackListFilters_ERROR = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.ERROR)).ToArray();
            blackListFilters_WARNING = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.WARNING)).ToArray();
            blackListFilters_INFO = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.INFO)).ToArray();
            blackListFilters_DEBUG = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.DEBUG)).ToArray();
            blackListFilters_TRACE = blackListFilters.Where(filter => filter.MatchesLogLevel(Loglevel.TRACE)).ToArray();
        }
    }

    /// <summary>
    /// The "roaming" log context of the current async flow (stored in an <see cref="AsyncLocal{T}"/>). It is used for
    /// messages without an explicit context and flows into called and awaited code.
    /// </summary>
    public string? LogContext
    {
        get => roamingContext.Exists ? roamingContext.Obj.Value : null;
        set
        {
            roamingContext.Obj.Value = value;
        }
    }

    /// <summary>Least important level that is logged without a whitelist filter.</summary>
    public Loglevel GlobalLoglevel => settings.globalLogLevel;

    /// <summary>Adds a filter that enables matching messages with a level less important than the global level.</summary>
    /// <param name="logFilterSettings">The filter criteria.</param>
    public void AddWhiteListFilter(LogFilterSettings logFilterSettings)
    {
        LogFilter logFilter = new LogFilter(this, logFilterSettings);
        using (filtersLock.Lock())
        {
            if (logFilter.MatchesLogLevel(Loglevel.IMPORTANT)) whiteListFilters_IMPORTANT = whiteListFilters_IMPORTANT.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.CRITICAL)) whiteListFilters_CRITICAL = whiteListFilters_CRITICAL.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.ERROR)) whiteListFilters_ERROR = whiteListFilters_ERROR.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.WARNING)) whiteListFilters_WARNING = whiteListFilters_WARNING.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.INFO)) whiteListFilters_INFO = whiteListFilters_INFO.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.DEBUG)) whiteListFilters_DEBUG = whiteListFilters_DEBUG.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.TRACE)) whiteListFilters_TRACE = whiteListFilters_TRACE.AddToCopy(logFilter);
        }
    }


    /// <summary>Adds a filter that suppresses matching messages with a level up to the global level.</summary>
    /// <param name="logFilterSettings">The filter criteria.</param>
    public void AddBlackListFilter(LogFilterSettings logFilterSettings)
    {
        LogFilter logFilter = new LogFilter(this, logFilterSettings);
        using (filtersLock.Lock())
        {
            if (logFilter.MatchesLogLevel(Loglevel.IMPORTANT)) blackListFilters_IMPORTANT = blackListFilters_IMPORTANT.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.CRITICAL)) blackListFilters_CRITICAL = blackListFilters_CRITICAL.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.ERROR)) blackListFilters_ERROR = blackListFilters_ERROR.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.WARNING)) blackListFilters_WARNING = blackListFilters_WARNING.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.INFO)) blackListFilters_INFO = blackListFilters_INFO.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.DEBUG)) blackListFilters_DEBUG = blackListFilters_DEBUG.AddToCopy(logFilter);
            if (logFilter.MatchesLogLevel(Loglevel.TRACE)) blackListFilters_TRACE = blackListFilters_TRACE.AddToCopy(logFilter);
        }
    }

    /// <summary>
    /// Criteria of a white- or blacklist filter. A filter matches a message if all set criteria match; unset (null) criteria are ignored.
    /// Masks support the wildcards <c>*</c> and <c>?</c>.
    /// </summary>
    public class LogFilterSettings
    {
        /// <summary>Most important level the filter applies to (e.g. ERROR excludes CRITICAL and IMPORTANT).</summary>
        public Loglevel? minloglevel;
        /// <summary>Least important level the filter applies to (e.g. DEBUG excludes TRACE).</summary>
        public Loglevel? maxloglevel;
        /// <summary>Mask for the full path of the calling source file, e.g. <c>*MyComponent.cs</c>.</summary>
        public string? sourceFileMask = null;
        /// <summary>Mask for the name of the calling member.</summary>
        public string? methodMask = null;
        /// <summary>Lowest matching source line.</summary>
        public int? minLine;
        /// <summary>Highest matching source line.</summary>
        public int? maxLine;
        /// <summary>Mask for the log context (explicit or roaming). Messages without context never match.</summary>
        public string? contextMask;
    }

    class LogFilter
    {
        OptLogService parent;
        LogFilterSettings settings;

        public LogFilter(OptLogService parent, LogFilterSettings settings)
        {
            this.parent = parent;
            this.settings = settings;
        }

        public bool MatchesLogLevel(Loglevel loglevel)
        {
            if (settings.maxloglevel.HasValue && loglevel > settings.maxloglevel) return false;
            if (settings.minloglevel.HasValue && loglevel < settings.minloglevel) return false;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Check(string method, string sourceFile, int sourceLine, ref string? logContext)
        {
            if (settings.sourceFileMask != null && !sourceFile.MatchesWildcardPattern(settings.sourceFileMask)) return false;
            if (settings.methodMask != null && !method.MatchesWildcardPattern(settings.methodMask)) return false;
            if (settings.minLine.HasValue && sourceLine < settings.minLine.Value) return false;
            if (settings.maxLine.HasValue && sourceLine > settings.maxLine.Value) return false;
            if (settings.contextMask != null)
            {
                if (logContext == null && parent.roamingContext.Exists) logContext = parent.roamingContext.Obj.Value;
                // A message without any context never matches a context mask, so a context blacklist does not suppress it.
                if (logContext == null || !logContext.MatchesWildcardPattern(settings.contextMask)) return false;
            }

            return true;
        }
    }

    /// <summary>
    /// A pooled logger returned for a message that passed the filters. Complete it with one of the
    /// <see cref="FilteredLoggerExtension"/> <c>Build</c>/<c>Send</c> methods, which send the message and return the logger to the pool.
    /// Do not keep or reuse the instance afterwards. If no message is built, dispose it to return it to the pool.
    /// </summary>
    public class FilteredLogger : IDisposable
    {
        internal OptLogService? parent;
        internal int logLevelValue;
        string? logContext;
        string method = "";
        string sourceFile = "";
        int sourceLine;

        /// <summary>Returns the logger to the pool without sending a message.</summary>
        public void Dispose()
        {
            logContext = default;
            parent = default;
            if (SharedPool<FilteredLogger>.IsInitialized) SharedPool<FilteredLogger>.Return(this);
        }

        internal void Reset()
        {
            parent = default;
            logContext = default;
            method = "";
            sourceFile = "";
            sourceLine = 0;
        }

        internal void Prepare(OptLogService parent, int logLevelValue, string? logContext, string method, string sourceFile, int sourceLine)
        {
            this.parent = parent;
            this.logLevelValue = logLevelValue;
            this.logContext = logContext;
            this.method = method;
            this.sourceFile = sourceFile;
            this.sourceLine = sourceLine;
        }

        internal void ActuallyBuild(string message, string? detailText, Loglevel loglevel)
        {                        
            var logMessage = new LogMessage(loglevel, message, detailText, logContext, method, sourceFile, sourceLine);
            Service<LogService>.Instance.SendLogMessage(in logMessage);
        }

        internal void SendLogMessage(in LogMessage logMessage)
        {
            Service<LogService>.Instance.SendLogMessage(in logMessage);
        }
    }

    /// <summary>
    /// Returns a logger for a message with level <see cref="Loglevel.IMPORTANT"/> if it passes the filters; otherwise null.
    /// Use with the null-conditional operator: <c>IMPORTANT()?.Build("...")</c>.
    /// </summary>
    /// <param name="logContext">Optional context; if null, the roaming <see cref="LogContext"/> is used.</param>
    /// <param name="method">Filled in by the compiler.</param>
    /// <param name="sourceFile">Filled in by the compiler.</param>
    /// <param name="sourceLine">Filled in by the compiler.</param>
    /// <returns>A pooled logger, or null if the message is filtered out.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? IMPORTANT(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_IMPORTANT, whiteListFilters_IMPORTANT, loglevel_IMPORTANT, logContext);
    }

    /// <summary>Returns a logger for a message with level <see cref="Loglevel.CRITICAL"/> if it passes the filters; otherwise null.</summary>
    /// <inheritdoc cref="IMPORTANT"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? CRITICAL(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_CRITICAL, whiteListFilters_CRITICAL, loglevel_CRITICAL, logContext);
    }

    /// <summary>Returns a logger for a message with level <see cref="Loglevel.ERROR"/> if it passes the filters; otherwise null.</summary>
    /// <inheritdoc cref="IMPORTANT"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? ERROR(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_ERROR, whiteListFilters_ERROR, loglevel_ERROR, logContext);
    }

    /// <summary>Returns a logger for a message with level <see cref="Loglevel.WARNING"/> if it passes the filters; otherwise null.</summary>
    /// <inheritdoc cref="IMPORTANT"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? WARNING(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_WARNING, whiteListFilters_WARNING, loglevel_WARNING, logContext);
    }

    /// <summary>Returns a logger for a message with level <see cref="Loglevel.INFO"/> if it passes the filters; otherwise null.</summary>
    /// <inheritdoc cref="IMPORTANT"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? INFO(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_INFO, whiteListFilters_INFO, loglevel_INFO, logContext);
    }

    /// <summary>Returns a logger for a message with level <see cref="Loglevel.DEBUG"/> if it passes the filters; otherwise null.</summary>
    /// <inheritdoc cref="IMPORTANT"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? DEBUG(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_DEBUG, whiteListFilters_DEBUG, loglevel_DEBUG, logContext);
    }

    /// <summary>Returns a logger for a message with level <see cref="Loglevel.TRACE"/> if it passes the filters; otherwise null.</summary>
    /// <inheritdoc cref="IMPORTANT"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? TRACE(string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_TRACE, whiteListFilters_TRACE, loglevel_TRACE, logContext);
    }

    /// <summary>Returns a logger for a message with the given level if it passes the filters; otherwise null.</summary>
    /// <param name="loglevel">The level of the message; undefined values return null.</param>
    /// <param name="logContext">Optional context; if null, the roaming <see cref="LogContext"/> is used.</param>
    /// <param name="method">Filled in by the compiler.</param>
    /// <param name="sourceFile">Filled in by the compiler.</param>
    /// <param name="sourceLine">Filled in by the compiler.</param>
    /// <returns>A pooled logger, or null if the message is filtered out.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FilteredLogger? WithLevel(Loglevel loglevel, string? logContext = default, [CallerMemberName] string method = "", [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = -1)
    {
        switch (loglevel)
        {
            case Loglevel.TRACE: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_TRACE, whiteListFilters_TRACE, loglevel_TRACE, logContext);
            case Loglevel.DEBUG: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_DEBUG, whiteListFilters_DEBUG, loglevel_DEBUG, logContext);
            case Loglevel.INFO: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_INFO, whiteListFilters_INFO, loglevel_INFO, logContext);
            case Loglevel.WARNING: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_WARNING, whiteListFilters_WARNING, loglevel_WARNING, logContext);
            case Loglevel.ERROR: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_ERROR, whiteListFilters_ERROR, loglevel_ERROR, logContext);
            case Loglevel.CRITICAL: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_CRITICAL, whiteListFilters_CRITICAL, loglevel_CRITICAL, logContext);
            case Loglevel.IMPORTANT: return LoggerIfPassed(method, sourceFile, sourceLine, blackListFilters_IMPORTANT, whiteListFilters_IMPORTANT, loglevel_IMPORTANT, logContext);
            default: return null;
        }        
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private FilteredLogger? LoggerIfPassed(string method, string sourceFile, int sourceLine, LogFilter[] blackListFilters, LogFilter[] whiteListFilters, int logLevel, string? logContext)
    {
        if (globalLogLevel >= logLevel)
        {
            for (int i = 0; i < blackListFilters.Length; i++)
            {
                if (blackListFilters[i].Check(method, sourceFile, sourceLine, ref logContext)) return null;
            }
            return PrepareLogger(logLevel, logContext, method, sourceFile, sourceLine);
        }
        else
        {
            for (int i = 0; i < whiteListFilters.Length; i++)
            {
                if (whiteListFilters[i].Check(method, sourceFile, sourceLine, ref logContext)) return PrepareLogger(logLevel, logContext, method, sourceFile, sourceLine);
            }
            return null;
        }
    }    

    private FilteredLogger PrepareLogger(int logLevel, string? logContext, string method, string sourceFile, int sourceLine)
    {
        if (logContext == null && roamingContext.Exists)
        {
            var temp = roamingContext.Obj.Value;
            if (temp != null) logContext = temp;
        }
        var logger = SharedPool<FilteredLogger>.Take();
        logger.Prepare(this, logLevel, logContext, method, sourceFile, sourceLine);
        return logger;
    }
}

/// <summary>
/// Methods to complete a message for a <see cref="OptLogService.FilteredLogger"/>. Each sends the message via
/// <see cref="LogService"/> and returns the logger to the pool. Called on null (i.e. without <c>?.</c>), nothing is logged
/// and a warning about the wrong usage is logged instead if <see cref="OptLogService.Settings.logOnWrongUsage"/> is set.
/// </summary>
public static class FilteredLoggerExtension
{

    private static void BuildHelper(OptLogService.FilteredLogger logger, string message, string? detailText, bool addStackTrace)
    {
        EnumHelper.TryFromInt(logger.logLevelValue, out Loglevel loglevel);
        if (!addStackTrace) addStackTrace = logger.parent?.settings.logLevelsToAddStackTrace.Contains(loglevel) ?? false;
        if (addStackTrace)
        {            
            string stackTrace = Environment.StackTrace;
            // Cut off all frames up to and including the Build call; if that frame is missing (e.g. inlined), the full stack trace is kept.
            int buildFrameIndex = stackTrace.IndexOf("FeatureLoom.Logging.FilteredLoggerExtension.Build(");
            if (buildFrameIndex >= 0)
            {
                int buildFrameEnd = stackTrace.IndexOf(Environment.NewLine, buildFrameIndex);
                if (buildFrameEnd >= 0) stackTrace = stackTrace.Substring(buildFrameEnd + Environment.NewLine.Length);
            }
            if (detailText.EmptyOrNull()) detailText = $"LogStacktrace:\n{stackTrace}";
            else detailText = $"{detailText}\n LogStacktrace:\n{stackTrace}";
        }
        logger.ActuallyBuild(message, detailText, loglevel);
        logger.Dispose();
    }

    private static string BuildExceptionDetailText(Exception e)
    {
        return e.StackTrace == null ? $"ExceptionMessage: {e.Message} \n ExceptionStackTrace: n/a" : $"ExceptionMessage: {e.Message} \n ExceptionStackTrace:\n{e.StackTrace}";
    }

    /// <summary>Sends a message with details.</summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="message">The message text.</param>
    /// <param name="addStackTrace">If true, the current stack trace is appended to the details, even if the level is not in <see cref="OptLogService.Settings.logLevelsToAddStackTrace"/>.</param>
    /// <param name="detailText">Details of the message.</param>
    public static void Build(this OptLogService.FilteredLogger? logger, string message, bool addStackTrace, string detailText)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Build(\"My log message\")", "", true);
            return;
        }
        else
        {
            BuildHelper(logger, message, detailText, addStackTrace);
        }
    }

    /// <summary>Sends a message with details.</summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="message">The message text.</param>
    /// <param name="detailText">Details of the message.</param>
    public static void Build(this OptLogService.FilteredLogger? logger, string message, string detailText)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Build(\"My log message\")", "", true);
            return;
        }
        else
        {
            BuildHelper(logger, message, detailText, false);
        }
    }

    /// <summary>Sends a message with the message and stack trace of an exception (the innermost exception if it is wrapped) as details.</summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="message">The message text.</param>
    /// <param name="exception">The exception to describe.</param>
    public static void Build(this OptLogService.FilteredLogger? logger, string message, Exception exception)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Build(\"My log message\")", "", true);
            return;
        }
        else
        {
            Exception e = exception.InnerOrSelf();
            BuildHelper(logger, message, BuildExceptionDetailText(e), false);
        }
    }

    /// <summary>Sends a message with the message and stack trace of an exception (the innermost exception if it is wrapped) as details.</summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="message">The message text.</param>
    /// <param name="addStackTrace">If true, the current stack trace is appended to the details, even if the level is not in <see cref="OptLogService.Settings.logLevelsToAddStackTrace"/>.</param>
    /// <param name="exception">The exception to describe.</param>
    public static void Build(this OptLogService.FilteredLogger? logger, string message, bool addStackTrace, Exception exception)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Build(\"My log message\")", "", true);
            return;
        }
        else
        {
            Exception e = exception.InnerOrSelf();
            BuildHelper(logger, message, BuildExceptionDetailText(e), addStackTrace);
        }
    }

    /// <summary>Sends a message.</summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="message">The message text.</param>
    public static void Build(this OptLogService.FilteredLogger? logger, string message)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Build(\"My log message\")", "", true);
            return;
        }
        else BuildHelper(logger, message, null, false);
    }

    /// <summary>Sends a message, optionally with the current stack trace as details.</summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="message">The message text.</param>
    /// <param name="addStackTrace">If true, the current stack trace is added to the details, even if the level is not in <see cref="OptLogService.Settings.logLevelsToAddStackTrace"/>.</param>
    public static void Build(this OptLogService.FilteredLogger? logger, string message, bool addStackTrace)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Build(\"My log message\")", "", true);
            return;
        }
        else BuildHelper(logger, message, null, addStackTrace);
    }

    /// <summary>
    /// Sends a prepared message as is (its level and caller information are not changed) and returns the logger to the pool.
    /// </summary>
    /// <param name="logger">The logger returned by a level method.</param>
    /// <param name="preparedLogMessage">The message to send.</param>
    public static void Send(this OptLogService.FilteredLogger? logger, in LogMessage preparedLogMessage)
    {
        if (logger == null)
        {
            if (Service<OptLogService>.Instance.settings.logOnWrongUsage) Log.WARNING("OptLog is not used correctly. To improve performance use it with a null check, e.g. OptLog.ERROR()?.Send(MyPreparedMessage)", "", true);
            return;
        }
        else
        {
            logger.SendLogMessage(preparedLogMessage);
            logger.Dispose();
        }
    }
}


     

using FeatureLoom.Extensions;
using FeatureLoom.Time;
using System;
using System.Text;
using System.Threading;

namespace FeatureLoom.Logging
{
    /// <summary>
    /// An immutable log entry that is sent through the logging message flow (see <see cref="LogService"/>).
    /// Time stamp and thread id are captured on construction.
    /// </summary>
    public readonly struct LogMessage
    {
        /// <summary>
        /// Creates a log message. Caller information is filled in by the compiler if not given explicitly.
        /// </summary>
        /// <param name="level">The severity of the message.</param>
        /// <param name="message">The short message text.</param>
        /// <param name="detailText">Optional details (e.g. an exception or stack trace). A non-empty text is prefixed with a new line and indentation.</param>
        /// <param name="logContext">Optional context, e.g. a component name or object handle.</param>
        /// <param name="caller">The calling member.</param>
        /// <param name="sourceFile">The source file of the caller.</param>
        /// <param name="sourceLine">The source line of the caller.</param>
        public LogMessage(Loglevel level,
                          string message,
                          string detailText = null,
                          string logContext = null,
                          [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
                          [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
                          [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            this.message = message;
            this.level = level;
            this.timeStamp = AppTime.Now;
            if (detailText != null && detailText != "") detailText = $"\n  {detailText}";
            this.detailText = detailText;
            this.caller = caller;
            this.sourceFile = sourceFile;
            this.sourceLine = sourceLine;
            this.threadId = Thread.CurrentThread.ManagedThreadId;
            this.logContext = logContext;
        }

        /// <summary>The time (<see cref="AppTime.Now"/>) when the message was created.</summary>
        public readonly DateTime timeStamp;
        /// <summary>The short message text.</summary>
        public readonly string message;
        /// <summary>Optional details; prefixed with a new line and indentation if set.</summary>
        public readonly string detailText;
        /// <summary>The severity of the message.</summary>
        public readonly Loglevel level;
        /// <summary>Optional context of the message; may be null.</summary>
        public readonly string logContext;
        /// <summary>The calling member.</summary>
        public readonly string caller;
        /// <summary>The source file of the caller.</summary>
        public readonly string sourceFile;
        /// <summary>The source line of the caller.</summary>
        public readonly int sourceLine;
        /// <summary>The managed id of the thread that created the message.</summary>
        public readonly int threadId;

        /// <summary>
        /// The composite format used when no format is given. Placeholders: {0} time stamp, {1} level, {2} message,
        /// {3} thread id, {4} context, {5} source file, {6} source line, {7} caller, {8} detail text.
        /// </summary>
        public static string defaultFormat = "| {0} | thrd{3} | {1} | {4} | {7} | {2} | File: {5} Line: {6} | {8} |";
        /// <summary>The time stamp format used when no time stamp format is given.</summary>
        public static string defaultTimeStampFormat = "yyyy-MM-dd HH:mm:ss.fffffff";

        /// <summary>
        /// Formats the message as a string.
        /// </summary>
        /// <param name="format">Composite format (see <see cref="defaultFormat"/> for the placeholders); null or empty uses <see cref="defaultFormat"/>.</param>
        /// <param name="timeStampFormat">Format of the time stamp; null or empty uses <see cref="defaultTimeStampFormat"/>.</param>
        /// <returns>The formatted message.</returns>
        public string Print(string format = null, string timeStampFormat = null)
        {
            return PrintToStringBuilder(null, format, timeStampFormat).ToString();
        }

        /// <summary>
        /// Appends the formatted message to a string builder, which allows reusing the builder to avoid allocations.
        /// </summary>
        /// <param name="sb">The builder to append to; a new one is created if null.</param>
        /// <param name="format">Composite format (see <see cref="defaultFormat"/> for the placeholders); null or empty uses <see cref="defaultFormat"/>.</param>
        /// <param name="timeStampFormat">Format of the time stamp; null or empty uses <see cref="defaultTimeStampFormat"/>.</param>
        /// <returns>The builder the message was appended to.</returns>
        public StringBuilder PrintToStringBuilder(StringBuilder sb = null, string format = null, string timeStampFormat = null)
        {
            if (format == null || format == "") format = defaultFormat;
            if (timeStampFormat == null || timeStampFormat == "") timeStampFormat = defaultTimeStampFormat;
            if (sb == null) sb = new StringBuilder();

            return sb.AppendFormat(format,
                timeStamp.ToString(timeStampFormat),
                level.ToName(),
                message,
                threadId.ToString(),
                logContext ?? "unknown",
                sourceFile,
                sourceLine.ToString(),
                caller,
                detailText ?? "");
        }

        /// <summary>Formats the message with <see cref="defaultFormat"/> and <see cref="defaultTimeStampFormat"/>.</summary>
        public override string ToString()
        {
            return Print();
        }
    }
}
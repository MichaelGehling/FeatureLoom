namespace FeatureLoom.Logging
{
    /// <summary>
    /// Severity of a log message. Lower values are more important: a logger configured with level X
    /// accepts all messages with a level value less than or equal to X.
    /// </summary>
    public enum Loglevel
    {
        /// <summary>Always relevant messages that should pass any level filter (used by <c>Log.FORCE</c>).</summary>
        IMPORTANT = 0,
        /// <summary>Failures that may compromise the whole application.</summary>
        CRITICAL = 1,
        /// <summary>Failures of an operation.</summary>
        ERROR = 2,
        /// <summary>Unexpected situations that are handled but may need attention.</summary>
        WARNING = 3,
        /// <summary>General information about the application flow.</summary>
        INFO = 4,
        /// <summary>Detailed information for debugging.</summary>
        DEBUG = 5,
        /// <summary>Very fine-grained tracing information.</summary>
        TRACE = 6
    }
}
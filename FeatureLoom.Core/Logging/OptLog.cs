using FeatureLoom.DependencyInversion;
using FeatureLoom.Extensions;
using System.Runtime.CompilerServices;

namespace FeatureLoom.Logging;

/// <summary>
/// Static facade for optimized logging via the current <see cref="OptLogService"/> instance (<c>Service&lt;OptLogService&gt;.Instance</c>).
/// The level methods return a logger only if the message passes the filters, so a disabled message costs
/// neither formatting nor allocation when used with the null-conditional operator:
/// <code>OptLog.DEBUG()?.Build($"Processed {count} items");</code>
/// </summary>
public static class OptLog
{
    /// <inheritdoc cref="OptLogService.LogContext"/>
    public static string LogContext { get => Service<OptLogService>.Instance.LogContext; set => Service<OptLogService>.Instance.LogContext = value; }
    /// <inheritdoc cref="OptLogService.GlobalLoglevel"/>
    public static Loglevel GlobalLoglevel => Service<OptLogService>.Instance.GlobalLoglevel;

    /// <inheritdoc cref="OptLogService.AddBlackListFilter"/>
    public static void AddBlackListFilter(OptLogService.LogFilterSettings logFilterSettings) => Service<OptLogService>.Instance.AddBlackListFilter(logFilterSettings);
    /// <inheritdoc cref="OptLogService.AddWhiteListFilter"/>
    public static void AddWhiteListFilter(OptLogService.LogFilterSettings logFilterSettings) => Service<OptLogService>.Instance.AddWhiteListFilter(logFilterSettings);
    /// <inheritdoc cref="OptLogService.ApplySettings"/>
    public static void ApplySettings(OptLogService.Settings settings) => Service<OptLogService>.Instance.ApplySettings(settings);
    /// <inheritdoc cref="OptLogService.CRITICAL"/>
    public static OptLogService.FilteredLogger CRITICAL(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.CRITICAL(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.DEBUG"/>
    public static OptLogService.FilteredLogger DEBUG(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.DEBUG(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.ERROR"/>
    public static OptLogService.FilteredLogger ERROR(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.ERROR(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.IMPORTANT"/>
    public static OptLogService.FilteredLogger IMPORTANT(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.IMPORTANT(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.INFO"/>
    public static OptLogService.FilteredLogger INFO(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.INFO(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.TRACE"/>
    public static OptLogService.FilteredLogger TRACE(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.TRACE(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.WARNING"/>
    public static OptLogService.FilteredLogger WARNING(string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.WARNING(logContext, method, sourceFile, sourceLine);
    /// <inheritdoc cref="OptLogService.WithLevel"/>
    public static OptLogService.FilteredLogger WithLevel(Loglevel loglevel, string logContext = default, [CallerMemberName] string method = null, [CallerFilePath] string sourceFile = null, [CallerLineNumber] int sourceLine = -1) => Service<OptLogService>.Instance.WithLevel(loglevel, logContext, method, sourceFile, sourceLine);
}
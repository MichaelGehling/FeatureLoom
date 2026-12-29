using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace FeatureLoom.Synchronization;

/// <summary>
/// Provides configurable extension methods for awaiting and synchronously waiting on tasks and value tasks,
/// allowing control over context capturing and exception unwrapping behavior.
/// </summary>
/// <remarks>
/// <para>
/// FeatureLoom uses <see cref="ConfiguredAwait(Task, bool?)"/> instead of <c>ConfigureAwait(false)</c> everywhere, so the
/// global switch <see cref="ContinueOnCapturedContextByDefault"/> controls the context capturing of the whole library
/// (and of any user code that also uses <c>ConfiguredAwait</c>). <see cref="UnwrapExceptionsByDefault"/> controls the
/// exception style of <c>WaitConfigured</c> and of <see cref="TaskExtensions"/>' <c>WaitFor</c> methods.
/// </para>
/// <para>
/// Both switches are plain static properties without synchronization. They are meant to be set once at application
/// startup; changing them while other threads are awaiting or waiting affects those calls in a non-deterministic way.
/// </para>
/// <para>
/// The <c>ValueTask</c> overloads are not available in the netstandard2.0 build.
/// </para>
/// </remarks>
public static class AwaitConfig
{
    /// <summary>
    /// Controls the default behavior for continuations after await when using <c>ConfiguredAwait</c> (not <c>ConfigureAwait</c>)
    /// without an explicit argument.
    /// If <c>false</c> (default), continuations will not attempt to marshal back to the captured context,
    /// equivalent to <c>ConfigureAwait(false)</c>.
    /// </summary>
    /// <remarks>
    /// Global and process-wide: setting it to <c>true</c> makes every <c>ConfiguredAwait()</c> in FeatureLoom resume on the
    /// captured <see cref="System.Threading.SynchronizationContext"/>, which re-enables the classic sync-over-async deadlock
    /// for blocking calls on single-threaded contexts (see <see cref="TaskExtensions.Suspend"/>).
    /// </remarks>
    public static bool ContinueOnCapturedContextByDefault { get; set; } = false;

    /// <summary>
    /// Controls the default behavior for exception unwrapping in <c>WaitConfigured</c> and <see cref="TaskExtensions"/>' <c>WaitFor</c> methods,
    /// when they are called without an explicit argument.
    /// If <c>true</c> (default), the original exception is thrown directly; otherwise, it is wrapped in an <see cref="AggregateException"/>.
    /// </summary>
    /// <remarks>Global and process-wide, see the remarks of <see cref="AwaitConfig"/>.</remarks>
    public static bool UnwrapExceptionsByDefault { get; set; } = true;

    /// <summary>
    /// Configures how an await on the task resumes, using <see cref="ContinueOnCapturedContextByDefault"/> or an explicit override.
    /// Use it instead of <c>ConfigureAwait</c>, so the default behavior can be changed globally.
    /// </summary>
    /// <param name="task">The task to await.</param>
    /// <param name="continueOnCapturedContext">
    /// <c>true</c> to resume on the captured context, <c>false</c> to resume on any thread,
    /// <c>null</c> (default) to use <see cref="ContinueOnCapturedContextByDefault"/>.
    /// </param>
    /// <returns>A configured awaitable for the task.</returns>
    public static ConfiguredTaskAwaitable ConfiguredAwait(this Task task, bool? continueOnCapturedContext = null)
    {
        bool useContext = continueOnCapturedContext ?? ContinueOnCapturedContextByDefault;
        return task.ConfigureAwait(useContext);
    }

    /// <summary>
    /// Configures how an await on the task resumes, using <see cref="ContinueOnCapturedContextByDefault"/> or an explicit override.
    /// Use it instead of <c>ConfigureAwait</c>, so the default behavior can be changed globally.
    /// </summary>
    /// <typeparam name="TResult">The result type of the task.</typeparam>
    /// <param name="task">The task to await.</param>
    /// <param name="continueOnCapturedContext">
    /// <c>true</c> to resume on the captured context, <c>false</c> to resume on any thread,
    /// <c>null</c> (default) to use <see cref="ContinueOnCapturedContextByDefault"/>.
    /// </param>
    /// <returns>A configured awaitable for the task.</returns>
    public static ConfiguredTaskAwaitable<TResult> ConfiguredAwait<TResult>(this Task<TResult> task, bool? continueOnCapturedContext = null)
    {
        bool useContext = continueOnCapturedContext ?? ContinueOnCapturedContextByDefault;
        return task.ConfigureAwait(useContext);
    }

#if !NETSTANDARD2_0
    /// <summary>
    /// Configures how an await on the <c>ValueTask</c> resumes, using <see cref="ContinueOnCapturedContextByDefault"/> or an explicit override.
    /// Use it instead of <c>ConfigureAwait</c>, so the default behavior can be changed globally. Not available on netstandard2.0.
    /// </summary>
    /// <param name="task">The ValueTask to await. Like any <c>ValueTask</c>, it must be awaited only once.</param>
    /// <param name="continueOnCapturedContext">
    /// <c>true</c> to resume on the captured context, <c>false</c> to resume on any thread,
    /// <c>null</c> (default) to use <see cref="ContinueOnCapturedContextByDefault"/>.
    /// </param>
    /// <returns>A configured awaitable for the ValueTask.</returns>
    public static ConfiguredValueTaskAwaitable ConfiguredAwait(this ValueTask task, bool? continueOnCapturedContext = null)
    {
        bool useContext = continueOnCapturedContext ?? ContinueOnCapturedContextByDefault;
        return task.ConfigureAwait(useContext);
    }

    /// <summary>
    /// Configures how an await on the <c>ValueTask</c> resumes, using <see cref="ContinueOnCapturedContextByDefault"/> or an explicit override.
    /// Use it instead of <c>ConfigureAwait</c>, so the default behavior can be changed globally. Not available on netstandard2.0.
    /// </summary>
    /// <typeparam name="T">The result type of the ValueTask.</typeparam>
    /// <param name="task">The ValueTask to await. Like any <c>ValueTask</c>, it must be awaited only once.</param>
    /// <param name="continueOnCapturedContext">
    /// <c>true</c> to resume on the captured context, <c>false</c> to resume on any thread,
    /// <c>null</c> (default) to use <see cref="ContinueOnCapturedContextByDefault"/>.
    /// </param>
    /// <returns>A configured awaitable for the ValueTask.</returns>
    public static ConfiguredValueTaskAwaitable<T> ConfiguredAwait<T>(this ValueTask<T> task, bool? continueOnCapturedContext = null)
    {
        bool useContext = continueOnCapturedContext ?? ContinueOnCapturedContextByDefault;
        return task.ConfigureAwait(useContext);
    }
#endif

    /// <summary>
    /// Synchronously waits for the task to complete, using <see cref="UnwrapExceptionsByDefault"/> or an explicit override for exception unwrapping.
    /// </summary>
    /// <param name="task">The task to wait on.</param>
    /// <param name="unwrapException">
    /// If <c>true</c>, the original exception of a failed task is thrown directly;
    /// if <c>false</c>, it is wrapped in an <see cref="AggregateException"/>;
    /// if <c>null</c> (default), <see cref="UnwrapExceptionsByDefault"/> decides.
    /// </param>
    /// <remarks>
    /// Blocking sync-over-async call: it deadlocks if the task's continuation needs the calling thread's
    /// single-threaded <see cref="System.Threading.SynchronizationContext"/>, see <see cref="TaskExtensions.WaitFor(Task, bool?)"/>.
    /// </remarks>
    public static void WaitConfigured(this Task task, bool? unwrapException = null)
    {
        bool unwrap = unwrapException ?? UnwrapExceptionsByDefault;
        if (unwrap)
        {
            task.GetAwaiter().GetResult();
        }
        else
        {
            task.Wait();
        }
    }

    /// <summary>
    /// Synchronously waits for the task to complete and returns the result, using <see cref="UnwrapExceptionsByDefault"/> or an explicit override for exception unwrapping.
    /// </summary>
    /// <typeparam name="TResult">The result type of the task.</typeparam>
    /// <param name="task">The task to wait on.</param>
    /// <param name="unwrapException">
    /// If <c>true</c>, the original exception of a failed task is thrown directly;
    /// if <c>false</c>, it is wrapped in an <see cref="AggregateException"/>;
    /// if <c>null</c> (default), <see cref="UnwrapExceptionsByDefault"/> decides.
    /// </param>
    /// <returns>The result of the completed task.</returns>
    /// <remarks>Blocking sync-over-async call, see <see cref="WaitConfigured(Task, bool?)"/>.</remarks>
    public static TResult WaitConfigured<TResult>(this Task<TResult> task, bool? unwrapException = null)
    {
        bool unwrap = unwrapException ?? UnwrapExceptionsByDefault;
        if (unwrap)
        {
            return task.GetAwaiter().GetResult();
        }
        else
        {
            return task.Result;
        }
    }

#if !NETSTANDARD2_0
    /// <summary>
    /// Synchronously waits for the ValueTask to complete, using <see cref="UnwrapExceptionsByDefault"/> or an explicit override for exception unwrapping.
    /// Not available on netstandard2.0.
    /// </summary>
    /// <param name="task">The ValueTask to wait on. Like any <c>ValueTask</c>, it must be consumed only once.</param>
    /// <param name="unwrapException">
    /// If <c>true</c>, the original exception of a failed task is thrown directly;
    /// if <c>false</c>, it is wrapped in an <see cref="AggregateException"/>;
    /// if <c>null</c> (default), <see cref="UnwrapExceptionsByDefault"/> decides.
    /// </param>
    /// <remarks>
    /// A pending ValueTask is converted to a <see cref="Task"/> to block on it (allocates); a completed one is consumed directly.
    /// Blocking sync-over-async call, see <see cref="WaitConfigured(Task, bool?)"/>.
    /// </remarks>
    public static void WaitConfigured(this ValueTask task, bool? unwrapException = null)
    {
        bool unwrap = unwrapException ?? UnwrapExceptionsByDefault;
        if (unwrap)
        {
            // GetResult() must not be called on a pending ValueTask: one backed by an IValueTaskSource does not block but throws.
            if (task.IsCompleted) task.GetAwaiter().GetResult();
            else task.AsTask().GetAwaiter().GetResult();
        }
        else
        {
            if (task.IsCompleted)
            {
                try { task.GetAwaiter().GetResult(); }
                catch (Exception ex) { throw new AggregateException(ex); }
            }
            else
            {
                task.AsTask().Wait();
            }
        }
    }

    /// <summary>
    /// Synchronously waits for the ValueTask to complete and returns the result, using <see cref="UnwrapExceptionsByDefault"/> or an explicit override for exception unwrapping.
    /// Not available on netstandard2.0.
    /// </summary>
    /// <typeparam name="T">The result type of the ValueTask.</typeparam>
    /// <param name="task">The ValueTask to wait on. Like any <c>ValueTask</c>, it must be consumed only once.</param>
    /// <param name="unwrapException">
    /// If <c>true</c>, the original exception of a failed task is thrown directly;
    /// if <c>false</c>, it is wrapped in an <see cref="AggregateException"/>;
    /// if <c>null</c> (default), <see cref="UnwrapExceptionsByDefault"/> decides.
    /// </param>
    /// <returns>The result of the completed ValueTask.</returns>
    /// <remarks>
    /// A pending ValueTask is converted to a <see cref="Task"/> to block on it (allocates); a completed one is consumed directly.
    /// Blocking sync-over-async call, see <see cref="WaitConfigured(Task, bool?)"/>.
    /// </remarks>
    public static T WaitConfigured<T>(this ValueTask<T> task, bool? unwrapException = null)
    {
        bool unwrap = unwrapException ?? UnwrapExceptionsByDefault;
        if (unwrap)
        {
            // GetResult() must not be called on a pending ValueTask: one backed by an IValueTaskSource does not block but throws.
            if (task.IsCompleted) return task.GetAwaiter().GetResult();
            else return task.AsTask().GetAwaiter().GetResult();
        }
        else
        {
            if (task.IsCompleted)
            {
                try { return task.GetAwaiter().GetResult(); }
                catch (Exception ex) { throw new AggregateException(ex); }
            }
            else
            {
                return task.AsTask().Result;
            }
        }
    }
#endif
}
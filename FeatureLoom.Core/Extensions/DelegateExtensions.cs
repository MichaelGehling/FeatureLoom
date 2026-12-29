using FeatureLoom.Logging;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Extension methods for delegates.
    /// </summary>
    public static class DelegateExtensions
    {
        /// <summary>
        /// If the action's target method is an async method (marked with <see cref="AsyncStateMachineAttribute"/>, e.g. an <c>async void</c> lambda),
        /// returns a wrapper that catches and optionally logs exceptions thrown by the action; otherwise returns the action itself.
        /// </summary>
        /// <remarks>
        /// Limitations: the wrapper only catches exceptions that are thrown synchronously by the invocation. Exceptions thrown by an
        /// <c>async void</c> method (also those before the first await) are posted to the current <see cref="System.Threading.SynchronizationContext"/>
        /// or the thread pool and are NOT caught. For multicast delegates only the last invocation target's method is checked.
        /// </remarks>
        /// <typeparam name="T">The parameter type of the action.</typeparam>
        /// <param name="action">The action to wrap. Must not be null.</param>
        /// <param name="logOnException">If true, caught exceptions are logged as error.</param>
        /// <returns>The wrapper action for async methods, otherwise the same <paramref name="action"/> instance.</returns>
        /// <exception cref="NullReferenceException"><paramref name="action"/> is null.</exception>
        public static Action<T> WrapInTryCatchIfAsync<T>(this Action<T> action, bool logOnException = true)
        {
            Action<T> result = action;
            if (action.Method.GetCustomAttribute(typeof(AsyncStateMachineAttribute)) != null)
            {
                result = t =>
                {
                    try
                    {
                        action(t);
                    }
                    catch (Exception e)
                    {
                        if (logOnException) OptLog.ERROR()?.Build("Async function failed with an exception that was caught! ", e);
                    }
                };
            }
            return result;
        }
    }
}
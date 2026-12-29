using System;
using System.Collections.Generic;
using System.Text;

namespace FeatureLoom.MessageFlow
{
    /// <summary>
    /// Selects how a decoupling element (e.g. <see cref="QueueForwarder"/>, <see cref="CurrentContextForwarder{T}"/>, <see cref="MessageLogReader{T}"/>)
    /// forwards messages to its connected sinks.
    /// </summary>
    public enum ForwardingMethod
    {
        /// <summary>Forwards by value via <c>Post(M)</c>.</summary>
        Synchronous,
        /// <summary>Forwards by readonly reference via <c>Post(in M)</c>, avoiding copies of large structs.</summary>
        SynchronousByRef,
        /// <summary>Forwards via <c>PostAsync(M)</c> and awaits the sinks.</summary>
        Asynchronous
    }
}

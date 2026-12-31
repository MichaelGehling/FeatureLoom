using FeatureLoom.Synchronization;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// A <see cref="RpcCallee"/> that queues the calls until they are handled explicitly, e.g. to execute all methods in one specific thread.
/// </summary>
/// <remarks>
/// The callers wait until their call was handled, so <see cref="HandleQueuedRpcRequests"/> or <see cref="HandleNextRpcRequest"/> must be
/// called within their timeout. The queue is not bounded.
/// </remarks>
public class QueuingRpcCallee : RpcCallee
{
    private readonly QueueReceiver<object> queue = new QueueReceiver<object>();

    /// <summary>Queues the message if it may be a call (a request message or a string). Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    public override void Post<M>(in M message)
    {
        if (message is IRpcRequest || message is string) queue.Post(in message);
    }

    /// <summary>Queues the message if it may be a call (a request message or a string). Other messages are ignored.</summary>
    /// <typeparam name="M">Message type.</typeparam>
    /// <param name="message">The message.</param>
    public override void Post<M>(M message)
    {
        if (message is IRpcRequest || message is string) queue.Post(message);
    }

    /// <summary>Executes the queued calls until the queue is empty. Asynchronous methods are started, but not awaited.</summary>
    public void HandleQueuedRpcRequests()
    {
        while (queue.TryReceive(out object request)) base.Post(request);
    }

    /// <summary>Executes the next queued call, if there is one. An asynchronous method is started, but not awaited.</summary>
    /// <returns>True if there are more calls in the queue.</returns>
    public bool HandleNextRpcRequest()
    {
        if (queue.TryReceive(out object request)) base.Post(request);
        return !queue.IsEmpty;
    }

    /// <summary>Is set as long as there are calls in the queue.</summary>
    public IAsyncWaitHandle WaitHandle => queue.WaitHandle;

    /// <summary>The number of calls in the queue.</summary>
    public int Count => queue.Count;
}

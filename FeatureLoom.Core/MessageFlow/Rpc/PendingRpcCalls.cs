using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FeatureLoom.MessageFlow;

/// <summary>
/// The calls of a <see cref="RpcCaller"/> or <see cref="StringRpcCaller"/> that wait for responses: correlates the responses and
/// ends the calls after the timeout.
/// </summary>
internal sealed class PendingRpcCalls
{
    readonly TimeSpan timeout;
    // Ordered by request time.
    readonly List<Call> calls = new List<Call>();
    MicroLock callsLock = new MicroLock();
    // Guarded by callsLock
    bool timeoutLoopActive = false;

    public PendingRpcCalls(TimeSpan timeout)
    {
        // The upper limit is the longest time a timer supports on all runtimes.
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be greater than zero and not longer than int.MaxValue milliseconds (24 days).");
        }
        this.timeout = timeout;
    }

    /// <summary>Adds a call that is completed by the first usable response.</summary>
    /// <param name="requestId">The id of the request.</param>
    /// <param name="getResult">Extracts the result from a response that is no error. May throw to fail the call.</param>
    public Task<T> Add<T>(long requestId, Func<IRpcResponse, T> getResult)
    {
        var call = new SingleResponseCall<T>(requestId, getResult);
        Add(call);
        return call.Task;
    }

    /// <summary>Adds a call that forwards all responses to the sink until the timeout has elapsed.</summary>
    /// <param name="requestId">The id of the request.</param>
    /// <param name="getResult">Extracts the result from a response that is no error.</param>
    /// <param name="sink">Receives the results.</param>
    public void AddMultiResponse<T>(long requestId, Func<IRpcResponse, T> getResult, IMessageSink sink)
    {
        if (sink == null) throw new ArgumentNullException(nameof(sink));
        Add(new MultiResponseCall<T>(requestId, getResult, sink));
    }

    public void HandleMessage<M>(in M message)
    {
        if (!(message is IRpcResponse response)) return;

        long requestId = response.RequestId;
        Call call;
        using (callsLock.Lock())
        {
            int index = IndexOf(requestId);
            if (index < 0) return;
            call = calls[index];
        }
        // The response is handled outside of the lock, because sinks may make further calls.
        if (!call.Handle(response)) return;
        using (callsLock.Lock())
        {
            int index = IndexOf(requestId);
            if (index >= 0) calls.RemoveAt(index);
        }
    }

    /// <summary>Must be called while holding <see cref="callsLock"/>.</summary>
    private int IndexOf(long requestId)
    {
        for (int i = 0; i < calls.Count; i++)
        {
            if (calls[i].requestId == requestId) return i;
        }
        return -1;
    }

    private void Add(Call call)
    {
        bool startTimeoutLoop;
        using (callsLock.Lock())
        {
            call.requestTime = AppTime.CoarseNow;
            calls.Add(call);
            startTimeoutLoop = !timeoutLoopActive;
            timeoutLoopActive = true;
        }
        if (startTimeoutLoop) _ = RunTimeoutLoopAsync();
    }

    /// <summary>
    /// Ends expired calls until none is pending. An async wait is used instead of a schedule, because its timer keeps the pending calls
    /// alive: the scheduler only holds schedules weakly, so the calls of an otherwise unreferenced caller would never time out.
    /// </summary>
    private async Task RunTimeoutLoopAsync()
    {
        var expired = new List<Call>();
        TimeSpan waitTime = timeout;
        while (true)
        {
            await AppTime.WaitAsync(waitTime).ConfiguredAwait();

            bool finished;
            using (callsLock.Lock())
            {
                DateTime now = AppTime.CoarseNow;
                int numExpired = 0;
                while (numExpired < calls.Count && calls[numExpired].requestTime + timeout <= now) expired.Add(calls[numExpired++]);
                calls.RemoveRange(0, numExpired);

                finished = calls.Count == 0;
                if (finished) timeoutLoopActive = false;
                else waitTime = calls[0].requestTime + timeout - now;
            }

            foreach (var call in expired) call.Expire();
            expired.Clear();
            if (finished) return;
        }
    }

    private abstract class Call
    {
        public readonly long requestId;
        public DateTime requestTime;

        protected Call(long requestId)
        {
            this.requestId = requestId;
        }

        /// <summary>Returns true if the call is completed and doesn't expect further responses.</summary>
        public abstract bool Handle(IRpcResponse response);

        public abstract void Expire();
    }

    private sealed class SingleResponseCall<T> : Call
    {
        readonly TaskCompletionSource<T> completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Func<IRpcResponse, T> getResult;
        volatile string methodNotFoundMessage;

        public SingleResponseCall(long requestId, Func<IRpcResponse, T> getResult) : base(requestId)
        {
            this.getResult = getResult;
        }

        public Task<T> Task => completion.Task;

        public override bool Handle(IRpcResponse response)
        {
            if (response is RpcErrorResponse error)
            {
                if (error.MethodNotFound)
                {
                    // Another connected callee may have the method, so the call only fails if there is no other answer until the timeout.
                    methodNotFoundMessage = error.ErrorMessage;
                    return false;
                }
                completion.TrySetException(new RpcException(error.ErrorMessage));
                return true;
            }

            try
            {
                completion.TrySetResult(getResult(response));
            }
            catch (Exception e)
            {
                completion.TrySetException(e);
            }
            return true;
        }

        public override void Expire()
        {
            string message = methodNotFoundMessage;
            if (message == null) completion.TrySetCanceled();
            else completion.TrySetException(new RpcException(message, true));
        }
    }

    private sealed class MultiResponseCall<T> : Call
    {
        readonly Func<IRpcResponse, T> getResult;
        readonly IMessageSink sink;

        public MultiResponseCall(long requestId, Func<IRpcResponse, T> getResult, IMessageSink sink) : base(requestId)
        {
            this.getResult = getResult;
            this.sink = sink;
        }

        public override bool Handle(IRpcResponse response)
        {
            if (response is RpcErrorResponse error)
            {
                OptLog.WARNING()?.Build("A callee answered a multi-response RPC call with an error.", error.ErrorMessage);
                return false;
            }

            T result;
            try
            {
                result = getResult(response);
            }
            catch (Exception e)
            {
                OptLog.WARNING()?.Build("A callee answered a multi-response RPC call with an unusable response.", e);
                return false;
            }
            sink.Post(result);
            return false;
        }

        public override void Expire()
        {
            // The end of the waiting time is the regular end of a multi-response call.
        }
    }
}

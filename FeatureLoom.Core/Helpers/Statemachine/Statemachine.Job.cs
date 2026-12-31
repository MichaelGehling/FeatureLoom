using FeatureLoom.Logging;
using FeatureLoom.MessageFlow;
using FeatureLoom.Synchronization;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Helpers
{
    public sealed partial class Statemachine<T>
    {
        /// <summary>
        /// A single execution of the statemachine, working on its own context object.
        /// Created by <see cref="CreateJob"/> or <see cref="CreateAndStartJob"/>.
        /// </summary>
        /// <remarks><inheritdoc cref="IStatemachineJob" path="/remarks"/></remarks>
        public sealed class Job : IStatemachineJob
        {
            LazyValue<Sender<IStatemachineJob>> sender = new LazyValue<Sender<IStatemachineJob>>();
            int executing = 0;

            /// <summary>
            /// Publishes the job via <see cref="UpdateSource"/>. Called by the statemachine on every change.
            /// Exceptions of the handlers are logged.
            /// </summary>
            public void SendUpdate()
            {
                try
                {
                    sender.ObjIfExists?.Send(this);
                }
                catch (Exception e)
                {
                    OptLog.ERROR()?.Build("Handling the update of a statemachine job failed!", e);
                }
            }

            /// <summary>Marks the job as executing. Returns false if it is executing already.</summary>
            internal bool TryBeginExecution() => Interlocked.CompareExchange(ref executing, 1, 0) == 0;

            /// <summary>Allows the job to be started again.</summary>
            internal void EndExecution() => Volatile.Write(ref executing, 0);

            /// <inheritdoc/>
            public bool PauseRequested { get; set; }

            /// <inheritdoc/>
            public IMessageSource<IStatemachineJob> UpdateSource => sender.Obj;

            /// <summary>The cancellation token of the current or latest run.</summary>
            public CancellationToken CancellationToken { get; set; }

            /// <inheritdoc/>
            public ExecutionState ExecutionState { get; set; }

            /// <inheritdoc/>
            public string CurrentStateName { get; set; }

            /// <inheritdoc/>
            public Exception Exception { get; set; }

            /// <inheritdoc/>
            public Task ExecutionTask { get; set; }

            /// <summary>The context object the states work on.</summary>
            public T Context { get; set; }

            /// <inheritdoc/>
            public bool IsCompleted => ExecutionTask?.IsCompleted ?? false;

            C IStatemachineJob.GetContext<C>() where C : class
            {
                return Context as C;
            }

            Type IStatemachineJob.GetContextType()
            {
                return Context?.GetType() ?? typeof(T);
            }

            void IStatemachineJob.SetContext<C>(C context) where C : class
            {
                if (context == null) throw new ArgumentNullException(nameof(context));
                if (!(context is T typedContext)) throw new ArgumentException($"Passed Context has wrong type: {typeof(C).ToString()} instead of {typeof(T).ToString()}!");
                Context = typedContext;
            }

            /// <inheritdoc/>
            public ConfiguredTaskAwaitable.ConfiguredTaskAwaiter GetAwaiter()
            {
                Task task = ExecutionTask ?? throw new InvalidOperationException("The statemachine job was not started yet.");
                return task.ConfiguredAwait().GetAwaiter();
            }
        }
    }
}

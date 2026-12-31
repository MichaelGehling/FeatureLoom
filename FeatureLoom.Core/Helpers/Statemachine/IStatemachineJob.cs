using FeatureLoom.MessageFlow;
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace FeatureLoom.Helpers
{
    /// <summary>
    /// A single execution of a <see cref="Statemachine{T}"/>, independent of the context type.
    /// </summary>
    /// <remarks>
    /// A started job can be awaited. Awaiting never throws because of a failed state: check <see cref="ExecutionState"/> and
    /// <see cref="Exception"/> afterwards. The continuation doesn't return to the captured synchronization context.
    /// </remarks>
    public interface IStatemachineJob
    {
        /// <summary>The current execution state of the job.</summary>
        ExecutionState ExecutionState { get; set; }

        /// <summary>
        /// Name of the state that is executed currently or will be executed next. Empty if the job is finished.
        /// Can be set while the job is not executing to continue with another state.
        /// </summary>
        string CurrentStateName { get; set; }

        /// <summary>Returns the runtime type of the context object, or the declared context type if there is no context object.</summary>
        /// <returns>The type of the context.</returns>
        Type GetContextType();

        /// <summary>Returns the context object.</summary>
        /// <typeparam name="T">The expected type of the context.</typeparam>
        /// <returns>The context object, or <see langword="null"/> if it is not of type <typeparamref name="T"/>.</returns>
        T GetContext<T>() where T : class;

        /// <summary>Replaces the context object.</summary>
        /// <typeparam name="T">The type of the passed context.</typeparam>
        /// <param name="context">The new context object. Must be compatible to the context type of the statemachine.</param>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="context"/> is not compatible to the context type of the statemachine.</exception>
        void SetContext<T>(T context) where T : class;

        /// <summary>
        /// The task of the current or latest run, or <see langword="null"/> if the job was not started yet. It is completed after the
        /// last update of the run was published and never faults: failures are reported by <see cref="ExecutionState"/> and <see cref="Exception"/>.
        /// Every start or continuation creates a new task.
        /// </summary>
        Task ExecutionTask { get; }

        /// <summary>The error of the latest run if it failed, otherwise <see langword="null"/>.</summary>
        Exception Exception { get; }

        /// <summary>
        /// Publishes the job itself on every change of the execution state or the current state. Handlers are called synchronously by the
        /// job; their exceptions are logged and don't affect the job. Decide by <see cref="ExecutionState"/> whether the run has ended,
        /// because <see cref="IsCompleted"/> only becomes true after the last update.
        /// The update is the job itself, not a snapshot: if a handler starts the job again, handlers that are called after it already see the new run.
        /// </summary>
        IMessageSource<IStatemachineJob> UpdateSource { get; }

        /// <summary>
        /// Set to true to pause the job before its next state is executed. Reset when the job pauses or its run ends in another way.
        /// </summary>
        bool PauseRequested { get; set; }

        /// <summary>
        /// Returns an awaiter for the current or latest run. Used by the <see langword="await"/> keyword. A run that is started
        /// later, e.g. by an update handler, is not awaited.
        /// </summary>
        /// <returns>The awaiter of <see cref="ExecutionTask"/>.</returns>
        /// <exception cref="InvalidOperationException">The job was not started yet.</exception>
        ConfiguredTaskAwaitable.ConfiguredTaskAwaiter GetAwaiter();

        /// <summary>
        /// True if the current or latest run has ended, regardless of the result (also if paused, interrupted or failed).
        /// False if the job was not started yet.
        /// </summary>
        bool IsCompleted { get; }
    }
}

namespace FeatureLoom.Helpers
{
    /// <summary>
    /// Execution state of a statemachine job (see <see cref="IStatemachineJob"/>).
    /// </summary>
    public enum ExecutionState
    {
        /// <summary>The job was created, but not started yet.</summary>
        Created,

        /// <summary>The job is running. Updates with this state are published at the start and after each state transition.</summary>
        Executing,

        /// <summary>A state returned an empty state name, so the job is done.</summary>
        Finished,

        /// <summary>The job was stopped via its cancellation token. It can be continued with the current state.</summary>
        Interrupted,

        /// <summary>
        /// The job was stopped by <see cref="IStatemachineJob.PauseRequested"/> or after the execution of a single state.
        /// It can be continued with the current state.
        /// </summary>
        Paused,

        /// <summary>
        /// A state threw an exception or returned an unknown state name (see <see cref="IStatemachineJob.Exception"/>).
        /// Continuing the job executes the current state again. In case of an unknown name, <see cref="IStatemachineJob.CurrentStateName"/>
        /// must be corrected before.
        /// </summary>
        Failed
    }
}

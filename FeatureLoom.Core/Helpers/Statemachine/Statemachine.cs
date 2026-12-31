using FeatureLoom.Extensions;
using FeatureLoom.Logging;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Helpers
{
    /// <summary>
    /// An executable statemachine whose states are asynchronous functions that return the name of the next state.
    /// The states are defined once, then any number of light-weight jobs can be run independently of each other.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Jobs can be paused, interrupted via a cancellation token, executed state by state and continued later. Every state change is
    /// published via <see cref="IStatemachineJob.UpdateSource"/>, e.g. for logging or to persist the progress.
    /// </para>
    /// <para>
    /// The statemachine is immutable apart from <see cref="ForceAsyncRun"/> and can be used by multiple threads. A single job can only be
    /// executed once at a time. The first state is called synchronously by the starting thread (unless <see cref="ForceAsyncRun"/> is
    /// set); after a state completed asynchronously, the job continues on the thread pool.
    /// </para>
    /// <para>Manual: FeatureLoom.Core/Helpers/README.md</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var download = new Statemachine&lt;Download&gt;(
    ///     ("Loading", async (c, token) => { c.Data = await LoadAsync(c.Url, token); return "Saving"; }),
    ///     ("Saving", async (c, token) => { await SaveAsync(c.Data, token); return ""; }));
    /// var job = download.CreateAndStartJob(new Download(url), cancellationToken);
    /// await job;
    /// if (job.ExecutionState == ExecutionState.Failed) Console.WriteLine(job.Exception);
    /// </code>
    /// </example>
    /// <typeparam name="T">The type of the context object. Can be any reference type.</typeparam>
    public sealed partial class Statemachine<T> where T : class
    {
        readonly Dictionary<string, State> _states = new Dictionary<string, State>();
        readonly string _startStateName;

        /// <summary>
        /// If true, jobs are always executed on the thread pool, so starting or continuing a job never blocks the caller.
        /// If false (default), the caller executes the job until a state completes asynchronously.
        /// </summary>
        public bool ForceAsyncRun { get; set; } = false;

        /// <summary>
        /// Creates a statemachine with a fixed set of states.
        /// </summary>
        /// <param name="startState">The first state to be executed on start</param>
        /// <param name="otherStates">All other states that can be reached via state transitions</param>
        /// <exception cref="ArgumentException">The name of a state is null, empty or used more than once.</exception>
        public Statemachine(State startState, params State[] otherStates)
        {
            if (startState.name.EmptyOrNull()) throw new ArgumentException("Each state must have a unique name!");
            _startStateName = startState.name;
            _states[startState.name] = startState;
            foreach (var state in otherStates)
            {
                if (state.name.EmptyOrNull()) throw new ArgumentException("Each state must have a unique name!");
                if (_states.ContainsKey(state.name)) throw new ArgumentException("Each state must have a unique name!");
                _states[state.name] = state;
            }
        }

        /// <summary>
        /// Creates a new statemachine job that can be started with <see cref="StartJob(Job, CancellationToken)"/>.
        /// </summary>
        /// <param name="context">The context object, the statemachine works on.</param>
        /// <returns>The new job in state <see cref="ExecutionState.Created"/>.</returns>
        public Job CreateJob(T context)
        {
            Job job = new Job();
            job.CurrentStateName = _startStateName;
            job.Context = context;
            job.CancellationToken = CancellationToken.None;
            job.ExecutionState = ExecutionState.Created;
            return job;
        }

        /// <summary>
        /// Creates a new statemachine job and starts it right away from the start state
        /// </summary>
        /// <param name="context">The context object, the statemachine works on.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <returns>The started job.</returns>
        public Job CreateAndStartJob(T context, CancellationToken cancellationToken = default)
        {
            Job job = CreateJob(context);
            StartJob(job, cancellationToken);
            return job;
        }

        /// <summary>
        /// Starts the job from the start state. A job that has ended can be started again.
        /// </summary>
        /// <param name="job">The job to be started.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <exception cref="InvalidOperationException">The job is already executing.</exception>
        public void StartJob(Job job, CancellationToken cancellationToken = default)
        {
            BeginExecution(job);
            job.CurrentStateName = _startStateName;
            Execute(job, false, cancellationToken);
        }

        /// <summary>
        /// Starts the job from the start state. A job that has ended can be started again.
        /// </summary>
        /// <param name="job">The job to be started.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <exception cref="ArgumentException">The job belongs to a statemachine with another context type.</exception>
        /// <exception cref="InvalidOperationException">The job is already executing.</exception>
        public void StartJob(IStatemachineJob job, CancellationToken cancellationToken = default)
        {
            if (!(job is Job typedJob)) throw new ArgumentException("Passed job is incompatible to statemachine.");
            StartJob(typedJob, cancellationToken);
        }

        /// <summary>
        /// Continues a paused, interrupted or failed job with its current state. A job that was not started yet is started.
        /// Does nothing if the job is finished.
        /// </summary>
        /// <param name="job">The job to be continued.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <exception cref="InvalidOperationException">The job is already executing.</exception>
        public void ContinueJob(Job job, CancellationToken cancellationToken = default)
        {
            ExecuteFromCurrentState(job, false, cancellationToken);
        }

        /// <summary>
        /// Continues a paused, interrupted or failed job with its current state. A job that was not started yet is started.
        /// Does nothing if the job is finished.
        /// </summary>
        /// <param name="job">The job to be continued.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <exception cref="ArgumentException">The job belongs to a statemachine with another context type.</exception>
        /// <exception cref="InvalidOperationException">The job is already executing.</exception>
        public void ContinueJob(IStatemachineJob job, CancellationToken cancellationToken = default)
        {
            if (!(job is Job typedJob)) throw new ArgumentException("Passed job is incompatible to statemachine.");
            ContinueJob(typedJob, cancellationToken);
        }

        /// <summary>
        /// Executes only the current state of the job and pauses in the state transition. Does nothing if the job is finished.
        /// </summary>
        /// <param name="job">The job to be executed for one state.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <exception cref="InvalidOperationException">The job is already executing.</exception>
        public void ExecuteNextState(Job job, CancellationToken cancellationToken = default)
        {
            ExecuteFromCurrentState(job, true, cancellationToken);
        }

        /// <summary>
        /// Executes only the current state of the job and pauses in the state transition. Does nothing if the job is finished.
        /// </summary>
        /// <param name="job">The job to be executed for one state.</param>
        /// <param name="cancellationToken">Allows to interrupt the statemachine job.</param>
        /// <exception cref="ArgumentException">The job belongs to a statemachine with another context type.</exception>
        /// <exception cref="InvalidOperationException">The job is already executing.</exception>
        public void ExecuteNextState(IStatemachineJob job, CancellationToken cancellationToken = default)
        {
            if (!(job is Job typedJob)) throw new ArgumentException("Passed job is incompatible to statemachine.");
            ExecuteNextState(typedJob, cancellationToken);
        }

        private static void BeginExecution(Job job)
        {
            if (!job.TryBeginExecution()) throw new InvalidOperationException("The statemachine job is already executing.");
        }

        private void ExecuteFromCurrentState(Job job, bool pauseAfterStateChange, CancellationToken cancellationToken)
        {
            // The current state must be checked after the execution was claimed, otherwise it may be outdated by a run that ended meanwhile.
            BeginExecution(job);
            if (job.CurrentStateName.EmptyOrNull())
            {
                job.EndExecution();
                return;
            }
            Execute(job, pauseAfterStateChange, cancellationToken);
        }

        /// <summary>Requires a successful call of <see cref="BeginExecution"/>.</summary>
        private void Execute(Job job, bool pauseAfterStateChange, CancellationToken cancellationToken)
        {
            job.CancellationToken = cancellationToken;
            job.Exception = null;
            // The task must be available before the first update is sent, which happens synchronously.
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            job.ExecutionTask = completion.Task;

            // Task.Run instead of Task.Yield, because Yield would return to a captured synchronization context (e.g. a UI thread).
            if (ForceAsyncRun) _ = Task.Run(() => Run(job, pauseAfterStateChange, completion));
            else _ = Run(job, pauseAfterStateChange, completion);
        }

        private async Task Run(Job job, bool pauseAfterStateChange, TaskCompletionSource<bool> completion)
        {
            try
            {
                await RunStates(job, pauseAfterStateChange).ConfiguredAwait();
            }
            finally
            {
                completion.SetResult(true);
            }
        }

        private async Task RunStates(Job job, bool pauseAfterStateChange)
        {
            if (job.CancellationToken.IsCancellationRequested)
            {
                EndRun(job, ExecutionState.Interrupted);
                return;
            }

            job.ExecutionState = ExecutionState.Executing;
            job.SendUpdate();

            while (job.ExecutionState == ExecutionState.Executing)
            {
                if (job.PauseRequested)
                {
                    EndRun(job, ExecutionState.Paused);
                    return;
                }

                string stateName = job.CurrentStateName;
                try
                {
                    if (!_states.TryGetValue(stateName, out var state)) throw new Exception($"StateName {stateName} is invalid!");
                    job.CurrentStateName = await state.action(job.Context, job.CancellationToken).ConfiguredAwait();
                }
                catch (OperationCanceledException) when (job.CancellationToken.IsCancellationRequested)
                {
                    EndRun(job, ExecutionState.Interrupted);
                    return;
                }
                catch (Exception e)
                {
                    OptLog.ERROR()?.Build($"Execution of state {stateName} failed!", e);
                    job.Exception = e;
                    EndRun(job, ExecutionState.Failed);
                    return;
                }

                if (job.CurrentStateName.EmptyOrNull())
                {
                    EndRun(job, ExecutionState.Finished);
                    return;
                }
                if (job.CancellationToken.IsCancellationRequested)
                {
                    EndRun(job, ExecutionState.Interrupted);
                    return;
                }
                if (pauseAfterStateChange) job.PauseRequested = true;
                job.SendUpdate();
            }

            // The execution state was changed from outside.
            job.EndExecution();
        }

        /// <summary>
        /// Ends the run and publishes the result. The handler of the update may start the job again, so the job must not be
        /// changed by this run afterwards.
        /// </summary>
        private static void EndRun(Job job, ExecutionState result)
        {
            job.PauseRequested = false;
            job.ExecutionState = result;
            job.EndExecution();
            job.SendUpdate();
        }
    }
}

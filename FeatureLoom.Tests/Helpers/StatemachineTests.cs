using FeatureLoom.MessageFlow;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Helpers
{
    public class StatemachineTests
    {
        static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);

        public class Context
        {
            public List<string> visited = new List<string>();
            public int counter;
        }

        public class DerivedContext : Context { }

        static async Task<string> Visit(Context c, string name, string next)
        {
            await Task.Yield();
            lock (c.visited) c.visited.Add(name);
            return next;
        }

        static Statemachine<Context> CreateThreeStates() => new Statemachine<Context>(
            ("A", c => Visit(c, "A", "B")),
            ("B", c => Visit(c, "B", "C")),
            ("C", c => Visit(c, "C", "")));

        static async Task WaitFor(IStatemachineJob job)
        {
            Task task = job.ExecutionTask;
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(timeout)));
            await task;
        }

        static List<(ExecutionState state, string name)> RecordUpdates(IStatemachineJob job)
        {
            var updates = new List<(ExecutionState, string)>();
            job.UpdateSource.ProcessMessage<IStatemachineJob>(j => updates.Add((j.ExecutionState, j.CurrentStateName)));
            return updates;
        }

        [Fact]
        public async Task Job_RunsThroughAllStates_AndPublishesUpdates()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = CreateThreeStates();
            var context = new Context();
            var job = statemachine.CreateJob(context);
            Assert.Equal(ExecutionState.Created, job.ExecutionState);
            Assert.Equal("A", job.CurrentStateName);
            var updates = RecordUpdates(job);

            statemachine.StartJob(job);
            await WaitFor(job);

            Assert.Equal(new[] { "A", "B", "C" }, context.visited);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.True(job.IsCompleted);
            Assert.Equal(new[]
            {
                (ExecutionState.Executing, "A"),
                (ExecutionState.Executing, "B"),
                (ExecutionState.Executing, "C"),
                (ExecutionState.Finished, "")
            }, updates);
        }

        [Fact]
        public async Task Job_CanBeAwaited()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var context = new Context();
            await CreateThreeStates().CreateAndStartJob(context);
            Assert.Equal(3, context.visited.Count);

            IStatemachineJob job = CreateThreeStates().CreateAndStartJob(new Context());
            await job;
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
        }

        [Fact]
        public async Task States_SupportAllDelegateVariants()
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var cts = new CancellationTokenSource();
            var tokens = new List<CancellationToken>();
            var contexts = new List<Context>();
            Statemachine<Context>.State[] tupleStates =
            {
                ("1", (Context c, CancellationToken t) => { contexts.Add(c); tokens.Add(t); return Task.FromResult("2"); }),
                ("2", (Context c) => { contexts.Add(c); return Task.FromResult("3"); }),
                ("3", (CancellationToken t) => { tokens.Add(t); return Task.FromResult("4"); }),
                ("4", () => Task.FromResult<string>(null))
            };
            Statemachine<Context>.State[] ctorStates =
            {
                new Statemachine<Context>.State("1", (Context c, CancellationToken t) => { contexts.Add(c); tokens.Add(t); return Task.FromResult("2"); }),
                new Statemachine<Context>.State("2", (Context c) => { contexts.Add(c); return Task.FromResult("3"); }),
                new Statemachine<Context>.State("3", (CancellationToken t) => { tokens.Add(t); return Task.FromResult("4"); }),
                new Statemachine<Context>.State("4", () => Task.FromResult(""))
            };

            foreach (var states in new[] { tupleStates, ctorStates })
            {
                tokens.Clear();
                contexts.Clear();
                var context = new Context();
                var job = new Statemachine<Context>(states[0], states.Skip(1).ToArray()).CreateAndStartJob(context, cts.Token);
                await WaitFor(job);
                Assert.Equal(ExecutionState.Finished, job.ExecutionState);
                Assert.Equal(new[] { context, context }, contexts);
                Assert.Equal(new[] { cts.Token, cts.Token }, tokens);
            }
        }

        [Fact]
        public void Constructor_RejectsInvalidStates()
        {
            using var testContext = TestHelper.PrepareTestContext();
            Statemachine<Context>.State valid = ("A", () => Task.FromResult(""));
            Assert.Throws<ArgumentException>(() => new Statemachine<Context>(("", () => Task.FromResult(""))));
            Assert.Throws<ArgumentException>(() => new Statemachine<Context>(default(Statemachine<Context>.State)));
            Assert.Throws<ArgumentException>(() => new Statemachine<Context>(valid, (null, () => Task.FromResult(""))));
            Assert.Throws<ArgumentException>(() => new Statemachine<Context>(valid, valid));
        }

        [Fact]
        public void State_RejectsNullAction()
        {
            using var testContext = TestHelper.PrepareTestContext();
            Assert.Throws<ArgumentNullException>(() => new Statemachine<Context>.State("A", (Func<Context, CancellationToken, Task<string>>)null));
            Assert.Throws<ArgumentNullException>(() => new Statemachine<Context>.State("A", (Func<Context, Task<string>>)null));
            Assert.Throws<ArgumentNullException>(() => new Statemachine<Context>.State("A", (Func<CancellationToken, Task<string>>)null));
            Assert.Throws<ArgumentNullException>(() => new Statemachine<Context>.State("A", (Func<Task<string>>)null));
        }

        [Fact]
        public async Task ExecuteNextState_ExecutesOneStateAndPauses()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = CreateThreeStates();
            var context = new Context();
            var job = statemachine.CreateJob(context);

            statemachine.ExecuteNextState(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Paused, job.ExecutionState);
            Assert.Equal("B", job.CurrentStateName);
            Assert.Equal(new[] { "A" }, context.visited);

            statemachine.ExecuteNextState((IStatemachineJob)job);
            await WaitFor(job);
            Assert.Equal("C", job.CurrentStateName);

            statemachine.ContinueJob((IStatemachineJob)job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Equal(new[] { "A", "B", "C" }, context.visited);

            // A finished job has no state to continue with.
            statemachine.ContinueJob(job);
            statemachine.ExecuteNextState(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Equal(3, context.visited.Count);

            // But it can be started again.
            statemachine.StartJob((IStatemachineJob)job);
            await WaitFor(job);
            Assert.Equal(6, context.visited.Count);
        }

        [Fact]
        public async Task PauseRequested_PausesBeforeTheNextState()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var release = new TaskCompletionSource<bool>();
            var statemachine = new Statemachine<Context>(
                ("A", async (Context c) => { await release.Task; return "B"; }),
                ("B", c => Visit(c, "B", "")));
            var job = statemachine.CreateAndStartJob(new Context());
            Assert.False(job.IsCompleted);
            job.PauseRequested = true;
            release.SetResult(true);
            await WaitFor(job);

            Assert.Equal(ExecutionState.Paused, job.ExecutionState);
            Assert.Equal("B", job.CurrentStateName);
            Assert.False(job.PauseRequested);
            Assert.Empty(job.Context.visited);

            statemachine.ContinueJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
        }

        [Fact]
        public async Task PauseRequested_InTheLastState_DoesNotAffectTheNextRun()
        {
            using var testContext = TestHelper.PrepareTestContext();
            Statemachine<Context>.Job job = null;
            var statemachine = new Statemachine<Context>(("A", c =>
            {
                if (c.counter++ == 0) job.PauseRequested = true;
                return Task.FromResult("");
            }));
            job = statemachine.CreateJob(new Context());
            statemachine.StartJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.False(job.PauseRequested);

            statemachine.StartJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Equal(2, job.Context.counter);
        }

        [Fact]
        public async Task Cancellation_InterruptsBetweenStates_AndCanBeContinued()
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var cts = new CancellationTokenSource();
            var statemachine = new Statemachine<Context>(
                ("A", (Context c) => { cts.Cancel(); return Task.FromResult("B"); }),
                ("B", c => Visit(c, "B", "")));
            var job = statemachine.CreateAndStartJob(new Context(), cts.Token);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Interrupted, job.ExecutionState);
            Assert.Equal("B", job.CurrentStateName);
            Assert.Empty(job.Context.visited);

            statemachine.ContinueJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Equal(new[] { "B" }, job.Context.visited);
        }

        [Fact]
        public async Task Cancellation_BeforeStart_InterruptsWithoutExecuting()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = CreateThreeStates();
            var job = statemachine.CreateJob(new Context());
            var updates = RecordUpdates(job);
            statemachine.StartJob(job, new CancellationToken(true));
            await WaitFor(job);
            Assert.Equal(new[] { (ExecutionState.Interrupted, "A") }, updates);
            Assert.Empty(job.Context.visited);
        }

        [Fact]
        public async Task Cancellation_ByOperationCanceledException_InterruptsAndKeepsTheState()
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var cts = new CancellationTokenSource();
            var statemachine = new Statemachine<Context>(("A", async (c, token) =>
            {
                if (c.counter++ == 0) await Task.Delay(timeout, token);
                return "";
            }));
            var job = statemachine.CreateAndStartJob(new Context(), cts.Token);
            cts.Cancel();
            await WaitFor(job);
            Assert.Equal(ExecutionState.Interrupted, job.ExecutionState);
            Assert.Equal("A", job.CurrentStateName);
            Assert.Null(job.Exception);

            statemachine.ContinueJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Equal(2, job.Context.counter);
        }

        [Fact]
        public async Task Exception_FailsTheJob_AndContinueRetriesTheState()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var error = new InvalidOperationException("test");
            var statemachine = new Statemachine<Context>(("A", c => c.counter++ == 0 ? throw error : Task.FromResult("")));
            var job = statemachine.CreateJob(new Context());
            var updates = RecordUpdates(job);
            statemachine.StartJob(job);
            await job; // does not throw, the error is reported by the job
            Assert.Equal(ExecutionState.Failed, job.ExecutionState);
            Assert.Same(error, job.Exception);
            Assert.Equal((ExecutionState.Failed, "A"), updates.Last());

            statemachine.ContinueJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Null(job.Exception);
        }

        [Fact]
        public async Task UnsolicitedOperationCanceledException_FailsTheJob()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var job = new Statemachine<Context>(("A", (Context c) => throw new OperationCanceledException())).CreateAndStartJob(new Context());
            await WaitFor(job);
            Assert.Equal(ExecutionState.Failed, job.ExecutionState);
            Assert.IsType<OperationCanceledException>(job.Exception);
        }

        [Fact]
        public async Task UnknownStateName_FailsTheJob()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = new Statemachine<Context>(("A", () => Task.FromResult("missing")));
            var job = statemachine.CreateJob(new Context());
            var updates = RecordUpdates(job);
            statemachine.StartJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Failed, job.ExecutionState);
            Assert.Contains("missing", job.Exception.Message);
            Assert.Equal((ExecutionState.Failed, "missing"), updates.Last());
        }

        [Fact]
        public async Task StartingAnExecutingJob_Throws()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var release = new TaskCompletionSource<bool>();
            var statemachine = new Statemachine<Context>(("A", async c => { c.counter++; await release.Task; return ""; }));
            var job = statemachine.CreateAndStartJob(new Context());
            Task firstRun = job.ExecutionTask;

            Assert.Throws<InvalidOperationException>(() => statemachine.StartJob(job));
            Assert.Throws<InvalidOperationException>(() => statemachine.ContinueJob(job));
            Assert.Throws<InvalidOperationException>(() => statemachine.ExecuteNextState(job));
            Assert.Same(firstRun, job.ExecutionTask);

            release.SetResult(true);
            await WaitFor(job);
            Assert.Equal(1, job.Context.counter);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
        }

        [Fact]
        public async Task ContinueJob_FromThePausedUpdate_RunsEachStateOnce()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = CreateThreeStates();
            var job = statemachine.CreateJob(new Context());
            var finished = new TaskCompletionSource<bool>();
            job.UpdateSource.ProcessMessage<IStatemachineJob>(j =>
            {
                if (j.ExecutionState == ExecutionState.Paused) statemachine.ContinueJob(j);
                else if (j.ExecutionState == ExecutionState.Finished) finished.TrySetResult(true);
            });
            statemachine.ExecuteNextState(job);
            Assert.Same(finished.Task, await Task.WhenAny(finished.Task, Task.Delay(timeout)));
            await WaitFor(job);
            Assert.Equal(new[] { "A", "B", "C" }, job.Context.visited);
        }

        [Fact]
        public async Task Update_SeesTheExecutionTaskOfTheCurrentRun()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = new Statemachine<Context>(("A", () => Task.FromResult("B")), ("B", () => Task.FromResult("")));
            var job = statemachine.CreateJob(new Context());
            var tasks = new List<Task>();
            var completed = new List<bool>();
            job.UpdateSource.ProcessMessage<IStatemachineJob>(j =>
            {
                tasks.Add(j.ExecutionTask);
                completed.Add(j.ExecutionTask?.IsCompleted ?? true);
            });

            statemachine.ExecuteNextState(job);
            await WaitFor(job);
            Assert.All(tasks, t => Assert.Same(job.ExecutionTask, t));
            tasks.Clear();
            statemachine.ContinueJob(job);
            await WaitFor(job);
            Assert.All(tasks, t => Assert.Same(job.ExecutionTask, t));
            Assert.All(completed, Assert.False);
        }

        [Fact]
        public async Task Update_HandlerException_DoesNotAffectTheJob()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = CreateThreeStates();
            var job = statemachine.CreateJob(new Context());
            job.UpdateSource.ProcessMessage<IStatemachineJob>(j => throw new Exception("handler"));
            statemachine.StartJob(job);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Null(job.Exception);
            Assert.Equal(3, job.Context.visited.Count);
        }

        class CountingSynchronizationContext : SynchronizationContext
        {
            public int posts;
            public override void Post(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref posts);
                base.Post(d, state);
            }
        }

        [Fact]
        public async Task ForceAsyncRun_RunsOnTheThreadPool_NotOnTheCallersContext()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var release = new ManualResetEventSlim();
            SynchronizationContext stateContext = null;
            var statemachine = new Statemachine<Context>(("A", () =>
            {
                stateContext = SynchronizationContext.Current;
                Assert.True(release.Wait(timeout));
                return Task.FromResult("");
            }))
            { ForceAsyncRun = true };

            var syncContext = new CountingSynchronizationContext();
            var previous = SynchronizationContext.Current;
            Statemachine<Context>.Job job;
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                job = statemachine.CreateAndStartJob(new Context());
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
            Assert.False(job.IsCompleted); // the blocking state did not block the caller
            release.Set();
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
            Assert.Equal(0, syncContext.posts);
            Assert.Null(stateContext);
        }

        [Fact]
        public async Task UnstartedJob_IsNotCompleted_AndCannotBeAwaited()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var job = CreateThreeStates().CreateJob(new Context());
            Assert.False(job.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await job);
        }

        [Fact]
        public async Task AwaitedJob_ResumesAfterTheAwaitedRun_EvenIfAHandlerContinuesIt()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var release = new TaskCompletionSource<bool>();
            var statemachine = new Statemachine<Context>(
                ("A", async (Context c) => { await Task.Delay(50); return "B"; }),
                ("B", async (Context c) => { await release.Task; return ""; }));
            var job = statemachine.CreateJob(new Context());
            job.UpdateSource.ProcessMessage<IStatemachineJob>(j =>
            {
                if (j.ExecutionState == ExecutionState.Paused) statemachine.ContinueJob(j);
            });

            async Task AwaitJob() => await job;
            statemachine.ExecuteNextState(job);
            Task awaiting = AwaitJob();
            Assert.Same(awaiting, await Task.WhenAny(awaiting, Task.Delay(timeout)));
            Assert.Equal(ExecutionState.Executing, job.ExecutionState);

            release.SetResult(true);
            await WaitFor(job);
            Assert.Equal(ExecutionState.Finished, job.ExecutionState);
        }

        [Fact]
        public void ConcurrentContinue_ExecutesTheStateOnce()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var statemachine = new Statemachine<Context>(("A", (Context c) => { Interlocked.Increment(ref c.counter); return Task.FromResult(""); }));
            for (int i = 0; i < 20_000; i++)
            {
                var job = statemachine.CreateJob(new Context());
                void Continue()
                {
                    try { statemachine.ContinueJob(job); }
                    catch (InvalidOperationException) { }
                }
                Parallel.Invoke(Continue, Continue, Continue);
                Assert.Equal(1, job.Context.counter);
            }
        }

        [Fact]
        public void Context_IsAccessibleViaInterface()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var context = new Context();
            IStatemachineJob job = CreateThreeStates().CreateJob(context);
            Assert.Same(context, job.GetContext<Context>());
            Assert.Null(job.GetContext<string>());
            Assert.Equal(typeof(Context), job.GetContextType());

            var derived = new DerivedContext();
            job.SetContext(derived);
            Assert.Same(derived, job.GetContext<Context>());
            Assert.Equal(typeof(DerivedContext), job.GetContextType());
            Assert.Throws<ArgumentNullException>(() => job.SetContext<Context>(null));
            Assert.Throws<ArgumentException>(() => job.SetContext("wrong"));

            Assert.Equal(typeof(Context), ((IStatemachineJob)CreateThreeStates().CreateJob(null)).GetContextType());
        }

        [Fact]
        public void JobOfOtherContextType_IsRejected()
        {
            using var testContext = TestHelper.PrepareTestContext();
            IStatemachineJob other = new Statemachine<string>(("A", () => Task.FromResult(""))).CreateJob("x");
            var statemachine = CreateThreeStates();
            Assert.Throws<ArgumentException>(() => statemachine.StartJob(other));
            Assert.Throws<ArgumentException>(() => statemachine.ContinueJob(other));
            Assert.Throws<ArgumentException>(() => statemachine.ExecuteNextState(other));
        }
    }
}

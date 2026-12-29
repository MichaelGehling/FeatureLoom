using FeatureLoom.DependencyInversion;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Scheduling
{
    /// <summary>
    /// Helpers to invoke delegates after a delay and to create <see cref="ActionSchedule"/>s on a <see cref="SchedulerService"/>.
    /// </summary>
    /// <remarks>
    /// The scheduler holds schedules only weakly: keep the returned schedule referenced as long as it should run.
    /// </remarks>
    public static class SchedulingExtensions
    {
        /// <summary>Waits between <paramref name="minDelayTime"/> and <paramref name="maxDelayTime"/>, then invokes <paramref name="action"/> unless cancelled.</summary>
        public static async Task InvokeDelayed(this Action action, TimeSpan minDelayTime, TimeSpan maxDelayTime, CancellationToken cancellationToken = default)
        {
            if (await AppTime.WaitAsync(minDelayTime, maxDelayTime, cancellationToken).ConfiguredAwait()) action();            
        }

        /// <summary>Waits between <paramref name="minDelayTime"/> and <paramref name="maxDelayTime"/>, then invokes <paramref name="asyncAction"/> unless cancelled.</summary>
        public static async Task InvokeDelayed(this Func<Task> asyncAction, TimeSpan minDelayTime, TimeSpan maxDelayTime, CancellationToken cancellationToken = default)
        {
            if (await AppTime.WaitAsync(minDelayTime, maxDelayTime, cancellationToken).ConfiguredAwait()) await asyncAction().ConfiguredAwait();
        }

        /// <summary>Waits between <paramref name="minDelayTime"/> and <paramref name="maxDelayTime"/>, then returns the result of <paramref name="action"/>,
        /// or the default value of <typeparamref name="T"/> if cancelled.</summary>
        // Separate from the overload with cancellationReturnValue: an optional T parameter made calls with a Func<Task> ambiguous.
        public static Task<T> InvokeDelayed<T>(this Func<T> action, TimeSpan minDelayTime, TimeSpan maxDelayTime, CancellationToken cancellationToken = default)
            => InvokeDelayed(action, minDelayTime, maxDelayTime, cancellationToken, default(T));

        /// <summary>Waits between <paramref name="minDelayTime"/> and <paramref name="maxDelayTime"/>, then returns the result of <paramref name="action"/>,
        /// or <paramref name="cancellationReturnValue"/> if cancelled.</summary>
        public static async Task<T> InvokeDelayed<T>(this Func<T> action, TimeSpan minDelayTime, TimeSpan maxDelayTime, CancellationToken cancellationToken, T cancellationReturnValue)
        {
            if (await AppTime.WaitAsync(minDelayTime, maxDelayTime, cancellationToken).ConfiguredAwait()) return action();
            else return cancellationReturnValue;
        }

        /// <summary>Waits between <paramref name="minDelayTime"/> and <paramref name="maxDelayTime"/>, then returns the result of <paramref name="asyncAction"/>,
        /// or the default value of <typeparamref name="T"/> if cancelled.</summary>
        public static Task<T> InvokeDelayed<T>(this Func<Task<T>> asyncAction, TimeSpan minDelayTime, TimeSpan maxDelayTime, CancellationToken cancellationToken = default)
            => InvokeDelayed(asyncAction, minDelayTime, maxDelayTime, cancellationToken, default(T));

        /// <summary>Waits between <paramref name="minDelayTime"/> and <paramref name="maxDelayTime"/>, then returns the result of <paramref name="asyncAction"/>,
        /// or <paramref name="cancellationReturnValue"/> if cancelled.</summary>
        public static async Task<T> InvokeDelayed<T>(this Func<Task<T>> asyncAction, TimeSpan minDelayTime, TimeSpan maxDelayTime, CancellationToken cancellationToken, T cancellationReturnValue)
        {
            if (await AppTime.WaitAsync(minDelayTime, maxDelayTime, cancellationToken).ConfiguredAwait()) return await asyncAction().ConfiguredAwait();
            else return cancellationReturnValue;
        }

        /// <summary>Waits at least <paramref name="delayTime"/> (see <see cref="AppTime.WaitAsync(TimeSpan, CancellationToken)"/>), then invokes <paramref name="action"/> unless cancelled.</summary>
        public static async Task InvokeDelayed(this Action action, TimeSpan delayTime, CancellationToken cancellationToken = default)
        {
            if (await AppTime.WaitAsync(delayTime, cancellationToken).ConfiguredAwait()) action();
        }

        /// <summary>Waits at least <paramref name="delayTime"/> (see <see cref="AppTime.WaitAsync(TimeSpan, CancellationToken)"/>), then invokes <paramref name="asyncAction"/> unless cancelled.</summary>
        public static async Task InvokeDelayed(this Func<Task> asyncAction, TimeSpan delayTime, CancellationToken cancellationToken = default)
        {
            if (await AppTime.WaitAsync(delayTime, cancellationToken).ConfiguredAwait()) await asyncAction().ConfiguredAwait();
        }

        /// <summary>Waits at least <paramref name="delayTime"/>, then returns the result of <paramref name="action"/>, or the default value of <typeparamref name="T"/> if cancelled.</summary>
        public static Task<T> InvokeDelayed<T>(this Func<T> action, TimeSpan delayTime, CancellationToken cancellationToken = default)
            => InvokeDelayed(action, delayTime, cancellationToken, default(T));

        /// <summary>Waits at least <paramref name="delayTime"/>, then returns the result of <paramref name="action"/>, or <paramref name="cancellationReturnValue"/> if cancelled.</summary>
        public static async Task<T> InvokeDelayed<T>(this Func<T> action, TimeSpan delayTime, CancellationToken cancellationToken, T cancellationReturnValue)
        {
            if (await AppTime.WaitAsync(delayTime, cancellationToken).ConfiguredAwait()) return action();
            else return cancellationReturnValue;
        }

        /// <summary>Waits at least <paramref name="delayTime"/>, then returns the result of <paramref name="asyncAction"/>, or the default value of <typeparamref name="T"/> if cancelled.</summary>
        public static Task<T> InvokeDelayed<T>(this Func<Task<T>> asyncAction, TimeSpan delayTime, CancellationToken cancellationToken = default)
            => InvokeDelayed(asyncAction, delayTime, cancellationToken, default(T));

        /// <summary>Waits at least <paramref name="delayTime"/>, then returns the result of <paramref name="asyncAction"/>, or <paramref name="cancellationReturnValue"/> if cancelled.</summary>
        public static async Task<T> InvokeDelayed<T>(this Func<Task<T>> asyncAction, TimeSpan delayTime, CancellationToken cancellationToken, T cancellationReturnValue)
        {
            if (await AppTime.WaitAsync(delayTime, cancellationToken).ConfiguredAwait()) return await asyncAction().ConfiguredAwait();
            else return cancellationReturnValue;
        }

        /// <summary>
        /// Creates a schedule from a trigger function, adds it to the scheduler and returns it.
        /// NOTE: The scheduler only keeps a weak reference to the schedule. If the schedule is not kept in another reference, it will be garbage collected.
        /// </summary>
        /// <param name="scheduler">The scheduler service to start the schedule on</param>
        /// <param name="name">The name of the new schedule</param>
        /// <param name="triggerAction">Takes the current UTC time and returns when to be triggered next, or <see cref="ScheduleStatus.Terminated"/> to end the schedule.</param>
        /// <param name="ct">Ends the schedule at its next trigger when cancelled.</param>
        /// <returns>The created schedule.</returns>
        public static ActionSchedule ScheduleAction(this SchedulerService scheduler, string name, Func<DateTime, ScheduleStatus> triggerAction, CancellationToken ct = default)
        {
            ActionSchedule schedule;
            if (ct == CancellationToken.None)
            {
                schedule = new ActionSchedule(name, triggerAction);
            }
            else
            {
                schedule = new ActionSchedule(name, t =>
                {
                    if (ct.IsCancellationRequested) return ScheduleStatus.Terminated;
                    return triggerAction(t);
                });
            }

            scheduler.AddSchedule(schedule);
            return schedule;
        }

        /// <summary>
        /// Creates a recurring schedule, adds it to the scheduler and returns it. The action is executed immediately and then every <paramref name="triggerTime"/>.
        /// NOTE: The scheduler only keeps a weak reference to the schedule. If the schedule is not kept in another reference, it will be garbage collected.
        /// </summary>
        /// <param name="scheduler">The scheduler service to start the schedule on</param>
        /// <param name="name">The name of the new schedule</param>
        /// <param name="triggerAction">The action that will be executed. It takes the current UTC time as input parameter</param>
        /// <param name="triggerTime">The time between two executions (with a tolerance of +15 ms)</param>
        /// <param name="ct">Ends the schedule at its next trigger when cancelled. Otherwise the action is repeated as long as the schedule is referenced.</param>
        /// <returns>The created schedule.</returns>
        public static ActionSchedule ScheduleAction(this SchedulerService scheduler, string name, Action<DateTime> triggerAction, TimeSpan triggerTime, CancellationToken ct = default)
        {
            return ScheduleAction(scheduler, name, now =>
            {
                if (ct.IsCancellationRequested) return ScheduleStatus.Terminated;
                triggerAction(now);
                return ScheduleStatus.WaitUntil(now + triggerTime);
            });
        }

        /// <summary>
        /// Creates a recurring schedule, adds it to the scheduler and returns it. The action is executed immediately and then every <paramref name="triggerTime"/>.
        /// NOTE: The scheduler only keeps a weak reference to the schedule. If the schedule is not kept in another reference, it will be garbage collected.
        /// </summary>
        /// <param name="scheduler">The scheduler service to start the schedule on</param>
        /// <param name="name">The name of the new schedule</param>
        /// <param name="triggerAction">The action that will be executed</param>
        /// <param name="triggerTime">The time between two executions (with a tolerance of +15 ms)</param>
        /// <param name="ct">Ends the schedule at its next trigger when cancelled. Otherwise the action is repeated as long as the schedule is referenced.</param>
        /// <returns>The created schedule.</returns>
        public static ActionSchedule ScheduleAction(this SchedulerService scheduler, string name, Action triggerAction, TimeSpan triggerTime, CancellationToken ct = default)
        {
            return ScheduleAction(scheduler, name, now =>
            {
                if (ct.IsCancellationRequested) return ScheduleStatus.Terminated;
                triggerAction();
                return ScheduleStatus.WaitUntil(now + triggerTime);
            });
        }

        /// <summary>
        /// Creates a recurring schedule on the shared <see cref="SchedulerService"/> (<c>Service&lt;SchedulerService&gt;.Instance</c>) and returns it.
        /// The action is executed immediately and then every <paramref name="triggerTime"/>.
        /// NOTE: The scheduler only keeps a weak reference to the schedule. If the schedule is not kept in another reference, it will be garbage collected.
        /// </summary>
        /// <param name="triggerAction">The action that will be executed. It takes the current UTC time as input parameter</param>
        /// <param name="name">The name of the new schedule</param>        
        /// <param name="triggerTime">The time between two executions (with a tolerance of +15 ms)</param>
        /// <param name="ct">Ends the schedule at its next trigger when cancelled. Otherwise the action is repeated as long as the schedule is referenced.</param>
        /// <returns>The created schedule.</returns>
        public static ActionSchedule ScheduleForRecurringExecution(this Action<DateTime> triggerAction, string name, TimeSpan triggerTime, CancellationToken ct = default)
        {
            return ScheduleAction(Service<SchedulerService>.Instance, name, triggerAction, triggerTime, ct);
        }

        /// <summary>
        /// Creates a recurring schedule on the shared <see cref="SchedulerService"/> (<c>Service&lt;SchedulerService&gt;.Instance</c>) and returns it.
        /// The action is executed immediately and then every <paramref name="triggerTime"/>.
        /// NOTE: The scheduler only keeps a weak reference to the schedule. If the schedule is not kept in another reference, it will be garbage collected.
        /// </summary>
        /// <param name="triggerAction">The action that will be executed</param>
        /// <param name="name">The name of the new schedule</param>        
        /// <param name="triggerTime">The time between two executions (with a tolerance of +15 ms)</param>
        /// <param name="ct">Ends the schedule at its next trigger when cancelled. Otherwise the action is repeated as long as the schedule is referenced.</param>
        /// <returns>The created schedule.</returns>
        public static ActionSchedule ScheduleForRecurringExecution(this Action triggerAction, string name, TimeSpan triggerTime, CancellationToken ct = default)
        {
            return ScheduleAction(Service<SchedulerService>.Instance, name, triggerAction, triggerTime, ct);
        }
    }
}
using System;

namespace FeatureLoom.Scheduling
{
    /// <summary>An <see cref="ISchedule"/> that calls a delegate on each trigger.</summary>
    public class ActionSchedule: ISchedule 
    {
        private Func<DateTime, ScheduleStatus> triggerAction;
        string name;

        /// <inheritdoc/>
        public string Name => name;

        /// <summary>Creates a schedule. Add it with <see cref="SchedulerService.AddSchedule(ISchedule)"/> and keep a reference to it while it should run.</summary>
        /// <param name="name">A name for diagnostics.</param>
        /// <param name="triggerAction">Called with the current UTC time; returns when to be triggered next or <see cref="ScheduleStatus.Terminated"/>.</param>
        public ActionSchedule(string name, Func<DateTime, ScheduleStatus> triggerAction)
        {
            this.triggerAction = triggerAction;
            this.name = name;
        }        

        /// <inheritdoc/>
        public ScheduleStatus Trigger(DateTime now)
        {
            return triggerAction(now);            
        }
    }
}
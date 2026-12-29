using System;

namespace FeatureLoom.Time
{
    /// <summary>
    /// A lightweight stopwatch on the <see cref="AppTime.Elapsed"/> timeline. Create one via <see cref="AppTime.TimeKeeper"/>.
    /// </summary>
    /// <remarks>
    /// A mutable struct: <see cref="Elapsed"/> updates <see cref="LastElapsed"/>, so store it in a variable (not a readonly field) and don't pass it by value
    /// if the caller needs the updated <see cref="LastElapsed"/>.
    /// </remarks>
    public struct TimeKeeper
    {
        private TimeSpan startTime;
        private TimeSpan lastElapsed;

        /// <summary>Creates a time keeper that measures from <paramref name="startTime"/> (a value of <see cref="AppTime.Elapsed"/>).</summary>
        public TimeKeeper(TimeSpan startTime)
        {
            this.startTime = startTime;
            this.lastElapsed = TimeSpan.Zero;
        }

        /// <summary>The time since the start (never negative). Also stored in <see cref="LastElapsed"/>.</summary>
        public TimeSpan Elapsed
        {
            get
            {
                lastElapsed = AppTime.Elapsed - startTime;
                if (lastElapsed < TimeSpan.Zero) lastElapsed = TimeSpan.Zero;
                return lastElapsed;
            }
        }

        /// <summary>The value of the last <see cref="Elapsed"/> call without reading the clock again; zero after a (re)start.</summary>
        public TimeSpan LastElapsed => lastElapsed;

        /// <summary>Restarts the measurement now.</summary>
        public void Restart() => Restart(AppTime.Elapsed);

        /// <summary>Restarts the measurement at <paramref name="startTime"/> (a value of <see cref="AppTime.Elapsed"/>).</summary>
        public void Restart(TimeSpan startTime)
        {
            this.startTime = startTime;
            this.lastElapsed = TimeSpan.Zero;
        }

        /// <summary>The start of the measurement on the <see cref="AppTime.Elapsed"/> timeline.</summary>
        public TimeSpan StartTime => startTime;        
    }
}
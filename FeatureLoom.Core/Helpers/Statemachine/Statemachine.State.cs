using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureLoom.Helpers
{
    public sealed partial class Statemachine<T> where T : class
    {
        /// <summary>
        /// A named state of a <see cref="Statemachine{T}"/>. Its action returns the name of the next state, or null or an empty string
        /// to finish the job. Can be created implicitly from a tuple of name and action.
        /// </summary>
        public readonly struct State
        {
            /// <summary>The unique name of the state.</summary>
            public readonly string name;

            /// <summary>The action executed in this state. It returns the name of the next state, or null or an empty string to finish the job.</summary>
            public readonly Func<T, CancellationToken, Task<string>> action;

            /// <summary>Creates a state whose action uses the context and the cancellation token.</summary>
            /// <param name="name">The unique name of the state.</param>
            /// <param name="action">The action that returns the name of the next state.</param>
            /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
            public State(string name, Func<T, CancellationToken, Task<string>> action)
            {
                this.name = name;
                this.action = action ?? throw new ArgumentNullException(nameof(action));
            }

            /// <summary>Creates a state whose action uses the context.</summary>
            /// <param name="name">The unique name of the state.</param>
            /// <param name="action">The action that returns the name of the next state.</param>
            /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
            public State(string name, Func<T, Task<string>> action)
            {
                if (action == null) throw new ArgumentNullException(nameof(action));
                this.name = name;
                this.action = (c, token) => action(c);
            }

            /// <summary>Creates a state whose action uses the cancellation token.</summary>
            /// <param name="name">The unique name of the state.</param>
            /// <param name="action">The action that returns the name of the next state.</param>
            /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
            public State(string name, Func<CancellationToken, Task<string>> action)
            {
                if (action == null) throw new ArgumentNullException(nameof(action));
                this.name = name;
                this.action = (c, token) => action(token);
            }

            /// <summary>Creates a state whose action uses neither the context nor the cancellation token.</summary>
            /// <param name="name">The unique name of the state.</param>
            /// <param name="action">The action that returns the name of the next state.</param>
            /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
            public State(string name, Func<Task<string>> action)
            {
                if (action == null) throw new ArgumentNullException(nameof(action));
                this.name = name;
                this.action = (c, token) => action();
            }

            /// <summary>Creates a state from a tuple of name and action.</summary>
            /// <param name="tuple">The unique name of the state and the action that returns the name of the next state.</param>
            public static implicit operator State((string name, Func<T, CancellationToken, Task<string>> action) tuple) => new State(tuple.name, tuple.action);

            /// <summary>Creates a state from a tuple of name and action.</summary>
            /// <param name="tuple">The unique name of the state and the action that returns the name of the next state.</param>
            public static implicit operator State((string name, Func<T, Task<string>> action) tuple) => new State(tuple.name, tuple.action);

            /// <summary>Creates a state from a tuple of name and action.</summary>
            /// <param name="tuple">The unique name of the state and the action that returns the name of the next state.</param>
            public static implicit operator State((string name, Func<CancellationToken, Task<string>> action) tuple) => new State(tuple.name, tuple.action);

            /// <summary>Creates a state from a tuple of name and action.</summary>
            /// <param name="tuple">The unique name of the state and the action that returns the name of the next state.</param>
            public static implicit operator State((string name, Func<Task<string>> action) tuple) => new State(tuple.name, tuple.action);
        }
    }
}

namespace FeatureLoom.Synchronization
{
    /// <summary>
    /// Holds an array of <see cref="IAsyncWaitHandle"/>s.
    /// </summary>
    /// <remarks>
    /// Mutable struct: <see cref="Init"/> only affects the instance it is called on. Store it in a non-readonly field,
    /// otherwise <see cref="Init"/> works on a defensive copy and <see cref="All"/> stays <c>null</c>.
    /// The array is stored as given (not copied).
    /// </remarks>
    public struct WaitHandleCollection
    {
        private IAsyncWaitHandle[] array;

        /// <summary>
        /// Replaces the stored wait handles.
        /// </summary>
        /// <param name="newArray">The wait handles to store. The array instance itself is stored.</param>
        /// <returns>The stored array, same as <see cref="All"/>.</returns>
        public IAsyncWaitHandle[] Init(params IAsyncWaitHandle[] newArray)
        {
            array = newArray;
            return All;
        }

        /// <summary>
        /// Gets the stored wait handles, or <c>null</c> if <see cref="Init"/> was not called.
        /// </summary>
        public IAsyncWaitHandle[] All => array;
    }
}
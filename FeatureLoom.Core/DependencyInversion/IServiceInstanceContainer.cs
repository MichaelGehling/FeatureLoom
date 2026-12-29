using System;

namespace FeatureLoom.DependencyInversion
{
    /// <summary>
    /// Read access to a registered service instance (one per service type and instance name), as returned by
    /// <see cref="ServiceRegistry.GetAllRegisteredServices"/>. Mainly intended for diagnostics and tooling;
    /// regular code uses <see cref="Service{T}"/>.
    /// </summary>
    public interface IServiceInstanceContainer
    {
        /// <summary>
        /// Creates a new instance as explicit override for the current execution context and its descendants
        /// (same as <see cref="Service{T}.CreateLocalServiceInstance(string, T)"/> without an instance).
        /// </summary>
        void CreateLocalServiceInstance();

        /// <summary>
        /// Clears this service in the current local scope and removes the current context's explicit override,
        /// so the global instance is used again.
        /// </summary>
        /// <param name="useLocalInstanceAsGlobal">If true, the current context's completed local instance becomes the global instance.</param>
        void ClearAllLocalServiceInstances(bool useLocalInstanceAsGlobal);

        /// <summary>
        /// Gets the service type (the type parameter of <see cref="Service{T}"/>), which may be an interface or base class.
        /// </summary>
        Type ServiceType { get; }

        /// <summary>
        /// Gets the instance that is valid for the current execution context (local if one applies, otherwise global).
        /// Creates the instance if it does not exist yet.
        /// </summary>
        object Instance { get; }

        /// <summary>
        /// Gets the global instance, or null if it was not created yet. Does not create an instance.
        /// </summary>
        object GlobalInstance { get; }

        /// <summary>
        /// Gets whether a local instance (local scope or explicit override) applies to the current execution context.
        /// </summary>
        bool UsesLocalInstance { get; }

        /// <summary>
        /// Gets the service instance name; empty for the unnamed (default) instance.
        /// </summary>
        string ServiceInstanceName { get; }

        /// <summary>
        /// Gets the creator used to create new instances of this service.
        /// </summary>
        IServiceInstanceCreator ServiceInstanceCreator { get; }
    }

    // Preparation only changes metadata; the returned action may execute a service factory.
    internal interface IPreparedServiceInstanceContainer : IServiceInstanceContainer
    {
        void EnableLocalServiceInstances();
        Action PrepareLocalServiceInstance();
        object GetGlobalInstance();
        void ClearAllLocalServiceInstances(bool useLocalInstanceAsGlobal, bool allContexts);
    }
}
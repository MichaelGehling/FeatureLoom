using System;

namespace FeatureLoom.DependencyInversion
{
    /// <summary>
    /// Creates instances for a service. Registered per service type by <see cref="Service{T}.Init(Func{string, T}, bool)"/>,
    /// or automatically for types with a public parameterless constructor.
    /// </summary>
    public interface IServiceInstanceCreator
    {
        /// <summary>
        /// Gets the type of the instances this creator produces.
        /// </summary>
        Type ServiceType { get; }

        /// <summary>
        /// Creates a new instance, typed as <typeparamref name="S"/>.
        /// </summary>
        /// <typeparam name="S">The requested type; must be assignable from <see cref="ServiceType"/>.</typeparam>
        /// <param name="name">The service instance name, passed to the factory method (empty for the unnamed instance).</param>
        /// <returns>The new instance, or null if <typeparamref name="S"/> is not assignable from <see cref="ServiceType"/> or the factory returned null.</returns>
        S CreateServiceInstance<S>(string name = null) where S : class;
    }
}
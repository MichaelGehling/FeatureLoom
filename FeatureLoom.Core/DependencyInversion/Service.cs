using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using FeatureLoom.Serialization;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using FeatureLoom.Logging;

namespace FeatureLoom.DependencyInversion
{
    /// <summary>
    /// Provides a flexible, thread-safe service locator for type <typeparamref name="T"/>.
    /// Supports unnamed (default), named, and context-local service instances.
    /// Automatically creates instances if a parameterless constructor is available.
    /// Matches requested interfaces to concrete types, preferring already initialized instances.
    /// <para>
    /// <b>Disposal Notice:</b> If a service instance implements <see cref="IDisposable"/>, it will be disposed automatically
    /// when it is no longer referenced anywhere in the application (i.e., when it is garbage collected).
    /// This applies to both factory-created and user-supplied instances, including local/contextual instances.
    /// You do not need to manually dispose service instances managed by this class.
    /// </para>
    /// <para>
    /// <b>Resolution:</b> If no instance exists yet for the requested type and name, an existing service with the same name whose type is
    /// assignable to <typeparamref name="T"/> is reused. Otherwise a new instance is created by the factory registered via
    /// <see cref="Init(Func{string, T}, bool)"/>, a compatible registered factory, the public parameterless constructor of <typeparamref name="T"/>,
    /// or (if <see cref="ServiceRegistry.AllowToSearchAssembly"/> is true) the first type in the loaded assemblies that implements
    /// <typeparamref name="T"/> and has a public parameterless constructor. If none applies, accessing the instance throws an <see cref="Exception"/>.
    /// </para>
    /// <para>
    /// <b>Local instances:</b> <see cref="ServiceRegistry.CreateLocalInstancesForAllServices"/> creates a scope with own instances for the
    /// current execution context and its descendants (used e.g. for test isolation); <see cref="CreateLocalServiceInstance(string, T)"/>
    /// overrides a single service for the current execution context. Setting an instance within a scope only changes the local instance.
    /// Setting null discards the set instance, so the next access falls back to the next applicable instance or creates a new one.
    /// </para>
    /// </summary>
    public static partial class Service<T> where T : class
    {
        // Holds the unnamed (default) service instance container.
        private static ServiceInstanceContainer unnamedInstanceContainer;

        // Holds named service instance containers, keyed by name.
        private static Dictionary<string, ServiceInstanceContainer> namedInstanceContainers = new Dictionary<string, ServiceInstanceContainer>();

        // Lock to ensure thread-safe modifications to service containers.
        private static MicroLock modifyLock = new MicroLock();

        // Indicates whether the service has been initialized.
        private static bool initialized = false;

        /// <summary>
        /// Initializes the service with a factory method for creating instances.
        /// Optionally resets all existing service instances.
        /// </summary>
        /// <param name="createServiceAction">Factory method to create service instances.</param>
        /// <param name="forceReset">If true, resets all existing instances before initializing.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the created service instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced anywhere in the application.
        /// </remarks>
        public static void Init(Func<string, T> createServiceAction, bool forceReset = true)
        {
            if (forceReset) Reset();
            ServiceRegistry.RegisterCreator(new ServiceInstanceCreator(createServiceAction));
            initialized = true;            
        }

        /// <summary>
        /// Resets the service by unregistering and clearing all unnamed and named service instances.
        /// Thread-safe.
        /// </summary>
        /// <remarks>
        /// <b>Disposal Notice:</b> Service instances that implement <see cref="IDisposable"/> will be disposed automatically
        /// when they are no longer referenced.
        /// </remarks>
        public static void Reset()
        {
            using (modifyLock.Lock())
            {
                if (unnamedInstanceContainer != null)
                {                    
                    ServiceRegistry.UnregisterService(unnamedInstanceContainer);
                    unnamedInstanceContainer = null;
                }
                if (namedInstanceContainers.Count > 0)
                {                    
                    ServiceRegistry.UnregisterServices(namedInstanceContainers.Values);
                    namedInstanceContainers = new Dictionary<string, ServiceInstanceContainer>();
                }
            }
        }

        /// <summary>
        /// Gets whether the service has been initialized.
        /// </summary>
        public static bool IsInitialized
        {
            get
            {
                if (!initialized) initialized = ServiceRegistry.TryGetServiceInstanceCreator<T>(out _);
                return initialized;
            }
        }

        /// <summary>
        /// Gets the unnamed (default) service instance.
        /// </summary>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static T Get()
        {
            if (unnamedInstanceContainer != null) return unnamedInstanceContainer.Instance;
            return HandleUninitializedGet("");
        }

        /// <summary>
        /// Sets the unnamed (default) service instance.
        /// </summary>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void Set(T serviceInstance)
        {
            ServiceRegistry.AttachAutoDispose(serviceInstance);
            if (unnamedInstanceContainer != null)
            {
                unnamedInstanceContainer.Instance = serviceInstance;
            }
            else
            {
                HandleUninitializedSet(serviceInstance, "");
            }
        }

        /// <summary>
        /// Gets a named service instance.
        /// </summary>
        /// <param name="serviceInstanceName">The name of the service instance.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static T Get(string serviceInstanceName)
        {
            if (serviceInstanceName.EmptyOrNull()) return Get();

            if (namedInstanceContainers.TryGetValue(serviceInstanceName, out ServiceInstanceContainer instanceContainer)) return instanceContainer.Instance;
            return HandleUninitializedGet(serviceInstanceName);
        }

        /// <summary>
        /// Sets a named service instance.
        /// </summary>
        /// <param name="serviceInstanceName">The name of the service instance.</param>
        /// <param name="serviceInstance">The service instance to set.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void Set(string serviceInstanceName, T serviceInstance)
        {
            if (serviceInstanceName.EmptyOrNull())
            {
                Set(serviceInstance);
                return;
            }

            ServiceRegistry.AttachAutoDispose(serviceInstance);

            if (namedInstanceContainers.TryGetValue(serviceInstanceName, out ServiceInstanceContainer instanceContainer))
            {                
                instanceContainer.Instance = serviceInstance;
            }
            else
            {                
                HandleUninitializedSet(serviceInstance, serviceInstanceName);
            }
        }

        /// <summary>
        /// Deletes the unnamed (default) service instance.
        /// </summary>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void Delete()
        {
            if (unnamedInstanceContainer != null)
            {                
                unnamedInstanceContainer = null;
                ServiceRegistry.DeleteServiceInstanceContainer<T>("");
            }
        }

        /// <summary>
        /// Deletes a named service instance.
        /// </summary>
        /// <param name="serviceInstanceName">The name of the service instance to delete.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void Delete(string serviceInstanceName)
        {
            if (serviceInstanceName.EmptyOrNull())
            {
                Delete();
                return;
            }

            using (modifyLock.Lock())
            {
                // Readers access namedInstanceContainers without lock, so it must only be replaced, never mutated.
                var namedInstanceContainersCopy = namedInstanceContainers;
                if (!namedInstanceContainersCopy.ContainsKey(serviceInstanceName)) return;
                var newNamedInstanceContainers = new Dictionary<string, ServiceInstanceContainer>(namedInstanceContainersCopy);
                newNamedInstanceContainers.Remove(serviceInstanceName);
                namedInstanceContainers = newNamedInstanceContainers;
            }
            ServiceRegistry.DeleteServiceInstanceContainer<T>(serviceInstanceName);
        }

        /// <summary>
        /// Gets or sets the unnamed (default) service instance.
        /// </summary>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static T Instance
        {
            get => Get();
            set => Set(value);
        }

        /// <summary>
        /// Creates a context-local unnamed service instance.
        /// </summary>
        /// <param name="localServiceInstance">Optional instance to use as the local instance.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void CreateLocalServiceInstance(T localServiceInstance = null) => CreateLocalServiceInstance("", localServiceInstance);

        /// <summary>
        /// Creates a context-local named service instance.
        /// </summary>
        /// <param name="serviceInstanceName">The name of the service instance.</param>
        /// <param name="localServiceInstance">Optional instance to use as the local instance.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void CreateLocalServiceInstance(string serviceInstanceName, T localServiceInstance = null)
        {
            ServiceRegistry.AttachAutoDispose(localServiceInstance);

            if (serviceInstanceName.EmptyOrNull())
            {
                if (unnamedInstanceContainer == null)
                {
                    if (!ServiceRegistry.TryGetServiceInstanceContainer("", out ServiceInstanceContainer newContainer))
                        throw new Exception($"Cannot create Service of type {typeof(T)}. Please initialize it first.");
                    unnamedInstanceContainer = newContainer;
                }                
                unnamedInstanceContainer.CreateLocalServiceInstance(localServiceInstance);
            }
            else
            {
                if (!namedInstanceContainers.TryGetValue(serviceInstanceName, out ServiceInstanceContainer instanceContainer))
                {
                    if (!ServiceRegistry.TryGetServiceInstanceContainer<T>(serviceInstanceName, out instanceContainer))
                        throw new Exception($"Cannot create Service of type {typeof(T)}. Please initialize it first.");
                    instanceContainer = CacheNamedContainer(serviceInstanceName, instanceContainer, false);
                }
                instanceContainer.CreateLocalServiceInstance(localServiceInstance);
            }
        }

        /// <summary>
        /// Clears this service's named and unnamed instances in the current scope and current context's explicit overrides.
        /// Independent scopes are not cleared.
        /// </summary>
        /// <param name="useLocalInstanceAsGlobal">If true, replaces the global instance with the local instance.</param>
        /// <remarks>
        /// <b>Disposal Notice:</b> If the instance implements <see cref="IDisposable"/>, it will be disposed automatically
        /// when it is no longer referenced.
        /// </remarks>
        public static void ClearAllLocalServiceInstances(bool useLocalInstanceAsGlobal)
        {
            ClearAllLocalServiceInstances(useLocalInstanceAsGlobal, false);
        }

        /// <summary>
        /// Clears this service's current-scope instances, or explicitly clears its instances in every context.
        /// Subsequent lookups fall back to global instances for the cleared entries.
        /// </summary>
        /// <param name="useLocalInstanceAsGlobal">If true, promotes only the caller's completed local instances to globals.</param>
        /// <param name="allContexts">If true, clears this service in all contexts; otherwise only in the caller's scope and context.</param>
        public static void ClearAllLocalServiceInstances(bool useLocalInstanceAsGlobal, bool allContexts = false)
        {
            if (unnamedInstanceContainer != null) unnamedInstanceContainer.ClearAllLocalServiceInstances(useLocalInstanceAsGlobal, allContexts);
            var namedInstanceContainersCopy = namedInstanceContainers;
            foreach (var container in namedInstanceContainersCopy.Values) container.ClearAllLocalServiceInstances(useLocalInstanceAsGlobal, allContexts);
        }

        // Internal helper: Handles setting an instance when not yet initialized.
        private static void HandleUninitializedSet(T value, string serviceInstanceName)
        {
            if (value == null) return;
            // Prefer the factory registered for T (e.g. via Init), so new local instances are created the same way as via Get.
            if (!ServiceRegistry.TryGetRegisteredServiceInstanceCreator(typeof(T), out IServiceInstanceCreator creator) &&
                !ServiceRegistry.TryGetServiceInstanceCreatorFromType(value.GetType(), out creator))
                throw new Exception($"Cannot create Service from instance type {value.GetType()}. Please initialize it first.");
            ServiceInstanceContainer newContainer = new ServiceInstanceContainer(creator, serviceInstanceName);
            ServiceRegistry.RegisterService(newContainer);
            newContainer.Instance = value;

            if (serviceInstanceName == "")
            {
                unnamedInstanceContainer = newContainer;
            }
            else CacheNamedContainer(serviceInstanceName, newContainer, true);
        }

        // Adds a container to the named cache via copy-on-write, because readers access the dictionary without lock.
        // Returns the cached container, which is an already cached one if replaceExisting is false.
        private static ServiceInstanceContainer CacheNamedContainer(string serviceInstanceName, ServiceInstanceContainer container, bool replaceExisting)
        {
            using (modifyLock.Lock())
            {
                var namedInstanceContainersCopy = namedInstanceContainers;
                if (!replaceExisting && namedInstanceContainersCopy.TryGetValue(serviceInstanceName, out var cachedContainer)) return cachedContainer;
                var newNamedInstanceContainers = new Dictionary<string, ServiceInstanceContainer>(namedInstanceContainersCopy);
                newNamedInstanceContainers[serviceInstanceName] = container;
                namedInstanceContainers = newNamedInstanceContainers;
                return container;
            }
        }

        // Internal helper: Handles getting an instance when not yet initialized.
        private static T HandleUninitializedGet(string serviceInstanceName)
        {
            if (!ServiceRegistry.TryGetServiceInstanceContainer<T>(serviceInstanceName, out ServiceInstanceContainer newContainer))
                throw new Exception($"Cannot create Service of type {typeof(T)}. Please initialize it first.");
            if (serviceInstanceName == "")
            {
                unnamedInstanceContainer = newContainer;
            }
            else newContainer = CacheNamedContainer(serviceInstanceName, newContainer, false);
            return newContainer.Instance;
        }
    }
}

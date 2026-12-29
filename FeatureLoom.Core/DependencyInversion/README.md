# FeatureLoom.DependencyInversion

Service locator `Service<T>` with lazily created, named and context-local instances, plus `Factory` for replaceable object creation.

Status: **Stable**. Open design points are listed in the [plan](../../plans/core-improvement/01-bugs.md) (C32–C34).

## Contents

- [Quick Start](#quick-start)
- [Core Concepts](#core-concepts)
- [Benefits and Comparison](#benefits-and-comparison)
- [Feature Catalog](#feature-catalog)
- [Getting and Setting Instances](#getting-and-setting-instances)
- [Initialization and Resolution](#initialization-and-resolution)
- [Local Instances and Scopes](#local-instances-and-scopes)
- [Factory](#factory)
- [Disposal](#disposal)
- [Thread Safety and Performance](#thread-safety-and-performance)
- [Target Framework Notes](#target-framework-notes)
- [Pitfalls and Limits](#pitfalls-and-limits)
- [Related Namespaces](#related-namespaces)

The code of this guide is compiled and run by `FeatureLoom.Tests/DependencyInversion/DependencyInversionGuideTests.cs`.

## Quick Start

```csharp
// Created on first access via the public parameterless constructor; the same instance everywhere.
Service<Settings>.Instance.Timeout = 5.Seconds();
TimeSpan timeout = Service<Settings>.Instance.Timeout;

// Interfaces and types without a parameterless constructor get a factory.
Service<IClock>.Init(_ => new SystemClock());
IClock clock = Service<IClock>.Instance;
```

## Core Concepts

- **One instance per type and name.** `Service<T>` is a static generic class: each `T` has one unnamed instance and any number of named instances. Access after the first one is a static field read, so callers don't need to cache the instance.
- **Created on demand.** The first access creates the instance: via the factory registered with `Init` (for `T` or for a type implementing `T`), else via the public parameterless constructor of `T`, else (for interfaces and abstract types) via the first loaded type that implements `T` and has a public parameterless constructor.
- **Interfaces reuse existing services.** If no instance exists for `Service<IFoo>`, but `Service<Foo>` already has one with the same name, that one is reused.
- **Local instances for isolation.** A local scope gives the current execution context (and everything started from it) its own instances of all services. FeatureLoom's tests use this for isolation (`TestHelper.PrepareTestContext()`).
- **Disposal by the garbage collector.** Disposable service instances are disposed when they are no longer referenced.

## Benefits and Comparison

- **One mechanism for the whole library**: FeatureLoom's own services (time source, scheduler, logging) are `Service<T>` instances, so your services and FeatureLoom's are replaced and isolated the same way, without an extra container package.
- **No setup**: classes with a public parameterless constructor are available without registration; interfaces resolve to existing instances or a found implementation.
- **Reachable from any code**: static code, deserialized objects, legacy code without a composition root.
- **Test isolation without a container per test**: a local scope gives each test own instances of all services, also inside code that knows nothing about scopes, and flows into tasks started by the test.
- **Cheap access**: after the first access, `Instance` costs about a static field read.

| Alternative | Focus | Compared with FeatureLoom |
|---|---|---|
| `Microsoft.Extensions.DependencyInjection` | Constructor injection with explicit registrations and lifetimes, built at application start; the standard of ASP.NET Core and Generic Host. | Dependencies are visible in constructors there; `Service<T>` needs no registration or composition root. Both combine: `services.AddTransient(_ => Service<Settings>.Instance)` keeps the scoping of `Service<T>`. |
| Static singleton (`static readonly Instance`) | Simplest global access. | Cannot be replaced or isolated per test; `Service<T>` keeps the static access and adds replacement, named instances and local scopes. |
| Autofac and other full containers | Modules, decorators, interception, property injection. | FeatureLoom has none of these container features and needs no configuration. |

## Feature Catalog

| Type / member | Purpose | Section |
|---|---|---|
| `Service<T>.Instance`, `Get`, `Set` | Access or replace the unnamed or a named instance | [Getting and Setting Instances](#getting-and-setting-instances) |
| `Service<T>.Delete`, `Reset` | Remove one or all instances of a service type | [Getting and Setting Instances](#getting-and-setting-instances) |
| `Service<T>.Init`, `IsInitialized` | Register a factory, check if instances can be created | [Initialization and Resolution](#initialization-and-resolution) |
| `ServiceRegistry.AllowToSearchAssembly` | Allow or prevent the search for implementations in loaded assemblies | [Initialization and Resolution](#initialization-and-resolution) |
| `ServiceRegistry.CreateLocalInstancesForAllServices`, `ClearAllLocalServiceInstances` | Local scope with own instances of all services | [Local Instances and Scopes](#local-instances-and-scopes) |
| `Service<T>.CreateLocalServiceInstance`, `ClearAllLocalServiceInstances` | Local override of a single service | [Local Instances and Scopes](#local-instances-and-scopes) |
| `ServiceRegistry.GetAllRegisteredServices`, `IServiceInstanceContainer` | Inspect registered services (diagnostics) | [Local Instances and Scopes](#local-instances-and-scopes) |
| `Factory.Create`, `Override`, `RemoveOverride`, `TryCreateFromType` | Object creation that can be replaced, e.g. in tests | [Factory](#factory) |

## Getting and Setting Instances

```csharp
Service<Settings>.Set(new Settings { Timeout = 2.Seconds() });   // replaces the unnamed instance
Settings backup = Service<Settings>.Get("backup");               // named instance, independent of the unnamed one
Service<Settings>.Delete("backup");                              // the next access creates a new one
Service<Settings>.Reset();                                       // removes all instances of this service type
```

- `Instance` is the same as `Get()` and `Set(value)`. A null or empty name means the unnamed instance.
- Setting null discards the set instance, so the next access falls back to the next applicable instance or creates a new one.
- Inside a local scope, `Set` only changes the local instance (see below).

## Initialization and Resolution

```csharp
Service<IConnection>.Init(name => new Connection(name == "" ? "default" : name));
IConnection main = Service<IConnection>.Instance;          // the factory gets "" for the unnamed instance
IConnection backup = Service<IConnection>.Get("backup");   // the factory gets "backup"
bool ready = Service<IConnection>.IsInitialized;           // true: instances can be created
```

- `Init(factory, forceReset: true)` registers the factory for `T` and by default removes all existing instances of the service type.
- `IsInitialized` is true if an instance can be created (factory, constructor or assembly search). It doesn't create an instance.
- If no instance can be created, accessing it throws an `Exception` ("Please initialize it first").
- The assembly search takes the first matching type. Set `ServiceRegistry.AllowToSearchAssembly = false` or call `Init` if several implementations exist. A failed search is cached until another assembly gets loaded (`ServiceRegistry.ClearFailedAssemblySearchCache()` resets it).

Interfaces reuse an existing compatible service with the same name:

```csharp
Printer concrete = Service<Printer>.Instance;
IPrinter viaInterface = Service<IPrinter>.Instance;   // the same Printer instance
```

- Factories are global: `Init` applies to all scopes, also to running tests. Use separate service types per test when tests register factories.

## Local Instances and Scopes

A local scope gives the calling execution context and its descendants (tasks, threads and async continuations started from it) own instances of all services. Instances created or set inside the scope are not visible outside:

```csharp
Service<Settings>.Instance.Timeout = 5.Seconds();
await Task.Run(() =>
{
	ServiceRegistry.CreateLocalInstancesForAllServices();   // new scope for this context and its descendants
	Service<Settings>.Instance.Timeout = 1.Seconds();       // changes only the local instance
});
TimeSpan outside = Service<Settings>.Instance.Timeout;      // still 5 seconds
```

A single service can be overridden for the current execution context:

```csharp
Service<Settings>.CreateLocalServiceInstance(new Settings { Timeout = 3.Seconds() });
TimeSpan local = Service<Settings>.Instance.Timeout;        // 3 seconds in this context and its descendants
Service<Settings>.ClearAllLocalServiceInstances(useLocalInstanceAsGlobal: false);
```

- Scopes and overrides are stored in an `AsyncLocal`: they flow into everything started afterwards, but a scope created inside an async method or a task does not flow back to the caller. A scope created in a synchronous method stays active in the caller.
- `ServiceRegistry.ClearAllLocalServiceInstances(useLocalInstanceAsGlobal)` closes the caller's scope; `allContexts: true` closes all scopes. With `useLocalInstanceAsGlobal: true`, the caller's already created local instances become the global ones.
- `ServiceRegistry.GetAllRegisteredServices()` returns `IServiceInstanceContainer`s for diagnostics: type, name, current and global instance, and whether a local instance applies.

## Factory

`Factory` creates objects in a way that tests can replace:

```csharp
IParser parser = Factory.Create<IParser>(() => new JsonParser());   // default creation
Factory.Override<IParser>(() => new FakeParser());                  // e.g. in a test
parser = Factory.Create<IParser>(() => new JsonParser());           // creates a FakeParser
Factory.RemoveOverride<IParser>();

Factory.TryCreateFromType(typeof(JsonParser), out object created);  // also uses non-public parameterless constructors
```

- Overrides are stored as service instances, so they follow the scoping: an override set inside a local scope (e.g. a test context) only applies there, and a new scope starts without overrides.
- `TryCreateFromType` uses the override registered for exactly that type and caches a compiled constructor per type.

## Disposal

```csharp
Service<Cache>.Set(new Cache());   // Cache implements IDisposable
Service<Cache>.Delete();           // disposed once it is garbage collected
```

- Instances set via `Set`/`CreateLocalServiceInstance` and instances created by the service are disposed when they are garbage collected. Each instance is disposed at most once, also if it was set several times.
- `Dispose` runs on the finalizer thread at an unknown time. An exception thrown there terminates the process.
- If you dispose an instance yourself, it is disposed again when collected, so `Dispose` must tolerate repeated calls.

## Thread Safety and Performance

- All members are thread-safe. Concurrent first accesses create one global instance (per scope one local instance).
- `Instance`/`Get` read a static field and the container. Once local scopes are used in the process, an access also reads an `AsyncLocal`, and inside a scope it takes a short lock. Cache the instance only in very hot loops.
- Factories run outside the registry lock, so they may access other services.
- `Init`, `Set`, `Reset` and scope creation are meant for setup and tests, not hot paths. The first resolution of an interface without factory scans the loaded assemblies.

## Target Framework Notes

Identical on all target frameworks.

## Pitfalls and Limits

- Accessing `Service<IFoo>` before `Service<Foo>` creates two separate instances: the interface instance is created by the assembly search, and `Service<Foo>` gets its own. Access the concrete type first or call `Init`.
- `Set` before the first access needs a way to create further instances (factory registered via `Init` or a creatable type); otherwise it throws (C32).
- `Init` with the default `forceReset: true` removes existing instances of the service type in all contexts.
- Changing `ServiceRegistry.AllowToSearchAssembly` affects the whole process.
- Errors are reported as plain `Exception` (C33).

## Related Namespaces

- [Helpers](../Helpers) — `TestHelper.PrepareTestContext()` creates a local scope per test.
- [Extensions](../Extensions) — `AttachDestructor` and `MetaData`, used for the automatic disposal.
- [Time](../Time) — `AppTime` is based on the replaceable `Service<IAppTime>`.
- [Synchronization](../Synchronization) — `MicroLock`, used internally.

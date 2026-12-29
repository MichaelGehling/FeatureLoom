using System;
using System.Threading;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>Facts about the type argument of an append or query.</summary>
internal static class DeclaredType<T>
{
    /// <summary>True if every non-null value of type <typeparamref name="T"/> has exactly this type (e.g. value types and sealed classes).</summary>
    public static readonly bool IsFinal = LogActualTypes.IsFinal(typeof(T));
}

/// <summary>Helpers to store payloads as their actual type and to find these types again by the name stored in the log.</summary>
internal static class LogActualTypes
{
    private static int assemblyLoadCount;

    static LogActualTypes()
    {
        AppDomain.CurrentDomain.AssemblyLoad += (_, _) => Interlocked.Increment(ref assemblyLoadCount);
    }

    /// <summary>Changes when an assembly is loaded: names that weren't found before may be found then.</summary>
    public static int AssemblyLoadCount => Volatile.Read(ref assemblyLoadCount);

    public static bool IsFinal(Type type)
    {
        // Arrays are always sealed, but a variable of type object[] can hold a string[].
        if (type.IsArray) return IsFinal(type.GetElementType());
        return type.IsValueType || type.IsSealed;
    }

    /// <summary>
    /// True if a reader can find the type by its default name. False for compiler-generated types (e.g. anonymous types) and for
    /// internal types of the runtime (e.g. LINQ iterators), which can't be deserialized.
    /// </summary>
    public static bool CanBeFoundByName(Type type)
    {
        var definition = type;
        while (definition.IsArray) definition = definition.GetElementType();
        if (definition.IsGenericType) definition = definition.GetGenericTypeDefinition();
        // Only compiler-generated types have such names.
        if (definition.Name.IndexOf('<') >= 0) return false;
        string ns = definition.Namespace;
        if (!definition.IsVisible && ns != null && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal))) return false;
        return FindByName(TypeNameHelper.Shared.GetSimplifiedTypeName(type)) == type;
    }

    /// <summary>Finds a type of the loaded assemblies by its default name; null if there is none.</summary>
    public static Type FindByName(string name)
    {
        try
        {
            return TypeNameHelper.Shared.GetTypeFromSimplifiedName(name);
        }
        catch (Exception)
        {
            // The name can be any text (explicit names), e.g. one that looks like an invalid generic type.
            return null;
        }
    }

    /// <summary>Creates a default definition (JSON codec) for the type with the given default name; null if there is no usable type.</summary>
    public static LogPayloadType TryCreateByName(string name)
    {
        var type = FindByName(name);
        if (type == null || type.ContainsGenericParameters) return null;
        try
        {
            return LogPayloadTypeFactory.For(type).Create();
        }
        catch (Exception)
        {
            // Types that can't be a type argument, e.g. ref structs or static classes.
            return null;
        }
    }
}

/// <summary>Creates definitions for a type that is only known at runtime. Virtual calls instead of reflection, so exceptions stay unwrapped.</summary>
internal abstract class LogPayloadTypeFactory
{
    public static LogPayloadTypeFactory For(Type type) => (LogPayloadTypeFactory)Activator.CreateInstance(typeof(Generic<>).MakeGenericType(type));

    public abstract LogPayloadType Create();
    public abstract LogPayloadType GetOrRegister(LogPayloadTypeRegistry registry);

    private sealed class Generic<T> : LogPayloadTypeFactory
    {
        public override LogPayloadType Create() => new LogPayloadType<T>();
        public override LogPayloadType GetOrRegister(LogPayloadTypeRegistry registry) => registry.GetOrRegister<T>();
    }
}

using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FeatureLoom.Extensions;
using System.Reflection;
using FeatureLoom.Logging;
using FeatureLoom.Helpers;
using System.Runtime.CompilerServices;

namespace FeatureLoom.Helpers
{
    /// <summary>
    /// Converts types to simplified, assembly-independent names (e.g. <c>System.Collections.Generic.List&lt;System.String&gt;</c>)
    /// and resolves such names back to types. Results are cached in both directions.
    /// </summary>
    public class TypeNameHelper
    {
        /// <summary>
        /// A shared, thread-safe instance.
        /// </summary>
        public static TypeNameHelper Shared { get; } = new TypeNameHelper();

        /// <summary>
        /// File paths of assemblies that are loaded (via <see cref="Assembly.LoadFrom(string)"/>) when a type name can't be
        /// resolved from the currently loaded assemblies. Only add trusted paths, because loading executes the assembly's code.
        /// The list itself is not synchronized; configure it before resolving types concurrently.
        /// </summary>
        public List<string> SupplementaryAssemblies { get; } = new List<string>();
        readonly private Dictionary<Assembly, Box<int>> checkedAssemblies = new();


        readonly private Dictionary<Type, string> typeToName = new Dictionary<Type, string>();
        readonly private FeatureLock typeToNameLock = null;

        // Names can come from untrusted sources (e.g. "$type" in JSON), so their complexity and the size of the cache are limited:
        // resolving is recursive, and there is an endless number of valid array and generic types.
        private const int MaxNameLength = 16 * 1024;
        private const int MaxNameNesting = 100;
        private const int MaxCachedNames = 10_000;

        readonly private Dictionary<string, Type> nameToType = new Dictionary<string, Type>();
        readonly private FeatureLock nameToTypeLock = null;

        /// <summary>
        /// Creates a new instance with its own caches.
        /// </summary>
        /// <param name="threadSafe">If true, cache access is synchronized; use false only if the instance is used by a single thread.</param>
        public TypeNameHelper(bool threadSafe)
        {
            if (threadSafe)
            {
                typeToNameLock = new();
                nameToTypeLock = new();
            }
        }

        /// <summary>
        /// Creates a new thread-safe instance with its own caches.
        /// </summary>
        public TypeNameHelper()
        {
            typeToNameLock = new();
            nameToTypeLock = new();
        }

        /// <summary>
        /// Creates a simplified, human-readable type name string from a <see cref="Type"/> object.
        /// This format omits assembly qualifications, making it cleaner for display or serialization.
        /// The result can be converted back to a <see cref="Type"/> using <see cref="GetTypeFromSimplifiedName"/>.
        /// <example>
        /// <code>
        /// typeof(int) -> "System.Int32"
        /// typeof(List&lt;string&gt;) -> "System.Collections.Generic.List&lt;System.String&gt;"
        /// typeof(Dictionary&lt;string, object&gt;[]) -> "System.Collections.Generic.Dictionary&lt;System.String, System.Object&gt;[]"
        /// </code>
        /// </example>
        /// </summary>
        /// <param name="type">The type to get the simplified name for.</param>
        /// <returns>A simplified type name string.</returns>
        public string GetSimplifiedTypeName(Type type)
        {
            if (typeToNameLock == null)
            {
                if (typeToName.TryGetValue(type, out string typeName)) return typeName;
                return LockedGetSimplifiedTypeName(type);
            }

            using (var lockHandle = typeToNameLock.LockReadOnly())
            {
                if (typeToName.TryGetValue(type, out string typeName)) return typeName;

                lockHandle.UpgradeToWriteMode();

                return LockedGetSimplifiedTypeName(type);
            }
        }

        /// <summary>
        /// Resolves a <see cref="Type"/> from its simplified type name string, as created by <see cref="GetSimplifiedTypeName"/>.
        /// It searches all currently loaded assemblies and any assemblies specified in <see cref="SupplementaryAssemblies"/>.
        /// <example>
        /// <code>
        /// "System.Int32" -> typeof(int)
        /// "System.Collections.Generic.List&lt;System.String&gt;" -> typeof(List&lt;string&gt;)
        /// "System.Collections.Generic.Dictionary&lt;System.String, System.Object&gt;[]" -> typeof(Dictionary&lt;string, object&gt;[])
        /// </code>
        /// </example>
        /// </summary>
        /// <param name="typeName">The simplified type name string.</param>
        /// <remarks>
        /// To be safe for names from untrusted sources, names with more than 16384 characters or more than 100 array suffixes, generic
        /// argument lists and nested types altogether are not resolved.
        /// </remarks>
        /// <returns>The resolved <see cref="Type"/> object, or null if the type could not be found.</returns>
        public Type GetTypeFromSimplifiedName(string typeName)
        {
            if (nameToTypeLock == null)
            {
                if (nameToType.TryGetValue(typeName, out Type type)) return type;
                return LockedGetAndCacheType(typeName);
            }

            using (var lockHandle = nameToTypeLock.LockReadOnly())
            {
                if (nameToType.TryGetValue(typeName, out Type type)) return type;

                lockHandle.UpgradeToWriteMode();

                return LockedGetAndCacheType(typeName);
            }
        }

        private static bool IsTooComplex(string typeName)
        {
            if (typeName.Length > MaxNameLength) return true;
            int nesting = 0;
            foreach (char c in typeName)
            {
                // Besides the simplified names, Type.GetType also resolves pointers and references.
                if (c == '[' || c == '<' || c == '+' || c == '*' || c == '&') nesting++;
            }
            return nesting > MaxNameNesting;
        }

        // Of nested names, only the complete name and the simple types are cached. All parts together would need a multiple of its length.
        private Type LockedGetAndCacheType(string typeName)
        {
            if (IsTooComplex(typeName)) return null;
            Type type = LockedGetTypeFromSimplifiedName(typeName);
            LockedCacheType(typeName, type);
            return type;
        }

        private void LockedCacheType(string typeName, Type type)
        {
            if (type != null && nameToType.Count < MaxCachedNames) nameToType[typeName] = type;
        }

        private string LockedGetSimplifiedTypeName(Type type)
        {
            string typeName;
            if (type.IsArray)
            {
                int rank = type.GetArrayRank();
                typeName = LockedGetSimplifiedTypeName(type.GetElementType()) + (rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]");
            }
            else if (type.IsGenericType)
            {
                var genericTypeDefName = type.GetGenericTypeDefinition().FullName;
                var name = genericTypeDefName.Substring(0, genericTypeDefName.IndexOf('`'));
                var args = type.GetGenericArguments().Select(LockedGetSimplifiedTypeName);

                typeName = name + "<" + string.Join(", ", args) + ">";
            }
            else
            {
                typeName = type.FullName;
            }
            typeToName[type] = typeName;
            return typeName;
        }

        private static bool TryGetArraySuffixRank(string typeName, out int rank, out int bracketIndex)
        {
            rank = 0;
            bracketIndex = -1;
            if (typeName.Length < 3 || typeName[typeName.Length - 1] != ']') return false;
            int i = typeName.Length - 2;
            while (i >= 0 && typeName[i] == ',') i--;
            if (i < 1 || typeName[i] != '[') return false;
            bracketIndex = i;
            rank = typeName.Length - 1 - i;
            return true;
        }

        // Splits only at the top level: type arguments can have several type arguments themselves.
        private static List<string> SplitTypeArguments(string arguments)
        {
            var result = new List<string>();
            int depth = 0;
            int start = 0;
            for (int i = 0; i < arguments.Length; i++)
            {
                char c = arguments[i];
                if (c == '<') depth++;
                else if (c == '>') depth--;
                else if (c == ',' && depth == 0 && i + 1 < arguments.Length && arguments[i + 1] == ' ')
                {
                    result.Add(arguments.Substring(start, i - start));
                    start = i + 2;
                }
            }
            result.Add(arguments.Substring(start));
            return result;
        }

        private Type LockedGetTypeFromSimplifiedName(string typeName)
        {
            if (nameToType.TryGetValue(typeName, out Type type)) return type;

            if (TryGetArraySuffixRank(typeName, out int rank, out int bracketIndex))
            {
                // It's an array type ("[]" for single dimensional, "[,]", "[,,]", ... for multi-dimensional)
                var elementType = LockedGetTypeFromSimplifiedName(typeName.Substring(0, bracketIndex));
                // MakeArrayType(1) would create a non-zero-based "T[*]" type, so rank 1 must use MakeArrayType().
                type = elementType == null ? null : rank == 1 ? elementType.MakeArrayType() : elementType.MakeArrayType(rank);
            }
            else if (typeName.Contains("<") && typeName.Contains(">"))
            {
                // It's a generic type                
                int paramListStart = typeName.IndexOf('<') + 1;
                int paramListEnd = typeName.LastIndexOf('>');
                if (paramListEnd <= paramListStart) return null;
                int paramListLength = paramListEnd - paramListStart;
                var genericTypeArgNames = SplitTypeArguments(typeName.Substring(paramListStart, paramListLength));
                var genericTypeArgs = new Type[genericTypeArgNames.Count];
                for (int i = 0; i < genericTypeArgs.Length; i++)
                {
                    genericTypeArgs[i] = LockedGetTypeFromSimplifiedName(genericTypeArgNames[i]);
                    if (genericTypeArgs[i] == null) return null;
                }

                var genericTypeDefName = typeName.Substring(0, typeName.IndexOf('<')) + '`' + genericTypeArgs.Length;

                // Get generic type definition from all loaded assemblies
                var genericTypeDef = GetTypeFromAssemblies(genericTypeDefName, AppDomain.CurrentDomain.GetAssemblies().OrderByDescending(ass => checkedAssemblies.TryGetValue(ass, out var count) ? count.value : 0));
                if (genericTypeDef == null) genericTypeDef = LoadAndGetTypeFromSupplementaryAssemblies(genericTypeDefName);
                
                type = null;
                if (genericTypeDef != null)
                {
                    // Type arguments that violate the generic constraints (e.g. Nullable<String>) make the name invalid.
                    try { type = genericTypeDef.MakeGenericType(genericTypeArgs); }
                    catch (ArgumentException) { }
                }
            }
            else
            {
                // It's a simple type
                type = GetTypeFromAssemblies(typeName, AppDomain.CurrentDomain.GetAssemblies().OrderByDescending(ass => checkedAssemblies.TryGetValue(ass, out var count) ? count.value : 0));
                if (type == null) type = LoadAndGetTypeFromSupplementaryAssemblies(typeName);
                LockedCacheType(typeName, type);
            }

            if (type == null)
            {
                // Could not find type as Simplified, try normal type naming
                try { type = Type.GetType(typeName, false, true); }
                catch (Exception) { type = null; }
            }

            return type;
        }

        private Type GetTypeFromAssembly(string typeName, Assembly assembly)
        {
            Type type = assembly.GetType(typeName, throwOnError: false);

            if (!checkedAssemblies.TryGetValue(assembly, out var count))
            {
                count = new Box<int>(0);
                checkedAssemblies[assembly] = count;
            }
            if (type != null) count.value++;

            return type;
        }

        private Type GetTypeFromAssemblies(string typeName, IEnumerable<Assembly> assemblies)
        {
            foreach (var assembly in assemblies)
            {
                var type = GetTypeFromAssembly(typeName, assembly);
                if (type != null)
                {
                    return type;
                }
            }
            return null;
        }

        private Type LoadAndGetTypeFromSupplementaryAssemblies(string typeName)
        {
            foreach (var assemblyPath in SupplementaryAssemblies)
            {
                try
                {
                    var assembly = Assembly.LoadFrom(assemblyPath);
                    // Skip this assembly if it has been checked before
                    if (checkedAssemblies.ContainsKey(assembly)) continue;

                    var type = GetTypeFromAssembly(typeName, assembly);
                    if (type != null)
                    {
                        return type;
                    }
                }
                catch (Exception e)
                {
                    OptLog.ERROR()?.Build($"Could not load assembly '{assemblyPath}'.", e);
                }
            }

            return null;
        }

        readonly private Dictionary<Type, string> typeToFullName = new Dictionary<Type, string>();
        readonly private Dictionary<Type, string> typeToAssemblyQualifiedName = new Dictionary<Type, string>();

        /// <summary>
        /// Creates the plain CLR full name of a type, without any assembly information.
        /// For generic types this keeps the CLR notation, e.g.
        /// "System.Collections.Generic.List`1[[System.String, System.Private.CoreLib]]".
        /// <example>
        /// <code>
        /// typeof(int) -> "System.Int32"
        /// typeof(Customer) -> "MyApp.Models.Customer"
        /// </code>
        /// </example>
        /// </summary>
        /// <param name="type">The type to get the full name for.</param>
        /// <returns>The full name, or the type's Name if no full name is available.</returns>
        public string GetFullTypeName(Type type)
        {
            if (type == null) return null;

            if (typeToNameLock == null) return LockedGetFullTypeName(type);

            using (var lockHandle = typeToNameLock.LockReadOnly())
            {
                if (typeToFullName.TryGetValue(type, out string typeName)) return typeName;

                lockHandle.UpgradeToWriteMode();

                return LockedGetFullTypeName(type);
            }
        }

        private string LockedGetFullTypeName(Type type)
        {
            if (typeToFullName.TryGetValue(type, out string typeName)) return typeName;

            // FullName is null for open generic parameters, so fall back to the plain name.
            typeName = type.FullName ?? type.Name;
            typeToFullName[type] = typeName;
            return typeName;
        }

        /// <summary>
        /// Creates the assembly qualified name of a type using the short assembly name, which is
        /// the format Newtonsoft.Json writes when TypeNameHandling is enabled.
        /// Version, culture and public key token are stripped, also from generic arguments.
        /// <example>
        /// <code>
        /// typeof(Customer) -> "MyApp.Models.Customer, MyApp"
        /// typeof(List&lt;string&gt;) -> "System.Collections.Generic.List`1[[System.String, System.Private.CoreLib]], System.Private.CoreLib"
        /// </code>
        /// </example>
        /// </summary>
        /// <param name="type">The type to get the assembly qualified name for.</param>
        /// <returns>The assembly qualified name using the short assembly name.</returns>
        public string GetAssemblyQualifiedTypeName(Type type)
        {
            if (type == null) return null;

            if (typeToNameLock == null) return LockedGetAssemblyQualifiedTypeName(type);

            using (var lockHandle = typeToNameLock.LockReadOnly())
            {
                if (typeToAssemblyQualifiedName.TryGetValue(type, out string typeName)) return typeName;

                lockHandle.UpgradeToWriteMode();

                return LockedGetAssemblyQualifiedTypeName(type);
            }
        }

        private string LockedGetAssemblyQualifiedTypeName(Type type)
        {
            if (typeToAssemblyQualifiedName.TryGetValue(type, out string typeName)) return typeName;

            typeName = BuildAssemblyQualifiedTypeName(type);
            typeToAssemblyQualifiedName[type] = typeName;
            return typeName;
        }

        /// <summary>
        /// Builds "Namespace.Type, Assembly" and recurses into generic arguments, so that the
        /// nested generic arguments are shortened the same way Newtonsoft.Json does it.
        /// </summary>
        private static string BuildAssemblyQualifiedTypeName(Type type)
        {
            string assemblyName = type.Assembly.GetName().Name;

            if (type.IsArray)
            {
                // Arrays keep their suffix, but the element type has to be shortened as well.
                var elementName = BuildAssemblyQualifiedTypeName(type.GetElementType());
                int elementAssemblySeparator = elementName.LastIndexOf(", ", StringComparison.Ordinal);
                if (elementAssemblySeparator > 0) elementName = elementName.Substring(0, elementAssemblySeparator);

                int rank = type.GetArrayRank();
                string suffix = rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]";
                return elementName + suffix + ", " + assemblyName;
            }

            if (!type.IsGenericType || type.IsGenericTypeDefinition)
            {
                return (type.FullName ?? type.Name) + ", " + assemblyName;
            }

            var genericDefName = type.GetGenericTypeDefinition().FullName;
            var builder = new StringBuilder(genericDefName).Append('[');
            var args = type.GetGenericArguments();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) builder.Append(',');
                builder.Append('[').Append(BuildAssemblyQualifiedTypeName(args[i])).Append(']');
            }
            builder.Append(']').Append(", ").Append(assemblyName);
            return builder.ToString();
        }

    }
}


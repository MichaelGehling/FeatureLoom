using FeatureLoom.Helpers;
using System;
using System.Linq;
using System.Linq.Expressions;

namespace FeatureLoom.Extensions;

/// <summary>
/// Extension methods for <see cref="Type"/> and <see cref="TypeCode"/> (generic/interface inspection, numeric classification, naming).
/// </summary>
public static class TypeExtensions
{
    /// <summary>
    /// Returns a simplified, human readable type name (see <see cref="TypeNameHelper.GetSimplifiedTypeName(Type)"/>), using the shared <see cref="TypeNameHelper"/> instance.
    /// </summary>
    /// <param name="type">The type to get the name for.</param>
    /// <returns>The simplified type name.</returns>
    public static string GetSimplifiedTypeName(this Type type) => TypeNameHelper.Shared.GetSimplifiedTypeName(type);

    /// <summary>
    /// Returns true if a variable of the given type can be null: reference types (including interfaces) and <see cref="Nullable{T}"/> types.
    /// </summary>
    /// <param name="type">The type to check. Must not be null.</param>
    /// <returns>true for reference types and <see cref="Nullable{T}"/>; false for non-nullable value types.</returns>
    public static bool IsNullable(this Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

    /// <summary>
    /// Returns false for types that can never be used as a generic type argument: pointers (e.g. <c>void*</c>),
    /// byrefs, ref structs (e.g. <c>Span&lt;T&gt;</c>, <see cref="TypedReference"/>), <see cref="void"/> and types containing open generic parameters.
    /// </summary>
    /// <param name="type">The type to check. Null returns false.</param>
    /// <returns>true if the type can be used as a generic type argument; otherwise false.</returns>
    public static bool CanBeGenericArgument(this Type type)
    {
        if (type == null || type.IsPointer || type.IsByRef || type == typeof(void) || type.ContainsGenericParameters) return false;
#if NETSTANDARD2_0
        if (type.IsValueType && type.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute")) return false;
        // On .NET Framework these runtime ref-like types are not marked with IsByRefLikeAttribute (ArgIterator is not part of netstandard2.0).
        if (type == typeof(TypedReference) || type == typeof(RuntimeArgumentHandle) || type.FullName == "System.ArgIterator") return false;
#else
        if (type.IsByRefLike) return false;
#endif
        return true;
    }

    /// <summary>
    /// Checks if the type is a constructed form of the given generic interface definition or implements one.
    /// </summary>
    /// <param name="typeToCheck">The type to check.</param>
    /// <param name="genericInterfaceType">The generic type definition, e.g. <c>typeof(IEnumerable&lt;&gt;)</c>.</param>
    /// <returns>true if <paramref name="typeToCheck"/> is or implements any constructed version of <paramref name="genericInterfaceType"/>.</returns>
    public static bool ImplementsGenericInterface(this Type typeToCheck, Type genericInterfaceType)
    {
        if (typeToCheck.IsGenericType && typeToCheck.GetGenericTypeDefinition() == genericInterfaceType) return true;
        return typeToCheck.GetInterfaces().Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == genericInterfaceType);
    }

    /// <summary>
    /// Checks if the type is the given (non-generic or closed generic) interface or implements it.
    /// </summary>
    /// <param name="typeToCheck">The type to check.</param>
    /// <param name="interfaceType">The interface type. For generic interface definitions use <see cref="ImplementsGenericInterface(Type, Type)"/>.</param>
    /// <returns>true if <paramref name="typeToCheck"/> equals or implements <paramref name="interfaceType"/>.</returns>
    public static bool ImplementsInterface(this Type typeToCheck, Type interfaceType)
    {
        if (typeToCheck == interfaceType) return true;
        return typeToCheck.GetInterfaces().Any(x => x == interfaceType);
    }

    /// <summary>
    /// Returns the first generic type argument of the given generic interface, if the type is or implements it.
    /// </summary>
    /// <remarks>If the type implements multiple constructed versions of the interface, the first one returned by <see cref="Type.GetInterfaces"/> is used.</remarks>
    /// <param name="typeToCheck">The type to inspect.</param>
    /// <param name="genericInterfaceType">The generic type definition, e.g. <c>typeof(IEnumerable&lt;&gt;)</c>.</param>
    /// <returns>The first type argument, or null if the interface is not implemented.</returns>
    public static Type GetFirstTypeParamOfGenericInterface(this Type typeToCheck, Type genericInterfaceType)
    {
        if (typeToCheck.IsGenericType && typeToCheck.GetGenericTypeDefinition() == genericInterfaceType)
        {
            return typeToCheck.GetGenericArguments()[0];
        }

        foreach (var type in typeToCheck.GetInterfaces())
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericInterfaceType)
            {
                return type.GetGenericArguments()[0];
            }
        }
        return null;
    }

    /// <summary>
    /// Returns all generic type arguments of the given generic interface, if the type is or implements it.
    /// </summary>
    /// <remarks>If the type implements multiple constructed versions of the interface, the first one returned by <see cref="Type.GetInterfaces"/> is used.</remarks>
    /// <param name="typeToCheck">The type to inspect.</param>
    /// <param name="genericInterfaceType">The generic type definition, e.g. <c>typeof(IDictionary&lt;,&gt;)</c>.</param>
    /// <returns>The type arguments, or null if the interface is not implemented.</returns>
    public static Type[] GetAllTypeParamsOfGenericInterface(this Type typeToCheck, Type genericInterfaceType)
    {
        if (typeToCheck.IsGenericType && typeToCheck.GetGenericTypeDefinition() == genericInterfaceType)
        {
            return typeToCheck.GetGenericArguments();
        }

        foreach (var type in typeToCheck.GetInterfaces())
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericInterfaceType)
            {
                return type.GetGenericArguments();
            }
        }
        return null;
    }

    /// <summary>
    /// Tries to get the single generic type argument of the given generic interface, if the type is or implements it.
    /// </summary>
    /// <param name="typeToCheck">The type to inspect.</param>
    /// <param name="genericInterfaceType">The generic type definition, e.g. <c>typeof(IEnumerable&lt;&gt;)</c>.</param>
    /// <param name="param1">The type argument, or null on failure.</param>
    /// <returns>true if the interface is implemented and has at least one type argument (only the first is returned); otherwise false.</returns>
    public static bool TryGetTypeParamsOfGenericInterface(this Type typeToCheck, Type genericInterfaceType, out Type param1)
    {
        param1 = null;
        if (typeToCheck.IsGenericType && typeToCheck.GetGenericTypeDefinition() == genericInterfaceType)
        {
            return typeToCheck.GetGenericArguments().TryElementsOut(out param1);
        }

        foreach (var type in typeToCheck.GetInterfaces())
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericInterfaceType)
            {
                return type.GetGenericArguments().TryElementsOut(out param1);
            }
        }
        return false;
    }

    /// <summary>
    /// Tries to get the two generic type arguments of the given generic interface, if the type is or implements it.
    /// </summary>
    /// <param name="typeToCheck">The type to inspect.</param>
    /// <param name="genericInterfaceType">The generic type definition, e.g. <c>typeof(IDictionary&lt;,&gt;)</c>.</param>
    /// <param name="param1">The first type argument, or null on failure.</param>
    /// <param name="param2">The second type argument, or null on failure.</param>
    /// <returns>true if the interface is implemented and has at least two type arguments (only the first two are returned); otherwise false.</returns>
    public static bool TryGetTypeParamsOfGenericInterface(this Type typeToCheck, Type genericInterfaceType, out Type param1, out Type param2)
    {
        param1 = null; 
        param2 = null;

        if (typeToCheck.IsGenericType && typeToCheck.GetGenericTypeDefinition() == genericInterfaceType)
        {
            return typeToCheck.GetGenericArguments().TryElementsOut(out param1, out param2);
        }

        foreach (var type in typeToCheck.GetInterfaces())
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericInterfaceType)
            {
                return type.GetGenericArguments().TryElementsOut(out param1, out param2);
            }
        }
        return false;
    }

    /// <summary>
    /// Tries to get the three generic type arguments of the given generic interface, if the type is or implements it.
    /// </summary>
    /// <param name="typeToCheck">The type to inspect.</param>
    /// <param name="genericInterfaceType">The generic type definition.</param>
    /// <param name="param1">The first type argument, or null on failure.</param>
    /// <param name="param2">The second type argument, or null on failure.</param>
    /// <param name="param3">The third type argument, or null on failure.</param>
    /// <returns>true if the interface is implemented and has at least three type arguments (only the first three are returned); otherwise false.</returns>
    public static bool TryGetTypeParamsOfGenericInterface(this Type typeToCheck, Type genericInterfaceType, out Type param1, out Type param2, out Type param3)
    {
        param1 = null;
        param2 = null;
        param3 = null;

        if (typeToCheck.IsGenericType && typeToCheck.GetGenericTypeDefinition() == genericInterfaceType)
        {
            return typeToCheck.GetGenericArguments().TryElementsOut(out param1, out param2, out param3);
        }

        foreach (var type in typeToCheck.GetInterfaces())
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericInterfaceType)
            {
                return type.GetGenericArguments().TryElementsOut(out param1, out param2, out param3);
            }
        }
        return false;
    }

    /// <summary>
    /// Checks if the type is, derives from or (for interface definitions) implements a constructed version of the given generic type definition.
    /// </summary>
    /// <param name="typeToCheck">The type to check. Null returns false.</param>
    /// <param name="genericType">A generic type definition (class, struct or interface), e.g. <c>typeof(List&lt;&gt;)</c>.</param>
    /// <returns>true if a matching generic type was found in the type hierarchy.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="genericType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="genericType"/> is not a generic type definition.</exception>
    public static bool IsOfGenericType(this Type typeToCheck, Type genericType)
    {
        return typeToCheck.IsOfGenericType(genericType, out Type _);
    }

    /// <summary>
    /// Checks if the type is, derives from or (for interface definitions) implements a constructed version of the given generic type definition
    /// and returns the matching constructed type.
    /// </summary>
    /// <param name="typeToCheck">The type to check. Null returns false.</param>
    /// <param name="genericType">A generic type definition (class, struct or interface), e.g. <c>typeof(List&lt;&gt;)</c>.</param>
    /// <param name="concreteGenericType">The matching constructed type (e.g. <c>List&lt;int&gt;</c>), or null if not found.</param>
    /// <returns>true if a matching generic type was found in the type hierarchy.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="genericType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="genericType"/> is not a generic type definition.</exception>
    public static bool IsOfGenericType(this Type typeToCheck, Type genericType, out Type concreteGenericType)
    {
        if (genericType == null)
            throw new ArgumentNullException(nameof(genericType));

        if (!genericType.IsGenericTypeDefinition)
            throw new ArgumentException("The definition needs to be a GenericTypeDefinition", nameof(genericType));

        while (true)
        {
            concreteGenericType = null;

            if (typeToCheck == null || typeToCheck == typeof(object))
                return false;

            if (typeToCheck == genericType)
            {
                concreteGenericType = typeToCheck;
                return true;
            }

            if ((typeToCheck.IsGenericType ? typeToCheck.GetGenericTypeDefinition() : typeToCheck) == genericType)
            {
                concreteGenericType = typeToCheck;
                return true;
            }

            if (genericType.IsInterface)
            {
                foreach (var i in typeToCheck.GetInterfaces())
                {
                    if (i.IsOfGenericType(genericType, out concreteGenericType))
                    {
                        return true;
                    }
                }
            }

            typeToCheck = typeToCheck.BaseType;
        }
    }

    /// <summary>
    /// Checks if a value of <paramref name="fromType"/> can be assigned to a variable of <paramref name="toType"/> (inverse of <see cref="Type.IsAssignableFrom(Type)"/>).
    /// </summary>
    /// <remarks>On .NET 5+ the instance method <c>Type.IsAssignableTo</c> takes precedence over this extension when called with instance syntax.</remarks>
    /// <param name="fromType">The source type.</param>
    /// <param name="toType">The target type. Must not be null.</param>
    /// <returns>true if assignable; otherwise false (also if <paramref name="fromType"/> is null).</returns>
    public static bool IsAssignableTo(this Type fromType, Type toType)
    {
        return toType.IsAssignableFrom(fromType);
    }

    /// <summary>
    /// Checks if the type is a primitive numeric type (all integer types, <see cref="float"/>, <see cref="double"/> and <see cref="decimal"/>).
    /// </summary>
    /// <remarks>
    /// Based on <see cref="Type.GetTypeCode(Type)"/>: enums are classified by their underlying type (so they count as numeric),
    /// <see cref="Nullable{T}"/>, <see cref="char"/>, <see cref="bool"/> and <c>nint</c>/<c>nuint</c> do not. Null returns false.
    /// </remarks>
    /// <param name="type">The type to check.</param>
    /// <returns>true if the type is numeric.</returns>
    public static bool IsNumericType(this Type type)
    {
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Byte or
            TypeCode.SByte or
            TypeCode.Int16 or
            TypeCode.UInt16 or
            TypeCode.Int32 or
            TypeCode.UInt32 or
            TypeCode.Int64 or
            TypeCode.UInt64 or
            TypeCode.Single or
            TypeCode.Double or
            TypeCode.Decimal => true,
            _ => false
        };
    }

    /// <summary>
    /// Checks if the type is a primitive integer type (<see cref="byte"/>, <see cref="sbyte"/>, <see cref="short"/>, <see cref="ushort"/>,
    /// <see cref="int"/>, <see cref="uint"/>, <see cref="long"/>, <see cref="ulong"/>).
    /// </summary>
    /// <remarks>Same classification rules as <see cref="IsNumericType(Type)"/> (enums count by underlying type; nullable types do not).</remarks>
    /// <param name="type">The type to check.</param>
    /// <returns>true if the type is an integer type.</returns>
    public static bool IsIntegerType(this Type type)
    {
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Byte or
            TypeCode.SByte or
            TypeCode.Int16 or
            TypeCode.UInt16 or
            TypeCode.Int32 or
            TypeCode.UInt32 or
            TypeCode.Int64 or
            TypeCode.UInt64 => true,
            _ => false
        };
    }

    /// <summary>
    /// Checks if the type is a signed primitive integer type (<see cref="sbyte"/>, <see cref="short"/>, <see cref="int"/>, <see cref="long"/>).
    /// </summary>
    /// <remarks>Same classification rules as <see cref="IsNumericType(Type)"/> (enums count by underlying type; nullable types do not).</remarks>
    /// <param name="type">The type to check.</param>
    /// <returns>true if the type is a signed integer type.</returns>
    public static bool IsSignedIntegerType(this Type type)
    {
        return Type.GetTypeCode(type) switch
        {
            TypeCode.SByte or
            TypeCode.Int16 or
            TypeCode.Int32 or
            TypeCode.Int64 => true,
            _ => false
        };
    }

    /// <summary>
    /// Checks if the type is an unsigned primitive integer type (<see cref="byte"/>, <see cref="ushort"/>, <see cref="uint"/>, <see cref="ulong"/>).
    /// </summary>
    /// <remarks>Same classification rules as <see cref="IsNumericType(Type)"/> (enums count by underlying type; nullable types do not).</remarks>
    /// <param name="type">The type to check.</param>
    /// <returns>true if the type is an unsigned integer type.</returns>
    public static bool IsUnsignedIntegerType(this Type type)
    {
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Byte or
            TypeCode.UInt16 or
            TypeCode.UInt32 or
            TypeCode.UInt64 => true,
            _ => false
        };
    }

    /// <summary>
    /// Checks if the type is a primitive non-integer numeric type (<see cref="float"/>, <see cref="double"/>, <see cref="decimal"/>).
    /// </summary>
    /// <remarks>Same classification rules as <see cref="IsNumericType(Type)"/> (nullable types do not count).</remarks>
    /// <param name="type">The type to check.</param>
    /// <returns>true if the type is a floating point or decimal type.</returns>
    public static bool IsDecimalType(this Type type)
    {
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Single or
            TypeCode.Double or
            TypeCode.Decimal => true,
            _ => false
        };
    }

    private static readonly Type[] TypeCodeToType = new Type[19]
    {
        null,                 // 0  Empty
        typeof(object),       // 1  Object
        typeof(DBNull),       // 2  DBNull
        typeof(bool),         // 3  Boolean
        typeof(char),         // 4  Char
        typeof(sbyte),        // 5  SByte
        typeof(byte),         // 6  Byte
        typeof(short),        // 7  Int16
        typeof(ushort),       // 8  UInt16
        typeof(int),          // 9  Int32
        typeof(uint),         // 10 UInt32
        typeof(long),         // 11 Int64
        typeof(ulong),        // 12 UInt64
        typeof(float),        // 13 Single
        typeof(double),       // 14 Double
        typeof(decimal),      // 15 Decimal
        typeof(DateTime),     // 16 DateTime
        null,                 // 17 (unused)
        typeof(string)        // 18 String
    };

    /// <summary>
    /// Returns the type corresponding to a <see cref="TypeCode"/>.
    /// </summary>
    /// <param name="code">The type code.</param>
    /// <returns>The corresponding type (<see cref="TypeCode.Object"/> returns <see cref="object"/>); null for <see cref="TypeCode.Empty"/> and undefined values.</returns>
    public static Type GetTypeFromTypeCode(this TypeCode code)
    {
        int i = (int)code;
        return (i >= 0 && i < TypeCodeToType.Length) ? TypeCodeToType[i] : null;
    }

}
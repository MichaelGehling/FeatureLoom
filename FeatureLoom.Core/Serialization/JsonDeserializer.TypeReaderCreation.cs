using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using FeatureLoom.Logging;
using FeatureLoom.Serialization;
using FeatureLoom.Synchronization;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters;
using System.Text;
using System.Xml.Linq;
using static FeatureLoom.Serialization.JsonDeserializer;
using static FeatureLoom.Serialization.JsonSerializer;

namespace FeatureLoom.Serialization;

public sealed partial class JsonDeserializer
{
    Dictionary<Type, CachedTypeReader> typeReaderCache = new();
    readonly Dictionary<(Type, RecursiveReadSettings), CachedTypeReader> recursiveTypeReaderCache = new();
    readonly Dictionary<(Type, BaseTypeSettings, RecursiveReadSettings), CachedTypeReader> localRecursiveTypeReaderCache = new();
    readonly Dictionary<(RecursiveReadSettings, RecursiveReadSettings), RecursiveReadSettings> recursiveSettingsMergeCache = new();
    RecursiveReadSettings ambientRecursiveSettings;
    // Value carries the owned key bytes, so a lookup with a buffer view can continue with a stable copy of the name.
    Dictionary<ByteSegment, (ByteSegment name, Type type, bool allowed, CachedTypeReader reader)> proposedTypeReaderCache = new();
    // Custom type names (escaped bytes, incl. case variants) -> type. Needed inside recursive scopes,
    // where proposedTypeReaderCache is bypassed because its readers carry no recursive settings.
    readonly Dictionary<ByteSegment, Type> customTypeNameTypes = new();
    readonly Dictionary<Type, bool> forbiddenTypeCache = new();

    private BaseTypeSettings GetElementSettings(Type elementType, BaseTypeSettings containerSettings)
    {
        if (containerSettings?.elementSettingsType != elementType) return null;
        return containerSettings.elementSettings;
    }

    private sealed class PreparedMappingOptionValueGroup
    {
        internal readonly Func<object> ReadValue;
        internal readonly PreparedMappingOptionValueChecker[] checkers;

        internal PreparedMappingOptionValueGroup(Func<object> readValue, PreparedMappingOptionValueChecker[] checkers)
        {
            ReadValue = readValue;
            this.checkers = checkers;
        }
    }

    private CachedTypeReader GetCachedTypeReaderForElement(Type elementType, BaseTypeSettings containerSettings) =>
        GetCachedTypeReader(elementType, GetElementSettings(elementType, containerSettings));

    private RecursiveReadSettings LayerRecursiveSettings(RecursiveReadSettings outer, RecursiveReadSettings inner)
    {
        if (inner == null) return outer;
        if (outer == null) return inner;
        var key = (outer, inner);
        if (recursiveSettingsMergeCache.TryGetValue(key, out var cached)) return cached;
        var merged = inner.MergeOnto(outer);
        if (merged.HasSameValues(inner)) merged = inner;
        recursiveSettingsMergeCache[key] = merged;
        return merged;
    }

    CachedTypeReader CreateCachedTypeReader(Type itemType, BaseTypeSettings typeSettings = null)
    {
        bool overriddenTypeSettings = typeSettings != null;
        BaseTypeSettings localSettings = typeSettings;
        bool genericTypeSettings = false;
        // Exact type, then generic definition; combined with type-own configuration depending on the mode.
        settings.TryGetTypeSettings(itemType, out BaseTypeSettings generalSettings, out bool fromGenericDefinition);
        if (overriddenTypeSettings)
        {
            if (generalSettings != null) typeSettings = typeSettings.MergeOnto(generalSettings);
        }
        else
        {
            typeSettings = generalSettings;
            genericTypeSettings = fromGenericDefinition;
        }
        bool hasExplicitTypeSettings = typeSettings != null;
        var recursiveSettings = LayerRecursiveSettings(ambientRecursiveSettings, generalSettings?.recursiveSettings);
        if (overriddenTypeSettings &&
            localSettings?.recursiveSettings != null &&
            localSettings.recursiveSettings != ambientRecursiveSettings &&
            localSettings.recursiveSettings != generalSettings?.recursiveSettings)
        {
            recursiveSettings = LayerRecursiveSettings(recursiveSettings, localSettings?.recursiveSettings);
        }
        if (recursiveSettings != null) typeSettings = recursiveSettings.ApplyBelow(typeSettings);

        if (!overriddenTypeSettings && recursiveSettings != null &&
            recursiveTypeReaderCache.TryGetValue((itemType, recursiveSettings), out var recursiveCachedReader))
        {
            return recursiveCachedReader;
        }
        if (overriddenTypeSettings && recursiveSettings != null &&
            localRecursiveTypeReaderCache.TryGetValue((itemType, localSettings, recursiveSettings), out recursiveCachedReader))
        {
            return recursiveCachedReader;
        }

        // We check if the type is forbidden for deserialization before we check for type mappings,
        // because even if a type is mapped to a different type,
        // it should not be allowed if it is in the forbidden types,
        // unless there are specific type settings for this type that allow it.
        if ((!hasExplicitTypeSettings || genericTypeSettings) && IsForbiddenType(itemType))
        {
            throw new Exception($"Type {TypeNameHelper.Shared.GetSimplifiedTypeName(itemType)} is forbidden for deserialization.");
        }
        if (settings.typeWhitelistMode == Settings.TypeWhitelistMode.ForAllNonIntrinsicTypes && !IsWhitelistedType(itemType))
        {
            throw new Exception($"Type {TypeNameHelper.Shared.GetSimplifiedTypeName(itemType)} is not whitelisted for deserialization.");
        }

        // Apply type mapping if configured for this type (and not already overridden by specific type settings for this type)
        if (typeSettings?.mappedType != null)
        {
            var mappedType = typeSettings.mappedType.Value.type;
            if (mappedType.IsGenericTypeDefinition)
            {
                mappedType = mappedType.MakeGenericType(itemType.GenericTypeArguments);
            }
            // The self-mapping check must happen after constructing the generic type, otherwise
            // Mapped<> -> Mapped<> would recurse endlessly (C63).
            if (mappedType != itemType)
            {
                var mappedTypeSettings = typeSettings.mappedType.Value.typeSettings;
                // The mapped reader replaces the reader of itemType, so an explicit proposed-type decision for
                // itemType (type or member level) must still apply, unless the mapping's own settings decide.
                mappedTypeSettings = BaseTypeSettings.WithApplyProposedTypesFallback(mappedTypeSettings, typeSettings.applyProposedTypes);
                CachedTypeReader mappedTypeReader = CreateCachedTypeReader(mappedType, mappedTypeSettings);
                if (!overriddenTypeSettings) typeReaderCache[itemType] = mappedTypeReader;
                return mappedTypeReader;
            }
        }

        if (typeSettings?.suppressCustomTypeReader != true &&
            typeSettings?.customTypeReader is OpenGenericTypeReaderDefinition openGenericReader)
        {
            typeSettings = typeSettings.CopyWithCustomTypeReader(openGenericReader.CreateDefinition(itemType).PrepareReader(preparationApi));
        }

        var previousRecursiveSettings = ambientRecursiveSettings;
        ambientRecursiveSettings = recursiveSettings;
        try
        {
            return new CachedTypeReader(new TypeReaderPreInitializer(this, itemType, typeSettings), (cachedTypeReader) =>
            {
                if (!overriddenTypeSettings)
                {
                    if (recursiveSettings == null) typeReaderCache[itemType] = cachedTypeReader;
                    else recursiveTypeReaderCache[(itemType, recursiveSettings)] = cachedTypeReader;
                }
                else if (recursiveSettings != null)
                {
                    localRecursiveTypeReaderCache[(itemType, localSettings, recursiveSettings)] = cachedTypeReader;
                }

            if (typeSettings?.suppressCustomTypeReader != true && typeSettings?.customTypeReader != null)
            {
                return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateCustomTypeReader), itemType.ToSingleEntryArray(), typeSettings);
            }

            if (itemType.IsArray) return CreateArrayTypeReader(itemType, cachedTypeReader);
            else if (itemType == typeof(string))
            {
                // Scoped override (e.g. element settings); otherwise the global flag is checked at read time.
                if (typeSettings?.member_useStringCache == null) return TypeReaderInitializer.Create(this, ReadStringValueOrNull, null, false, typeSettings);
                if (typeSettings.member_useStringCache.Value) return TypeReaderInitializer.Create(this, ReadStringValueOrNull_WithStringCache, null, false, typeSettings);
                return TypeReaderInitializer.Create(this, ReadStringValueOrNull_WithoutStringCache, null, false, typeSettings);
            }
            else if (itemType == typeof(long)) return TypeReaderInitializer.Create(this, ReadLongValue, null, false, typeSettings);
            else if (itemType == typeof(long?)) return TypeReaderInitializer.Create(this, ReadNullableLongValue, null, false, typeSettings);
            else if (itemType == typeof(int)) return TypeReaderInitializer.Create(this, ReadIntValue, null, false, typeSettings);
            else if (itemType == typeof(int?)) return TypeReaderInitializer.Create(this, ReadNullableIntValue, null, false, typeSettings);
            else if (itemType == typeof(short)) return TypeReaderInitializer.Create(this, ReadShortValue, null, false, typeSettings);
            else if (itemType == typeof(short?)) return TypeReaderInitializer.Create(this, ReadNullableShortValue, null, false, typeSettings);
            else if (itemType == typeof(sbyte)) return TypeReaderInitializer.Create(this, ReadSbyteValue, null, false, typeSettings);
            else if (itemType == typeof(sbyte?)) return TypeReaderInitializer.Create(this, ReadNullableSbyteValue, null, false, typeSettings);
            else if (itemType == typeof(ulong)) return TypeReaderInitializer.Create(this, ReadUlongValue, null, false, typeSettings);
            else if (itemType == typeof(ulong?)) return TypeReaderInitializer.Create(this, ReadNullableUlongValue, null, false, typeSettings);
            else if (itemType == typeof(uint)) return TypeReaderInitializer.Create(this, ReadUintValue, null, false, typeSettings);
            else if (itemType == typeof(uint?)) return TypeReaderInitializer.Create(this, ReadNullableUintValue, null, false, typeSettings);
            else if (itemType == typeof(ushort)) return TypeReaderInitializer.Create(this, ReadUshortValue, null, false, typeSettings);
            else if (itemType == typeof(ushort?)) return TypeReaderInitializer.Create(this, ReadNullableUshortValue, null, false, typeSettings);
            else if (itemType == typeof(byte)) return TypeReaderInitializer.Create(this, ReadByteValue, null, false, typeSettings);
            else if (itemType == typeof(byte?)) return TypeReaderInitializer.Create(this, ReadNullableByteValue, null, false, typeSettings);
            else if (itemType == typeof(double)) return TypeReaderInitializer.Create(this, ReadDoubleValue, null, false, typeSettings);
            else if (itemType == typeof(double?)) return TypeReaderInitializer.Create(this, ReadNullableDoubleValue, null, false, typeSettings);
            else if (itemType == typeof(float)) return TypeReaderInitializer.Create(this, ReadFloatValue, null, false, typeSettings);
            else if (itemType == typeof(float?)) return TypeReaderInitializer.Create(this, ReadNullableFloatValue, null, false, typeSettings);
            else if (itemType == typeof(decimal)) return TypeReaderInitializer.Create(this, ReadDecimalValue, null, false, typeSettings);
            else if (itemType == typeof(decimal?)) return TypeReaderInitializer.Create(this, ReadNullableDecimalValue, null, false, typeSettings);
            else if (itemType == typeof(bool)) return TypeReaderInitializer.Create(this, ReadBoolValue, null, false, typeSettings);
            else if (itemType == typeof(bool?)) return TypeReaderInitializer.Create(this, ReadNullableBoolValue, null, false, typeSettings);
            else if (itemType == typeof(char)) return TypeReaderInitializer.Create(this, ReadCharValue, null, false, typeSettings);
            else if (itemType == typeof(char?)) return TypeReaderInitializer.Create(this, ReadNullableCharValue, null, false, typeSettings);
            else if (itemType == typeof(DateTime)) return TypeReaderInitializer.Create(this, ReadDateTimeValue, null, false, typeSettings);
            else if (itemType == typeof(DateTime?)) return TypeReaderInitializer.Create(this, ReadNullableDateTimeValue, null, false, typeSettings);
            else if (itemType == typeof(DateTimeOffset)) return TypeReaderInitializer.Create(this, ReadDateTimeOffsetValue, null, false, typeSettings);
            else if (itemType == typeof(DateTimeOffset?)) return TypeReaderInitializer.Create(this, ReadNullableDateTimeOffsetValue, null, false, typeSettings);
            else if (itemType == typeof(TimeSpan)) return TypeReaderInitializer.Create(this, ReadTimeSpanValue, null, false, typeSettings);
            else if (itemType == typeof(TimeSpan?)) return TypeReaderInitializer.Create(this, ReadNullableTimeSpanValue, null, false, typeSettings);
#if NET6_0_OR_GREATER
            else if (itemType == typeof(DateOnly)) return TypeReaderInitializer.Create(this, ReadDateOnlyValue, null, false, typeSettings);
            else if (itemType == typeof(DateOnly?)) return TypeReaderInitializer.Create(this, ReadNullableDateOnlyValue, null, false, typeSettings);
            else if (itemType == typeof(TimeOnly)) return TypeReaderInitializer.Create(this, ReadTimeOnlyValue, null, false, typeSettings);
            else if (itemType == typeof(TimeOnly?)) return TypeReaderInitializer.Create(this, ReadNullableTimeOnlyValue, null, false, typeSettings);
#endif
            else if (itemType == typeof(Guid)) return TypeReaderInitializer.Create(this, ReadGuidValue, null, false, typeSettings);
            else if (itemType == typeof(Guid?)) return TypeReaderInitializer.Create(this, ReadNullableGuidValue, null, false, typeSettings);
            else if (itemType == typeof(JsonFragment)) return TypeReaderInitializer.Create(this, ReadJsonFragmentValue, null, false, typeSettings);
            else if (itemType == typeof(JsonFragment?)) return TypeReaderInitializer.Create(this, ReadNullableJsonFragmentValue, null, false, typeSettings);
            else if (itemType == typeof(IntPtr)) return TypeReaderInitializer.Create(this, ReadIntPtrValue, null, false, typeSettings);
            else if (itemType == typeof(UIntPtr)) return TypeReaderInitializer.Create(this, ReadUIntPtrValue, null, false, typeSettings);
            else if (itemType == typeof(Uri)) return TypeReaderInitializer.Create(this, () => { var s = ReadStringValueOrNull(); return s == null ? null : new Uri(s); }, null, false, typeSettings);
            else if (itemType == typeof(ByteSegment)) return CreateByteSegmentTypeReader(cachedTypeReader);
            else if (itemType == typeof(ByteSegment?)) return CreateNullableByteSegmentTypeReader(cachedTypeReader);
            else if (itemType == typeof(ArraySegment<byte>)) return CreateByteArraySegmentTypeReader(cachedTypeReader);
            else if (itemType == typeof(ArraySegment<byte>?)) return CreateNullableByteArraySegmentTypeReader(cachedTypeReader);
            else if (itemType == typeof(TextSegment)) return CreateTextSegmentTypeReader(cachedTypeReader);
            else if (itemType == typeof(TextSegment?)) return CreateNullableTextSegmentTypeReader(cachedTypeReader);
            else if (itemType.IsEnum || (Nullable.GetUnderlyingType(itemType)?.IsEnum ?? false))
            {
                if (!itemType.IsNullable()) return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateEnumReader), [ itemType ], typeSettings);
                else return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateNullableEnumReader), [ Nullable.GetUnderlyingType(itemType) ], typeSettings);
            }
            else if (Nullable.GetUnderlyingType(itemType) is Type underlyingType)
            {
                return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateNullableStructReader), [ underlyingType ], typeSettings);
            }
            else if (itemType == typeof(object)) return CreateUnknownObjectReader(typeSettings);
            else if (TryCreateDictionaryTypeReader(itemType, cachedTypeReader, out TypeReaderInitializer initializer)) return initializer;
            else if (TryCreateEnumerableTypeReader(itemType, cachedTypeReader, out initializer)) return initializer;
                else return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { itemType }, true, cachedTypeReader);
            });
        }
        finally
        {
            ambientRecursiveSettings = previousRecursiveSettings;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsForbiddenType(Type itemType)
    {
        if (forbiddenTypeCache.TryGetValue(itemType, out bool cached)) return cached;

        bool forbidden = false;

        // 1) direct match
        if (settings.forbiddenTypes.Contains(itemType))
        {
            forbidden = true;
        }
        // 2) generic definition match (e.g. Task<int> vs Task<>)
        else if (itemType.IsGenericType && settings.forbiddenTypes.Contains(itemType.GetGenericTypeDefinition()))
        {
            forbidden = true;
        }
        // 3) delegate family (covers Func<...>, Action<...>, custom delegates)
        else if (settings.forbiddenTypes.Contains(typeof(Delegate)) && typeof(Delegate).IsAssignableFrom(itemType))
        {
            forbidden = true;
        }
        // 4) expression family
        else if (settings.forbiddenTypes.Contains(typeof(System.Linq.Expressions.Expression)) &&
                 typeof(System.Linq.Expressions.Expression).IsAssignableFrom(itemType))
        {
            forbidden = true;
        }
        else
        {
            // 5) base/interface fallback
            for (Type t = itemType.BaseType; t != null && !forbidden; t = t.BaseType)
            {
                if (settings.forbiddenTypes.Contains(t)) forbidden = true;
            }

            if (!forbidden)
            {
                foreach (var i in itemType.GetInterfaces())
                {
                    if (settings.forbiddenTypes.Contains(i) ||
                        (i.IsGenericType && settings.forbiddenTypes.Contains(i.GetGenericTypeDefinition())))
                    {
                        forbidden = true;
                        break;
                    }
                }
            }
        }

        forbiddenTypeCache[itemType] = forbidden;
        return forbidden;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsIntrinsicSafeType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsPrimitive || type.IsEnum) return true;

        return type == typeof(string) ||
               type == typeof(decimal) ||
               type == typeof(DateTime) ||
               type == typeof(DateTimeOffset) ||
#if NET6_0_OR_GREATER
               type == typeof(DateOnly) ||
               type == typeof(TimeOnly) ||
#endif
               type == typeof(TimeSpan) ||
               type == typeof(Guid) ||
               type == typeof(IntPtr) ||
               type == typeof(UIntPtr) ||
               type == typeof(Uri) ||
               type == typeof(JsonFragment) ||
               type == typeof(ByteSegment) ||
               type == typeof(TextSegment) ||
               type == typeof(ArraySegment<byte>) ||
               type == typeof(byte[]);
    }

    private bool IsWhitelistedType(Type itemType)
    {
        itemType = Nullable.GetUnderlyingType(itemType) ?? itemType;

        if (IsIntrinsicSafeType(itemType)) return true;

        if (settings.allowedTypes.Contains(itemType)) return true;

        if (itemType.IsArray) return IsWhitelistedTypeArgument(itemType.GetElementType());

        if (!IsWhitelistedByDefinitionOrNamespace(itemType)) return false;

        // An allowed generic type must not be a detour to types that aren't allowed.
        if (itemType.IsGenericType && !itemType.IsGenericTypeDefinition)
        {
            foreach (var typeArgument in itemType.GetGenericArguments())
            {
                if (!IsWhitelistedTypeArgument(typeArgument)) return false;
            }
        }

        return true;
    }

    // Object is harmless as type argument, because the types of its actual values are proposed and checked separately.
    private bool IsWhitelistedTypeArgument(Type type) => type == typeof(object) || IsWhitelistedType(type);

    private bool IsWhitelistedByDefinitionOrNamespace(Type itemType)
    {
        if (itemType.IsGenericType &&
            settings.allowedTypes.Contains(itemType.GetGenericTypeDefinition())) return true;

        string ns = itemType.Namespace ?? string.Empty;
        foreach (var prefix in settings.allowedNamespacePrefixes)
        {
            if (ns.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    TypeReaderInitializer CreateCustomTypeReader<T>(BaseTypeSettings typeSettings)
    {
        var customReader = (ICustomTypeReader<T>)typeSettings.customTypeReader;
        preparationApi.PrepareReader(customReader, typeSettings);
        var reader = () =>
        {
            return customReader.ReadValue(this.extensionApi);
        };
        Func<T, T> populatingReader = null;
        if (customReader.CanPopulateExistingValue)
        {
            populatingReader = (T itemToPopulate) =>
            {
                return customReader.ReadValue(this.extensionApi, itemToPopulate);
            };
        }
        // Custom readers may delegate to arbitrary nested readers, so reference paths are conservatively retained.
        return TypeReaderInitializer.Create(this, reader, populatingReader, true, typeSettings);
    }

    private TypeReaderInitializer CreateByteArrayTypeReader(CachedTypeReader cachedTypeReader)
    {
        var byteTypeReader = GetCachedTypeReader(typeof(byte));
        var byteArrayReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericArrayTypeReader), new Type[] { typeof(byte) }, cachedTypeReader));
        // The specialized number-array reader does not set reference paths for the created array,
        // so it may only be used when reference resolution is not required.
        bool useFastNumberArrayReader = !cachedTypeReader.ResolveRefs;
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            return ReadByteArray(byteArrayReader, useFastNumberArrayReader);
        };

        return TypeReaderInitializer.Create(this, reader, null, false, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateByteSegmentTypeReader(CachedTypeReader cachedTypeReader)
    {
        var byteTypeReader = GetCachedTypeReader(typeof(byte));
        CachedTypeReader byteArrayReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericArrayTypeReader), new Type[] { typeof(byte) }, cachedTypeReader));
        CachedTypeReader objectReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { typeof(ByteSegment) }, false, cachedTypeReader));

        var reader = () =>
        {
            if (buffer.CurrentByte == '{') return objectReader.ReadValue_NoCheck<ByteSegment>();
            return new ByteSegment(ReadByteArray(byteArrayReader));
        };

        return TypeReaderInitializer.Create(this, reader, null, true, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateNullableByteSegmentTypeReader(CachedTypeReader cachedTypeReader)
    {
        var byteTypeReader = GetCachedTypeReader(typeof(byte));
        CachedTypeReader byteArrayReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericArrayTypeReader), new Type[] { typeof(byte) }, cachedTypeReader));
        CachedTypeReader objectReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { typeof(ByteSegment) }, false, cachedTypeReader));

        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            if (buffer.CurrentByte == '{') return objectReader.ReadValue_NoCheck<ByteSegment>();
            return (ByteSegment?)new ByteSegment(ReadByteArray(byteArrayReader));
        };

        return TypeReaderInitializer.Create(this, reader, null, byteArrayReader.WriteRefPath, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateByteArraySegmentTypeReader(CachedTypeReader cachedTypeReader)
    {
        var byteTypeReader = GetCachedTypeReader(typeof(byte));
        CachedTypeReader byteArrayReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericArrayTypeReader), new Type[] { typeof(byte) }, cachedTypeReader));
        CachedTypeReader objectReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { typeof(ArraySegment<byte>) }, false, cachedTypeReader));
        var reader = () =>
        {
            if (buffer.CurrentByte == '{') return objectReader.ReadValue_NoCheck<ArraySegment<byte>>();
            return new ArraySegment<byte>(ReadByteArray(byteArrayReader));
        };

        return TypeReaderInitializer.Create(this, reader, null, byteArrayReader.WriteRefPath, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateNullableByteArraySegmentTypeReader(CachedTypeReader cachedTypeReader)
    {
        var byteTypeReader = GetCachedTypeReader(typeof(byte));
        CachedTypeReader byteArrayReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericArrayTypeReader), new Type[] { typeof(byte) }, cachedTypeReader));
        CachedTypeReader objectReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { typeof(ArraySegment<byte>) }, false, cachedTypeReader));
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            if (buffer.CurrentByte == '{') return objectReader.ReadValue_NoCheck<ArraySegment<byte>>();
            return (ArraySegment<byte>?)new ArraySegment<byte>(ReadByteArray(byteArrayReader));
        };

        return TypeReaderInitializer.Create(this, reader, null, byteArrayReader.WriteRefPath, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateTextSegmentTypeReader(CachedTypeReader cachedTypeReader)
    {
        CachedTypeReader textSegmentObjectReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { typeof(TextSegment) }, false, cachedTypeReader));
        CachedTypeReader stringReader = GetCachedTypeReader(typeof(string));
        var reader = () =>
        {
            if (TryReadStringValueOrNull(out string s))
            {
                if (s == null) return default;
                return new TextSegment(s);
            }
            else
            {
                return textSegmentObjectReader.ReadValue_NoCheck<TextSegment>();
            }
        };

        return TypeReaderInitializer.Create(this, reader, null, false, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateNullableTextSegmentTypeReader(CachedTypeReader cachedTypeReader)
    {
        CachedTypeReader textSegmentObjectReader = new CachedTypeReader((_) => this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateComplexTypeReader), new Type[] { typeof(TextSegment) }, false, cachedTypeReader));
        CachedTypeReader stringReader = GetCachedTypeReader(typeof(string));
        var reader = () =>
        {
            if (TryReadStringValueOrNull(out string s))
            {
                if (s == null) return default;
                return (TextSegment?)new TextSegment(s);
            }
            else
            {
                return (TextSegment?)textSegmentObjectReader.ReadValue_NoCheck<TextSegment>();
            }
        };
        return TypeReaderInitializer.Create(this, reader, null, false, cachedTypeReader.TypeSettings);
    }

    /// <summary>
    /// Reads a nullable of a non-intrinsic struct by delegating to the reader of the underlying type.
    /// Delegating (instead of looking up the underlying type's settings for the nullable type) keeps
    /// the settings of the underlying type, e.g. a custom reader or constructor, valid for T? as well,
    /// mirroring the serializer where ConfigureType&lt;T&gt;() also applies to T?.
    /// </summary>
    private TypeReaderInitializer CreateNullableStructReader<T>(BaseTypeSettings typeSettings) where T : struct
    {
        CachedTypeReader underlyingReader = GetCachedTypeReader(typeof(T));
        var reader = () =>
        {
            if (TryReadNullValue()) return (T?)null;
            return (T?)underlyingReader.ReadValue_CheckProposed<T>();
        };
        return TypeReaderInitializer.Create(this, reader, null, underlyingReader.WriteRefPath, typeSettings);
    }

    private TypeReaderInitializer CreateEnumReader<T>(BaseTypeSettings typeSettings) where T : struct, Enum
    {
        var reader = () =>
        {
            var valueType = Lookup(map_TypeStart, buffer.CurrentByte);
            if (valueType == TypeResult.Whitespace)
            {
                byte b = SkipWhiteSpaces();
                valueType = Lookup(map_TypeStart, b);
            }

            if (valueType == TypeResult.Number) return ReadEnumNumber<T>();
            else if (valueType == TypeResult.String) return ReadEnumString<T>();
            else throw new Exception("Invalid character for determining enum value");
        };

        return TypeReaderInitializer.Create(this, reader, null, false, typeSettings);
    }

    /// <summary>
    /// Reads a numeric enum value. Values without a defined name (e.g. flag combinations) are accepted
    /// as long as they fit into the underlying type, because the serializer writes them as well.
    /// </summary>
    private T ReadEnumNumber<T>() where T : struct, Enum
    {
        T value;
        if (EnumHelper<T>.IsIntCompatible)
        {
            if (EnumHelper<T>.TryFromNumber(ReadIntValue(), out value)) return value;
        }
        else if (EnumHelper<T>.UnderlyingTypeCode == TypeCode.UInt64)
        {
            if (EnumHelper<T>.TryFromNumber(ReadUlongValue(), out value)) return value;
        }
        else if (EnumHelper<T>.TryFromNumber(ReadLongValue(), out value)) return value;

        throw new Exception("Invalid number for enum value");
    }

    private T ReadEnumString<T>() where T : struct, Enum
    {
        // Try to match the raw UTF-8 name or name list (flag combinations like "A, B") first, which avoids materializing a string.
        // Escaped or differently cased names and numbers fail here and use the string path below.
        var stringBytes = ReadStringBytes();
        if (EnumHelper<T>.TryFromUtf8Name(stringBytes.AsArraySegment, out T value)) return value;

        string s = DecodeStringBytes(stringBytes);
        if (!Enum.TryParse(s, true, out value)) throw new Exception("Invalid string for enum value");
        return value;
    }

    private TypeReaderInitializer CreateNullableEnumReader<T>(BaseTypeSettings typeSettings) where T : struct, Enum
    {
        var reader = () =>
        {
            if (TryReadNullValue()) return null;
            if (!settings.strict && TryReadEmptyStringValue()) return null;

            var valueType = Lookup(map_TypeStart, buffer.CurrentByte);
            if (valueType == TypeResult.Whitespace)
            {
                byte b = SkipWhiteSpaces();
                valueType = Lookup(map_TypeStart, b);
            }

            if (valueType == TypeResult.Number) return (T?)ReadEnumNumber<T>();
            else if (valueType == TypeResult.String) return (T?)ReadEnumString<T>();
            else throw new Exception("Invalid character for determining enum value");
        };

        return TypeReaderInitializer.Create(this, reader, null, false, typeSettings);
    }

    private bool TryCreateDictionaryTypeReader(Type itemType, CachedTypeReader cachedTypeReader, out TypeReaderInitializer initializer)
    {
        initializer = null;
        if (!itemType.TryGetTypeParamsOfGenericInterface(typeof(IDictionary<,>), out Type keyType, out Type valueType)) return false;
        if (itemType.IsInterface)
        {
            // Interfaces without a configured instance type mapping fall back to Dictionary<K,V> if it is compatible.
            Type defaultDictionaryType = typeof(Dictionary<,>).MakeGenericType(keyType, valueType);
            if (!itemType.IsAssignableFrom(defaultDictionaryType))
            {
                throw new NotSupportedException($"No implementation is known for dictionary interface {itemType}. Configure an instance type mapping for it in the deserializer settings.");
            }
            itemType = defaultDictionaryType;
        }

        initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateDictionaryTypeReader), [itemType, keyType, valueType], cachedTypeReader);
        return true;
    }

    // No new() constraint: abstract types must reach the placeholder below, and the constructor is resolved by
    // GetConstructor (configured constructor, non-public parameterless constructor or uninitialized creation).
    private TypeReaderInitializer CreateDictionaryTypeReader<T, K, V>(CachedTypeReader cachedTypeReader) where T : IDictionary<K, V>
    {
        var keyReader = GetCachedTypeReader(typeof(K));
        var valueReader = GetCachedTypeReaderForElement(typeof(V), cachedTypeReader.TypeSettings);
        var typeSettings = cachedTypeReader.TypeSettings;
        var setItemRef = cachedTypeReader.ResolveRefs;

        if (typeof(T).IsAbstract)
        {
            // For abstract types we cannot create a type reader, but we want to create a placeholder type reader that throws an exception when trying to read a value.
            // If the user wants to deserialize to an abstract type, they either have to provide a proposed type with the $type property or
            // use the type mapping or multi option type mapping in the settings.
            return TypeReaderInitializer.Create<T>(this, null, null, valueReader.WriteRefPath, typeSettings);
        }

        var constructor = GetConstructor<T>(null, typeSettings);
        bool isValueRefType = typeof(V).IsByRef;
        bool canValueBePopulated = CanTypeBePopulated(typeof(V));
        List<K> keysToKeep = new List<K>();
        ByteSegment keyProperty = new ByteSegment("Key".ToByteArray(), true);
        ByteSegment keyField = new ByteSegment("key".ToByteArray(), true);
        ByteSegment valueProperty = new ByteSegment("Value".ToByteArray(), true);
        ByteSegment valueField = new ByteSegment("value".ToByteArray(), true);
        Func<bool, (K key, ByteSegment bytes)> readObjectKey;
        if (typeSettings?.keyParser is ObjectKeyParser<K> objectKeyParser)
        {
            readObjectKey = includeBytes =>
            {
                ByteSegment bytes = ReadStringBytes();
                return (objectKeyParser.Parse(new BufferSegment(bytes)), includeBytes ? bytes : default);
            };
        }
        else
        {
            readObjectKey = includeBytes =>
            {
                K key = keyReader.ReadFieldName<K>(out var bytes, includeBytes);
                return (key, bytes);
            };
        }

        // Pair arrays ([{"key":..,"value":..}, ...]) are read by one explicit loop in all paths. The serializer writes the
        // pair fields as "key"/"value" (field data selection) or "Key"/"Value" (property data selection), so both casings
        // are accepted in any order; other fields are skipped. The ref paths match the serializer's: [index].key / [index].value.
        bool pairWritesRefPath = keyReader.WriteRefPath || valueReader.WriteRefPath;

        // The serializer writes "$id" and "$type" as the first members of a dictionary object. They are metadata, not keys,
        // whenever they are interpreted: "$id" if this reader tracks ref paths (same condition as TryReadRefOrProposed),
        // "$type" unless proposed types are ignored globally, because an outer reader (e.g. for object) may have adopted
        // the proposed type and re-reads the whole object with this reader.
        bool skipMetaId = pairWritesRefPath || setItemRef;
        bool skipMetaType = settings.proposedTypeMode != Settings.ProposedTypeMode.Ignore;

        KeyValuePair<K, V> ReadPair(int index, T dictToPopulate, bool populate)
        {
            if (SkipWhiteSpaces() != '{') throw new Exception("Failed reading KeyValuePair for Dictionary");
            buffer.TryNextByte();
            int parentItemInfoIndex = currentItemInfoIndex;
            if (pairWritesRefPath)
            {
                currentItemInfoIndex = itemInfos.Count;
                itemInfos.Add(new ItemInfo(GetArrayElementName(index), parentItemInfoIndex));
            }

            K key = default;
            V value = default;
            bool hasKey = false;
            bool afterComma = false;
            while (true)
            {
                byte b = SkipWhiteSpaces();
                if (b == '}')
                {
                    if (afterComma) OnTrailingComma();
                    break;
                }

                var name = ReadStringBytes();
                if (SkipWhiteSpaces() != ':') throw new Exception("Failed reading KeyValuePair for Dictionary");
                buffer.TryNextByte();
                if (name == keyField || name == keyProperty)
                {
                    key = keyReader.ReadFieldValue<K>(name == keyField ? keyField : keyProperty);
                    hasKey = true;
                }
                else if (name == valueField || name == valueProperty)
                {
                    var valueName = name == valueField ? valueField : valueProperty;
                    // An existing value can only be populated if the key was read before the value.
                    if (populate && hasKey && dictToPopulate.TryGetValue(key, out V existingValue)) value = valueReader.ReadFieldValue<V>(valueName, existingValue);
                    else value = valueReader.ReadFieldValue<V>(valueName);
                }
                else SkipValue();

                b = SkipWhiteSpaces();
                if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                else if (b == '}') break;
                else ThrowMissingComma(b, (byte)'}');
            }
            buffer.TryNextByte();
            currentItemInfoIndex = parentItemInfoIndex;

            // A pair without value gets the default value in all paths.
            if (!hasKey) throw new Exception("Failed reading KeyValuePair for Dictionary: missing key");
            return new KeyValuePair<K, V>(key, value);
        }

        // Expects the opening bracket to be consumed already. Without populatedPairs the pairs are added to dict directly.
        void ReadPairArray(T dict, List<KeyValuePair<K, V>> populatedPairs)
        {
            bool populate = populatedPairs != null;
            bool afterComma = false;
            int index = 0;
            while (true)
            {
                byte b = SkipWhiteSpaces();
                if (b == ']')
                {
                    if (afterComma) OnTrailingComma();
                    break;
                }

                var pair = ReadPair(index++, dict, populate);
                if (populate) populatedPairs.Add(pair);
                else dict.Add(pair.Key, pair.Value);

                b = SkipWhiteSpaces();
                if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                else if (b == ']') break;
                else ThrowMissingComma(b, (byte)']');
            }
            buffer.TryNextByte();
        }

        // We avoid static for now because of the access to so many locals, but we could consider to make the reader static
        // and pass those as context if we want to optimize this further (TODO: Benchmark this against a static reader with context)
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            var b = buffer.CurrentByte;
            T dict = constructor();
            if (setItemRef) SetRefInCurrentItemInfo(dict);
            if (b == '{')
            {
                if (!buffer.TryNextByte()) throw new Exception("Failed reading Object to Dictionary");
                SkipLeadingMetaFields(skipMetaId, skipMetaType);
                bool afterComma = false;
                while (true)
                {
                    b = SkipWhiteSpaces();
                    if (b == '}')
                    {
                        if (afterComma) OnTrailingComma();
                        break;
                    }

                    var keyResult = readObjectKey(valueReader.WriteRefPath);
                    K fieldName = keyResult.key;
                    var fieldNameBytes = keyResult.bytes;
                    b = SkipWhiteSpaces();
                    if (b != ':') throw new Exception("Failed reading object to Dictionary");
                    buffer.TryNextByte();
                    V value = valueReader.ReadFieldValue<V>(fieldNameBytes);
                    dict[fieldName] = value;
                    b = SkipWhiteSpaces();
                    if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                    else if (b == '}') break;
                    else ThrowMissingComma(b, (byte)'}');
                }

                if (buffer.TryNextByte() && !LookupCheck(map_IsFieldEnd, buffer.CurrentByte, FilterResult.Found)) throw new Exception("Failed reading object to Dictionary");
            }
            else if (b == '[')
            {
                if (!buffer.TryNextByte()) throw new Exception("Failed reading Array to Dictionary");
                ReadPairArray(dict, null);
            }
            else throw new Exception("Failed reading Dictionary");

            return dict;
        };

        Func<T, T> populatingReader = null;

        if (canValueBePopulated)
        {
            List<KeyValuePair<K, V>> keyValueList = new();
            populatingReader = (T itemToPopulate) =>
            {
                if (TryReadNullValue()) return default;
                var b = buffer.CurrentByte;
                T dict = itemToPopulate;
                if (setItemRef) SetRefInCurrentItemInfo(dict);
                try
                {
                    if (b == '{')
                    {
                        if (!buffer.TryNextByte()) throw new Exception("Failed reading Object to Dictionary");
                        SkipLeadingMetaFields(skipMetaId, skipMetaType);
                        bool afterComma = false;
                        while (true)
                        {
                            b = SkipWhiteSpaces();
                            if (b == '}')
                            {
                                if (afterComma) OnTrailingComma();
                                break;
                            }

                            var keyResult = readObjectKey(valueReader.WriteRefPath);
                            K fieldName = keyResult.key;
                            var fieldNameBytes = keyResult.bytes;
                            keysToKeep.Add(fieldName);
                            b = SkipWhiteSpaces();
                            if (b != ':') throw new Exception("Failed reading object to Dictionary");
                            buffer.TryNextByte();
                            if (dict.TryGetValue(fieldName, out V value)) value = valueReader.ReadFieldValue<V>(fieldNameBytes, value);
                            else value = valueReader.ReadFieldValue<V>(fieldNameBytes);
                            keyValueList.Add(new KeyValuePair<K, V>(fieldName, value));
                            b = SkipWhiteSpaces();
                            if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                            else if (b == '}') break;
                            else ThrowMissingComma(b, (byte)'}');
                        }

                        if (buffer.TryNextByte() && !LookupCheck(map_IsFieldEnd, buffer.CurrentByte, FilterResult.Found)) throw new Exception("Failed reading object to Dictionary");
                    }
                    else if (buffer.CurrentByte == '[')
                    {
                        if (!buffer.TryNextByte()) throw new Exception("Failed reading Array to Dictionary");
                        ReadPairArray(dict, keyValueList);
                    }
                    else throw new Exception("Failed reading Dictionary");

                }
                finally
                {
                    dict.Clear();
                    for (int i = 0; i < keyValueList.Count; i++)
                    {
                        dict.Add(keyValueList[i]);
                    }
                    keyValueList.Clear();
                }

                return dict;
            };
        }
        else
        {
            populatingReader = (T itemToPopulate) =>
            {
                if (TryReadNullValue()) return default;
                var b = buffer.CurrentByte;

                T dict = itemToPopulate;
                if (setItemRef) SetRefInCurrentItemInfo(dict);
                dict.Clear();

                if (b == '{')
                {
                    if (!buffer.TryNextByte()) throw new Exception("Failed reading Object to Dictionary");
                    SkipLeadingMetaFields(skipMetaId, skipMetaType);
                    bool afterComma = false;
                    while (true)
                    {
                        b = SkipWhiteSpaces();
                        if (b == '}')
                        {
                            if (afterComma) OnTrailingComma();
                            break;
                        }

                        var keyResult = readObjectKey(valueReader.WriteRefPath);
                        K fieldName = keyResult.key;
                        var fieldNameBytes = keyResult.bytes;
                        keysToKeep.Add(fieldName);
                        b = SkipWhiteSpaces();
                        if (b != ':') throw new Exception("Failed reading object to Dictionary");
                        buffer.TryNextByte();
                        V value = valueReader.ReadFieldValue<V>(fieldNameBytes);
                        dict[fieldName] = value;
                        b = SkipWhiteSpaces();
                        if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                        else if (b == '}') break;
                        else ThrowMissingComma(b, (byte)'}');
                    }

                    if (buffer.TryNextByte() && !LookupCheck(map_IsFieldEnd, buffer.CurrentByte, FilterResult.Found)) throw new Exception("Failed reading object to Dictionary");
                }
                else if (buffer.CurrentByte == '[')
                {
                    if (!buffer.TryNextByte()) throw new Exception("Failed reading Array to Dictionary");
                    ReadPairArray(dict, null);
                }
                else throw new Exception("Failed reading Dictionary");

                return dict;
            };
        }

        // Complex keys of pair arrays can hold references as well, so they need the ref path, too.
        return TypeReaderInitializer.Create(this, reader, populatingReader, pairWritesRefPath, typeSettings);
    }

    private TypeReaderInitializer CreateUnknownObjectReader(BaseTypeSettings typeSettings)
    {
        bool castObjectArrayToCommonTypeArray = typeSettings?.castObjectArrayToCommonTypeArray ?? settings.castObjectArrayToCommonTypeArray;
        Func<object> readUnknownValue = castObjectArrayToCommonTypeArray == settings.castObjectArrayToCommonTypeArray
            ? ReadUnknownValue
            : () => ReadUnknownValue(castObjectArrayToCommonTypeArray);
        if (typeSettings == null || typeSettings.multiOptionMappedTypes.Count == 0)
        {
            return TypeReaderInitializer.Create(this, readUnknownValue, null, true, typeSettings);
        }
        var typeOptions = typeSettings.multiOptionMappedTypes;      

        var preparedValueCheckers = PrepareMappingOptionValueCheckers(typeOptions);

        List<MappedType> objectTypeOptions = new List<MappedType>();
        Type arrayTypeOption = null;

        foreach (var typeOption in typeOptions)
        {
            if (typeOption.valueChecker != null) continue;
            if (typeOption.type.ImplementsInterface(typeof(IEnumerable)) || typeOption.type.ImplementsGenericInterface(typeof(IEnumerable<>)))
            {
                if (arrayTypeOption == null) arrayTypeOption = typeOption.type;
            }
            else if (!typeOption.type.IsPrimitive)
            {
                objectTypeOptions.Add(typeOption);
            }
        }

        if (arrayTypeOption == null && objectTypeOptions.Count == 0 && preparedValueCheckers.Length == 0)
        {
            return TypeReaderInitializer.Create(this, readUnknownValue, null, true, typeSettings);
        }

        if (arrayTypeOption == null) arrayTypeOption = typeof(List<object>);
        objectTypeOptions.Add(new MappedType(typeof(Dictionary<string, object>), null));

        var arrayReader = GetCachedTypeReader(arrayTypeOption);
        CachedTypeReader objectReader = new CachedTypeReader((_) => CreateMultiOptionComplexTypeReader<object>(objectTypeOptions.ToArray()));

        var reader = () =>
        {
            if (TryReadMappingOptionValue<object>(preparedValueCheckers, out object mappedValue)) return mappedValue;

            var valueType = Lookup(map_TypeStart, buffer.CurrentByte);
            if (valueType == TypeResult.Whitespace)
            {
                byte b = SkipWhiteSpaces();
                valueType = Lookup(map_TypeStart, b);
            }

            switch (valueType)
            {
                case TypeResult.String: return ReadStringValue();
                case TypeResult.Object: return objectReader.ReadValue_NoCheckUncounted<object>();
                case TypeResult.Bool: return ReadBoolValue();
                case TypeResult.Null: return ReadNullValue();
                case TypeResult.Array: return arrayReader.ReadValue_NoCheckUncounted<object>();
                case TypeResult.Number: return ReadNumberValueAsObject();
                default: throw new Exception("Invalid character for determining value");
            }
        };

        return TypeReaderInitializer.Create(this, reader, null, true, typeSettings);

    }

    private TypeReaderInitializer CreateMultiOptionComplexTypeReader<T>(MappedType[] typeOptions)
    {

        var preparedValueCheckers = PrepareMappingOptionValueCheckers(typeOptions);

        MappedType[] objectTypeOptions = typeOptions
            .Where(map => map.valueChecker == null && !map.type.IsPrimitive && !map.type.ImplementsGenericInterface(typeof(IDictionary<,>)))
            .ToArray();

        CachedTypeReader[] objectTypeReaders = objectTypeOptions
            .Select((MappedType map) => GetCachedTypeReader(map.type, map.typeSettings))
            .ToArray();

        MappedType dictType = typeOptions.FirstOrDefault(map => map.valueChecker == null && map.type.ImplementsGenericInterface(typeof(IDictionary<,>)));
        CachedTypeReader dictTypeReader = dictType.type != null ? GetCachedTypeReader(dictType.type, dictType.typeSettings) : null;

        var preparedFieldCheckers = objectTypeOptions
            .Select((option, optionIndex) => option.fieldChecker == null
                ? null
                : this.InvokeGenericMethod<PreparedMappingOptionFieldChecker>(
                    nameof(PrepareMappingOptionFieldChecker),
                    [option.fieldChecker.FieldType],
                    optionIndex,
                    option.fieldChecker))
            .Where(checker => checker != null)
            .ToArray();
        var fieldCheckerGroupsByName = preparedFieldCheckers
            .GroupBy(checker => checker.fieldName)
            .ToDictionary(
                group => group.Key,
                group => group
                    .GroupBy(checker => checker.fieldType)
                    .Select(typeGroup => new PreparedMappingOptionFieldCheckerGroup(
                        typeGroup.First().ReadValue,
                        typeGroup.ToArray()))
                    .ToArray());

        int numOptions = objectTypeOptions.Length;

        Dictionary<ByteSegment, List<bool>> fieldNameToIsTypeMember = new();
        for (int i = 0; i < objectTypeOptions.Length; i++)
        {
            var typeOption = objectTypeOptions[i];
            var memberInfos = CreateMemberInfosList(typeOption.type, typeOption.typeSettings?.dataAccess ?? settings.dataAccess);            

            foreach (var memberInfo in memberInfos)
            {                
                string name = memberInfo.Name;
                var itemFieldName = new ByteSegment(name.ToByteArray(), true);
                if (!fieldNameToIsTypeMember.TryGetValue(itemFieldName, out var indicesList))
                {
                    indicesList = Enumerable.Repeat(false, objectTypeOptions.Length).ToList();
                    fieldNameToIsTypeMember[itemFieldName] = indicesList;
                }
                indicesList[i] = true;

                if (name.TryExtract("<{name}>k__BackingField", out string propertyName))
                {
                    name = propertyName;
                    itemFieldName = new ByteSegment(name.ToByteArray(), true);
                    if (!fieldNameToIsTypeMember.TryGetValue(itemFieldName, out indicesList))
                    {
                        indicesList = Enumerable.Repeat(false, objectTypeOptions.Length).ToList();
                        fieldNameToIsTypeMember[itemFieldName] = indicesList;
                    }
                    indicesList[i] = true;
                }

                string overriddenName = null;
                if (typeOption.typeSettings != null &&
                    typeOption.typeSettings.memberSettingsDict.TryGetValue(name, out var memberSettings) &&
                    !memberSettings.member_overrideName.EmptyOrNull())
                {
                    overriddenName = memberSettings.member_overrideName;
                }
                else if (typeOption.typeSettings?.memberNameTransform != null)
                {
                    overriddenName = typeOption.typeSettings.memberNameTransform(name);
                }
                if (overriddenName != null)
                {
                    name = overriddenName;
                    itemFieldName = new ByteSegment(JsonNameEscaping.EscapedUtf8(name), true);
                    if (!fieldNameToIsTypeMember.TryGetValue(itemFieldName, out indicesList))
                    {
                        indicesList = Enumerable.Repeat(false, objectTypeOptions.Length).ToList();
                        fieldNameToIsTypeMember[itemFieldName] = indicesList;
                    }
                    indicesList[i] = true;
                }
            }

            // Mark all fields that are equally available for all types
#if NETSTANDARD2_0
            // netstandard2.0 may run on .NET Framework, where overwriting a value invalidates a running enumerator.
            foreach (var key in fieldNameToIsTypeMember.Keys.ToArray())
            {
                if (fieldNameToIsTypeMember[key].All(v => v == true)) fieldNameToIsTypeMember[key] = null;
            }
#else
            foreach (var pair in fieldNameToIsTypeMember)
            {
                if (pair.Value.All(v => v == true)) fieldNameToIsTypeMember[pair.Key] = null;
            }
#endif
        }

        Pool<List<int>> ratingsPool = new Pool<List<int>>(() => new(), l => l.Clear(), 1000, false);
        Pool<bool[]> checkerStatePool = preparedFieldCheckers.Length == 0
            ? null
            : new Pool<bool[]>(() => new bool[numOptions], state => Array.Clear(state, 0, state.Length), 100, false);

        var reader = () =>
        {
            if (TryReadMappingOptionValue<T>(preparedValueCheckers, out T mappedValue)) return mappedValue;

            byte b = SkipWhiteSpaces();
            var ratings = ratingsPool.Take();
            ratings.AddRange(Enumerable.Repeat(0, numOptions));

            if (b != '{') throw new Exception("Failed reading object");
            int selectionIndex = -1;
            int fallbackIndex = -1;
            int selectionRating = 0;
            bool commonFieldFound = false;
            bool checkerMatched = false;
            bool[] checkerResolved = checkerStatePool?.Take();
            bool[] optionExcluded = checkerStatePool?.Take();
            int unresolvedCheckers = preparedFieldCheckers.Length;

            // We always undo the read operations for determining the type,
            // so that we can read the object again with the correct type reader after determining the type based on the fields.
            // This is necessary, because we might have read some fields already when we find a field that is only available
            // in one of the types, but we don't know which type it belongs to until we read the field name.
            using (CreateUndoReadHandle())
            {
                buffer.TryNextByte();

                while (true)
                {
                    b = SkipWhiteSpaces();
                    if (b == '}') break;

                    var fieldName = ReadStringBytes();
                    if (fieldNameToIsTypeMember.TryGetValue(fieldName, out var typeIndices))
                    {
                        if (typeIndices == null)
                        {
                            // If field is available for every type and no type is yet fallback, set the first as fallback
                            commonFieldFound = true;
                            if (fallbackIndex == -1) fallbackIndex = 0;
                        }
                        else
                        {
                            for (var i = 0; i < typeIndices.Count; i++)
                            {
                                if (typeIndices[i])
                                {
                                    int rating = ratings[i];
                                    rating++;
                                    ratings[i] = rating;
                                    if (selectionIndex == i)
                                    {
                                        selectionRating = rating;
                                    }
                                    else if (rating == selectionRating)
                                    {
                                        selectionRating = rating;
                                        if (selectionIndex != -1) fallbackIndex = selectionIndex;
                                        selectionIndex = -1;
                                    }
                                    else if (rating > selectionRating)
                                    {
                                        selectionRating = rating;
                                        selectionIndex = i;
                                    }
                                }
                            }
                        }
                    }

                    if (selectionIndex != -1 && unresolvedCheckers == 0 &&
                        (optionExcluded == null || !optionExcluded[selectionIndex])) break;

                    b = SkipWhiteSpaces();
                    if (b != ':') throw new Exception("Failed reading object");
                    buffer.TryNextByte();

                    if (fieldCheckerGroupsByName.TryGetValue(fieldName, out var fieldCheckerGroups))
                    {
                        foreach (var checkerGroup in fieldCheckerGroups)
                        {
                            object checkerValue = null;
                            bool valueRead = false;
                            using (CreateUndoReadHandle())
                            {
                                try
                                {
                                    checkerValue = checkerGroup.ReadValue();
                                    valueRead = true;
                                }
                                catch (BufferExceededException)
                                {
                                    throw;
                                }
                                catch
                                {
                                    ResetDecodingState();
                                }
                            }
                            foreach (var fieldChecker in checkerGroup.checkers)
                            {
                                if (checkerResolved[fieldChecker.optionIndex]) continue;
                                checkerResolved[fieldChecker.optionIndex] = true;
                                unresolvedCheckers--;
                                if (valueRead && fieldChecker.Check(checkerValue))
                                {
                                    selectionIndex = fieldChecker.optionIndex;
                                    checkerMatched = true;
                                    break;
                                }
                                optionExcluded[fieldChecker.optionIndex] = true;
                            }
                            if (checkerMatched) break;
                        }
                        if (selectionIndex != -1) break;
                    }

                    SkipValue();
                    b = SkipWhiteSpaces();
                    if (b == ',') buffer.TryNextByte();

                }
            }

            if (!checkerMatched)
            {
                if (optionExcluded != null)
                {
                    selectionIndex = -1;
                    int bestRating = 0;
                    for (int i = 0; i < objectTypeOptions.Length; i++)
                    {
                        if (optionExcluded[i]) continue;
                        int rating = ratings[i];
                        if (rating > bestRating)
                        {
                            bestRating = rating;
                            selectionIndex = i;
                        }
                        else if (rating == bestRating && rating > 0)
                        {
                            selectionIndex = -1;
                        }
                    }
                }
            }
            ratingsPool.Return(ratings);

            if (selectionIndex == -1)
            {
                if (commonFieldFound && optionExcluded != null &&
                    (fallbackIndex == -1 || optionExcluded[fallbackIndex]))
                {
                    fallbackIndex = Array.FindIndex(optionExcluded, excluded => !excluded);
                }
                if (fallbackIndex != -1 && (optionExcluded == null || !optionExcluded[fallbackIndex]))
                {
                    selectionIndex = fallbackIndex;
                }
                else if (dictTypeReader != null)
                {
                    if (checkerStatePool != null)
                    {
                        checkerStatePool.Return(checkerResolved);
                        checkerStatePool.Return(optionExcluded);
                    }
                    return dictTypeReader.ReadValue_NoCheck<T>();
                }
                else
                {
                    if (checkerStatePool != null)
                    {
                        checkerStatePool.Return(checkerResolved);
                        checkerStatePool.Return(optionExcluded);
                    }
                    SkipObject();
                    return default;
                }
            }
            if (checkerStatePool != null)
            {
                checkerStatePool.Return(checkerResolved);
                checkerStatePool.Return(optionExcluded);
            }
            return objectTypeReaders[selectionIndex].ReadValue_NoCheck<T>();
        };

        return TypeReaderInitializer.Create(this, reader, null, true, null);
    }

    private delegate bool TryCheckMappingOptionValue(object value, out object result);

    private sealed class PreparedMappingOptionValueChecker
    {
        internal readonly Func<object> ReadMappedValue;
        internal readonly bool producesResult;
        internal readonly TryCheckMappingOptionValue TryCheck;

        internal PreparedMappingOptionValueChecker(
            Func<object> readMappedValue,
            bool producesResult,
            TryCheckMappingOptionValue tryCheck)
        {
            ReadMappedValue = readMappedValue;
            this.producesResult = producesResult;
            TryCheck = tryCheck;
        }
    }

    private PreparedMappingOptionValueGroup[] PrepareMappingOptionValueCheckers(IEnumerable<MappedType> typeOptions) =>
        typeOptions
            .Where(option => option.valueChecker != null)
            .OrderBy(option => option.valueChecker.IsDefaultStringMapping)
            .GroupBy(option => option.valueChecker.ValueType)
            .Select(group => PrepareMappingOptionValueGroup(group.Key, group))
            .ToArray();

    private PreparedMappingOptionValueGroup PrepareMappingOptionValueGroup(Type valueType, IEnumerable<MappedType> options)
    {
        var valueReader = GetCachedTypeReader(valueType);
        var checkers = options.Select(option =>
        {
            Func<object> readMappedValue = null;
            if (!option.valueChecker.ProducesResult)
            {
                var mappedTypeReader = GetCachedTypeReader(option.type, option.typeSettings);
                readMappedValue = () => mappedTypeReader.ReadValue_IgnoreProposed<object>();
            }
            bool TryCheck(object value, out object mappedResult) => option.valueChecker.TryMap(value, out mappedResult);
            return new PreparedMappingOptionValueChecker(readMappedValue, option.valueChecker.ProducesResult, TryCheck);
        }).ToArray();
        object ReadValue() => valueReader.ReadValue_IgnoreProposed<object>();
        return new PreparedMappingOptionValueGroup(ReadValue, checkers);
    }

    private bool TryReadMappingOptionValue<T>(PreparedMappingOptionValueGroup[] groups, out T result)
    {
        foreach (var group in groups)
        {
            var undoHandle = CreateUndoReadHandle();
            try
            {
                object value;
                try
                {
                    value = group.ReadValue();
                }
                catch (BufferExceededException)
                {
                    throw;
                }
                catch
                {
                    ResetDecodingState();
                    continue;
                }

                foreach (var checker in group.checkers)
                {
                    if (!checker.TryCheck(value, out object convertedResult)) continue;
                    if (checker.producesResult)
                    {
                        undoHandle.SetUndoReading(false);
                        result = (T)convertedResult;
                    }
                    else
                    {
                        undoHandle.UndoNow();
                        undoHandle.SetUndoReading(false);
                        result = (T)checker.ReadMappedValue();
                    }
                    return true;
                }
            }
            finally
            {
                undoHandle.Dispose();
            }
        }
        result = default;
        return false;
    }

    private sealed class PreparedMappingOptionFieldChecker
    {
        internal readonly int optionIndex;
        internal readonly ByteSegment fieldName;
        internal readonly Type fieldType;
        internal readonly Func<object> ReadValue;
        internal readonly Func<object, bool> Check;

        internal PreparedMappingOptionFieldChecker(
            int optionIndex,
            ByteSegment fieldName,
            Type fieldType,
            Func<object> readValue,
            Func<object, bool> check)
        {
            this.optionIndex = optionIndex;
            this.fieldName = fieldName;
            this.fieldType = fieldType;
            ReadValue = readValue;
            Check = check;
        }
    }

    private sealed class PreparedMappingOptionFieldCheckerGroup
    {
        internal readonly Func<object> ReadValue;
        internal readonly PreparedMappingOptionFieldChecker[] checkers;

        internal PreparedMappingOptionFieldCheckerGroup(
            Func<object> readValue,
            PreparedMappingOptionFieldChecker[] checkers)
        {
            ReadValue = readValue;
            this.checkers = checkers;
        }
    }

    private PreparedMappingOptionFieldChecker PrepareMappingOptionFieldChecker<TField>(
        int optionIndex,
        IMappingOptionFieldChecker untypedChecker)
    {
        var checker = (MappingOptionFieldChecker<TField>)untypedChecker;
        var fieldReader = GetCachedTypeReader(typeof(TField));
        object ReadValue() => fieldReader.ReadValue_IgnoreProposed<object>();
        bool Check(object value) => checker.Check(value);
        return new PreparedMappingOptionFieldChecker(
            optionIndex,
            new ByteSegment(JsonNameEscaping.EscapedUtf8(checker.FieldName), true),
            typeof(TField),
            ReadValue,
            Check);
    }

    private TypeReaderInitializer CreateComplexTypeReader<T>(bool checkForMultiOptions, CachedTypeReader cachedTypeReader)
    {
        Type itemType = typeof(T);

        var typeSettings = cachedTypeReader.TypeSettings;

        if (checkForMultiOptions && typeSettings != null && typeSettings.multiOptionMappedTypes.Count > 0)
        {
            var multiOptionTypes = typeSettings.multiOptionMappedTypes.ToArray();            
            return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateMultiOptionComplexTypeReader), [itemType], [multiOptionTypes]);
        }

        if (itemType.IsAbstract)
        {
            // For abstract types we cannot create a type reader, but we want to create a placeholder type reader that throws an exception when trying to read a value.
            // If the user wants to deserialize to an abstract type, they either have to provide a proposed type with the $type property or
            // use the type mapping or multi option type mapping in the settings.
            return TypeReaderInitializer.Create<T>(this, null, null, true, typeSettings);
        }
        var preparedFields = CreateExistingObjectFieldReaders<T>(typeSettings);
        Dictionary<ByteSegment, int> itemFieldWritersIndexLookup = preparedFields.indexLookup;
        List<(ByteSegment name, Func<T, T> itemFieldWriter)> itemFieldWritersList = preparedFields.fieldReaders;
        bool childrenMustWriteRefPath = preparedFields.childrenMustWriteRefPath;
        int writerCount = itemFieldWritersList.Count;
        var itemFieldWriters = itemFieldWritersList.ToArray();
        itemFieldWritersList = null;
        var constructor = GetConstructor<T>(null, typeSettings);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool TryFindFieldWriter(ByteSegment fieldName, ref int expectedFieldIndex, out Func<T, T> fieldWriter)
        {
            if (writerCount == 0)
            {
                fieldWriter = null;
                return false;
            }
            // Check the expected field index first, because in most cases the fields will be in the same order as they are
            // defined in the type, so we can avoid the dictionary lookup in most cases.
            (ByteSegment name, fieldWriter) = itemFieldWriters[expectedFieldIndex];
            if (name == fieldName)
            {
                expectedFieldIndex++;
                if (expectedFieldIndex >= writerCount) expectedFieldIndex = 0;
                return true;
            }

            // Try another quick check at the next index, because there might be a single field missing
            int nextExpectedFieldIndex = expectedFieldIndex + 1;
            if (nextExpectedFieldIndex >= writerCount) nextExpectedFieldIndex = 0;
            (name, fieldWriter) = itemFieldWriters[nextExpectedFieldIndex];
            if (name == fieldName)
            {
                expectedFieldIndex = nextExpectedFieldIndex + 1;
                if (expectedFieldIndex >= writerCount) expectedFieldIndex = 0;
                return true;
            }

            // If the quick checks fail, we have to do the dictionary lookup
            fieldName.EnsureHashCode();
            if (itemFieldWritersIndexLookup.TryGetValue(fieldName, out int index))
            {
                (_, fieldWriter) = itemFieldWriters[index];
                expectedFieldIndex = index + 1;
                if (expectedFieldIndex >= writerCount) expectedFieldIndex = 0;
                return true;
            }
            return false;
        }

        var setItemRef = cachedTypeReader.ResolveRefs;
        bool throwOnUnknownField = (typeSettings?.unknownFieldPolicy ?? settings.unknownFieldPolicy) == UnknownFieldPolicy.Throw;

        // Cannot make it static, because it uses the TryFindFieldWriter local function
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            var b = buffer.CurrentByte;

            T item = constructor();
            if (setItemRef) SetRefInCurrentItemInfo(item);
            int expectedFieldIndex = 0;

            if (b != '{') throw new Exception("Failed reading object");
            buffer.TryNextByte();

            bool afterComma = false;
            while (true)
            {
                b = SkipWhiteSpaces();
                if (b == '}')
                {
                    if (afterComma) OnTrailingComma();
                    break;
                }

                var fieldName = ReadStringBytes();
                b = SkipWhiteSpaces();
                if (b != ':') throw new Exception("Failed reading object");
                buffer.TryNextByte();
                if (TryFindFieldWriter(fieldName, ref expectedFieldIndex, out var fieldWriter)) item = fieldWriter.Invoke(item);
                else if (throwOnUnknownField) throw new Exception($"Unknown field '{fieldName}'.");
                else SkipValue();
                b = SkipWhiteSpaces();
                if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                else if (b == '}') break;
                else ThrowMissingComma(b, (byte)'}');
            }

            if (buffer.TryNextByte() && !LookupCheck(map_IsFieldEnd, buffer.CurrentByte, FilterResult.Found)) throw new Exception("Failed reading object");
            return item;
        };

        // Cannot make it static, because it uses the TryFindFieldWriter local function
        var populatingReader = (T itemToPopulate) =>
        {
            if (TryReadNullValue()) return default;
            var b = buffer.CurrentByte;

            T item = itemToPopulate;
            if (setItemRef) SetRefInCurrentItemInfo(item);
            int expectedFieldIndex = 0;

            if (b != '{') throw new Exception("Failed reading object");
            buffer.TryNextByte();

            bool afterComma = false;
            while (true)
            {
                b = SkipWhiteSpaces();
                if (b == '}')
                {
                    if (afterComma) OnTrailingComma();
                    break;
                }

                var fieldName = ReadStringBytes();
                b = SkipWhiteSpaces();
                if (b != ':') throw new Exception("Failed reading object");
                buffer.TryNextByte();
                if (TryFindFieldWriter(fieldName, ref expectedFieldIndex, out var fieldWriter)) item = fieldWriter.Invoke(item);
                else if (throwOnUnknownField) throw new Exception($"Unknown field '{fieldName}'.");
                else SkipValue();
                b = SkipWhiteSpaces();
                if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                else if (b == '}') break;
                else ThrowMissingComma(b, (byte)'}');
            }

            if (buffer.TryNextByte() && !LookupCheck(map_IsFieldEnd, buffer.CurrentByte, FilterResult.Found)) throw new Exception("Failed reading object");
            return item;
        };

        return TypeReaderInitializer.Create(this, reader, populatingReader, childrenMustWriteRefPath, typeSettings);
    }

    private (Dictionary<ByteSegment, int> indexLookup, List<(ByteSegment name, Func<T, T> itemFieldWriter)> fieldReaders, bool childrenMustWriteRefPath)
        CreateExistingObjectFieldReaders<T>(BaseTypeSettings typeSettings)
    {
        Type itemType = typeof(T);
        List<MemberInfo> memberInfos = CreateMemberInfosList(itemType, typeSettings?.dataAccess ?? settings.dataAccess);
        Dictionary<ByteSegment, int> indexLookup = new();
        List<(ByteSegment name, Func<T, T> itemFieldWriter)> fieldReaders = new();
        bool childrenMustWriteRefPath = false;

        foreach (var memberInfo in memberInfos)
        {
            Type fieldType = GetFieldOrPropertyType(memberInfo);
            string name = memberInfo.Name;
            if (!name.TryExtract("<{name}>k__BackingField", out string propertyName)) propertyName = null;
            Settings.BackingFieldMode backingFieldMode = typeSettings?.backingFieldMode ?? settings.backingFieldMode;

            BaseTypeSettings memberSettings = null;
            if (typeSettings != null &&
                (typeSettings.memberSettingsDict.TryGetValue(name, out memberSettings) ||
                 typeSettings.memberSettingsDict.TryGetValue(propertyName ?? name, out memberSettings)))
            {
                if (memberSettings.member_ignore == true) continue;
                if (memberSettings.member_overrideName != null)
                {
                    name = memberSettings.member_overrideName;
                    propertyName = null;
                    backingFieldMode = Settings.BackingFieldMode.TryBackingFieldNameOnly;
                }
            }
            if (typeSettings?.memberNameTransform != null && memberSettings?.member_overrideName == null)
            {
                // Same semantics as OverrideName: only the transformed name is accepted.
                name = typeSettings.memberNameTransform(propertyName ?? name);
                propertyName = null;
                backingFieldMode = Settings.BackingFieldMode.TryBackingFieldNameOnly;
            }

            // Type-scope string-cache override applies to direct string members without their own override.
            if (fieldType == typeof(string) && typeSettings?.member_useStringCache != null && memberSettings?.member_useStringCache == null)
            {
                memberSettings = new BaseTypeSettings { member_useStringCache = typeSettings.member_useStringCache }.MergeOnto(memberSettings);
            }

            void AddReader(string fieldName)
            {
                ByteSegment preparedName = new ByteSegment(JsonNameEscaping.EscapedUtf8(fieldName), true);
                Func<T, T> fieldReader = this.InvokeGenericMethod<Func<T, T>>(nameof(CreateItemFieldWriter), new Type[] { itemType, fieldType, itemType }, memberInfo, preparedName, memberSettings);
                indexLookup[preparedName] = fieldReaders.Count;
                fieldReaders.Add((preparedName, fieldReader));
            }

            if (backingFieldMode != Settings.BackingFieldMode.TryPropertyNameOnly) AddReader(name);
            if (propertyName != null && backingFieldMode != Settings.BackingFieldMode.TryBackingFieldNameOnly) AddReader(propertyName);

            if (!childrenMustWriteRefPath && GetCachedTypeReader(fieldType, memberSettings).WriteRefPath) childrenMustWriteRefPath = true;
        }

        return (indexLookup, fieldReaders, childrenMustWriteRefPath);
    }

    private List<MemberInfo> CreateMemberInfosList(Type itemType, DataAccess dataAccess)
    {
        var memberInfos = new List<MemberInfo>();
        if (dataAccess == DataAccess.PublicFieldsAndProperties)
        {
            memberInfos.AddRange(itemType.GetPropertiesInDeclarationOrder(BindingFlags.Public | BindingFlags.Instance)
                .Where(prop => prop.SetMethod != null && !prop.IsDefined(typeof(JsonIgnoreAttribute), true)));
            memberInfos.AddRange(itemType.GetFieldsInDeclarationOrder(BindingFlags.Public | BindingFlags.Instance)
                .Where(field => !field.IsDefined(typeof(JsonIgnoreAttribute), true)));

            memberInfos.AddRange(itemType.GetPropertiesInDeclarationOrder(BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(prop => prop.SetMethod != null && prop.IsDefined(typeof(JsonIncludeAttribute), true)));
            memberInfos.AddRange(itemType.GetFieldsInDeclarationOrder(BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(field => field.IsDefined(typeof(JsonIncludeAttribute), true)));
        }
        else
        {
            memberInfos.AddRange(itemType.GetFieldsInDeclarationOrder(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .Where(field => !field.IsDefined(typeof(JsonIgnoreAttribute), true)));
            Type t = itemType.BaseType;
            while (t != null)
            {
                memberInfos.AddRange(t.GetFieldsInDeclarationOrder(BindingFlags.NonPublic | BindingFlags.Instance)
                    .Where(baseField => !baseField.IsDefined(typeof(JsonIgnoreAttribute), true) && !memberInfos.Any(field => field.Name == baseField.Name)));
                t = t.BaseType;
            }

            // Get-only properties cannot be set (their backing fields are already part of the field list).
            memberInfos.AddRange(itemType.GetPropertiesInDeclarationOrder(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .Where(prop => prop.SetMethod != null && prop.IsDefined(typeof(JsonIncludeAttribute), true)));
            t = itemType.BaseType;
            while (t != null)
            {
                memberInfos.AddRange(t.GetPropertiesInDeclarationOrder(BindingFlags.NonPublic | BindingFlags.Instance)
                    .Where(baseProp => baseProp.SetMethod != null && baseProp.IsDefined(typeof(JsonIncludeAttribute), true) && !memberInfos.Any(field => field.Name == baseProp.Name)));
                t = t.BaseType;
            }
        }

        // Members whose type can not be represented (pointers, ref structs, ...) are skipped silently,
        // as if they were marked with JsonIgnore. Matching JSON fields are treated as unknown fields.
        memberInfos.RemoveAll(m => !GetFieldOrPropertyType(m).CanBeGenericArgument());
        return memberInfos;
    }

    private Func<C, C> CreateItemFieldWriter<T, V, C>(MemberInfo memberInfo, ByteSegment fieldName, BaseTypeSettings memberSettings) where T : C
    {
        Type itemType = typeof(T);
        Type fieldType = typeof(V);

        if (memberInfo is FieldInfo fieldInfo)
        {
            if (fieldInfo.IsInitOnly) // Check if the field is read-only
            {
                // Handle read-only fields
                return CreateFieldWriterForInitOnlyFields<T, V, C>(fieldInfo, fieldName, memberSettings);
            }
            else
            {
                // Use expression tree for normal writable field
                return CreateFieldWriterUsingExpression<T, V, C>(fieldInfo, fieldName, memberSettings);
            }
        }
        else if (memberInfo is PropertyInfo propertyInfo)
        {
            if (propertyInfo.CanWrite)
            {
                // Includes init-only properties in current runtime behavior:
                // init accessors are reported as writable here.
                // Use expression tree for writable property
                return CreatePropertyWriterUsingExpression<T, V, C>(propertyInfo, fieldName, memberSettings);
            }
        }

        throw new InvalidOperationException("MemberInfo must be a writable field, property, or init-only property.");
    }

    private Func<C, C> CreateFieldWriterForInitOnlyFields<T, V, C>(FieldInfo fieldInfo, ByteSegment fieldName, BaseTypeSettings memberSettings) where T : C
    {
        Type itemType = typeof(T);
        Type fieldType = typeof(V);
        var fieldTypeReader = GetCachedTypeReader(fieldType, memberSettings);

        if (itemType.IsValueType)
        {
            if (fieldTypeReader.CanBePopulated)
            {
                return parentItem =>
                {
                    V value = (V)fieldInfo.GetValue(parentItem); // TODO: can be optimized via Expression
                    value = fieldTypeReader.ReadFieldValue<V>(fieldName, value);
                    var boxedItem = (object)parentItem;
                    fieldInfo.SetValue(boxedItem, value);
                    parentItem = (T)boxedItem;
                    return parentItem;
                };
            }
            else
            {
                if (fieldTypeReader.IsNoCheckPossible<V>())
                {
                    if (typeof(V) == typeof(string))
                    {
                        if (CheckUseStringCache(memberSettings)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, StringReader_WithStringCache_Strategy, string>(fieldInfo, fieldTypeReader);
                        else return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, StringReader_WithoutStringCache_Strategy, string>(fieldInfo, fieldTypeReader);
                    }
                    if (typeof(V) == typeof(char)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, CharReaderStrategy, char>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(sbyte)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, SByteReaderStrategy, sbyte>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(byte)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, ByteReaderStrategy, byte>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(short)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, Int16ReaderStrategy, short>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(ushort)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, UInt16ReaderStrategy, ushort>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(int)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, Int32ReaderStrategy, int>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(uint)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, UInt32ReaderStrategy, uint>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(long)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, Int64ReaderStrategy, long>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(ulong)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, UInt64ReaderStrategy, ulong>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(float)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, FloatReaderStrategy, float>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(double)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, DoubleReaderStrategy, double>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(bool)) return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, BoolReaderStrategy, bool>(fieldInfo, fieldTypeReader);
                    return CreateInitOnlyValueFieldWriterViaStrategy<T, V, C, GenericReaderStrategy<V>, V>(fieldInfo, fieldTypeReader);
                }
                else
                {
                    return parentItem =>
                    {
                        V value = fieldTypeReader.ReadFieldValue<V>(fieldName);
                        var boxedItem = (object)parentItem;
                        fieldInfo.SetValue(boxedItem, value);
                        parentItem = (T)boxedItem;
                        return parentItem;
                    };
                }
            }
        }
        else
        {
            if (fieldTypeReader.CanBePopulated)
            {
                return parentItem =>
                {
                    V value = (V)fieldInfo.GetValue(parentItem); // TODO: can be optimized via Expression
                    value = fieldTypeReader.ReadFieldValue<V>(fieldName, value);
                    fieldInfo.SetValue(parentItem, value);
                    return parentItem;
                };
            }
            else
            {
                if (fieldTypeReader.IsNoCheckPossible<V>())
                {
                    if (typeof(V) == typeof(string))
                    {
                        if (CheckUseStringCache(memberSettings)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, StringReader_WithStringCache_Strategy, string>(fieldInfo, fieldTypeReader);
                        else return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, StringReader_WithoutStringCache_Strategy, string>(fieldInfo, fieldTypeReader);
                    }
                    if (typeof(V) == typeof(char)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, CharReaderStrategy, char>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(sbyte)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, SByteReaderStrategy, sbyte>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(byte)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, ByteReaderStrategy, byte>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(short)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, Int16ReaderStrategy, short>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(ushort)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, UInt16ReaderStrategy, ushort>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(int)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, Int32ReaderStrategy, int>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(uint)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, UInt32ReaderStrategy, uint>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(long)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, Int64ReaderStrategy, long>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(ulong)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, UInt64ReaderStrategy, ulong>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(float)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, FloatReaderStrategy, float>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(double)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, DoubleReaderStrategy, double>(fieldInfo, fieldTypeReader);
                    if (typeof(V) == typeof(bool)) return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, BoolReaderStrategy, bool>(fieldInfo, fieldTypeReader);
                    return CreateInitOnlyObjFieldWriterViaStrategy<T, V, C, GenericReaderStrategy<V>, V>(fieldInfo, fieldTypeReader);
                }
                else
                {
                    return parentItem =>
                    {
                        V value = fieldTypeReader.ReadFieldValue<V>(fieldName);
                        fieldInfo.SetValue(parentItem, value);
                        return parentItem;
                    };
                }
            }
        }
    }

    private Func<C, C> CreateFieldWriterUsingExpression<T, V, C>(FieldInfo fieldInfo, ByteSegment fieldName, BaseTypeSettings memberSettings) where T : C
    {
        Type itemType = typeof(T);
        Type fieldType = typeof(V);
        var fieldTypeReader = GetCachedTypeReader(fieldType, memberSettings);

        var target = Expression.Parameter(itemType, "target");
        var value = Expression.Parameter(fieldType, "value");
        var memberAccess = Expression.Field(target, fieldInfo);

        if (itemType.IsValueType)
        {
            // Create an expression to set the field value on the struct
            var assignExpression = Expression.Assign(memberAccess, value);

            // Create a block expression that modifies the struct
            var body = Expression.Block(
                assignExpression,
                target // Return the modified struct
            );

            var lambdaSetter = Expression.Lambda<Func<T, V, T>>(body, target, value);
            var setValueAndReturn = lambdaSetter.Compile();

            var lambdaGetter = Expression.Lambda<Func<T, V>>(memberAccess, target);
            Func<T, V> getValue = lambdaGetter.Compile();

            if (fieldTypeReader.CanBePopulated)
            {
                return parentItem =>
                {
                    V fieldValue = getValue((T)parentItem);
                    fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName, fieldValue);
                    parentItem = setValueAndReturn((T)parentItem, fieldValue);
                    return parentItem;
                };
            }
            else
            {
                if (fieldTypeReader.IsNoCheckPossible<V>())
                {
                    if (typeof(V) == typeof(string))
                    {
                        if (CheckUseStringCache(memberSettings)) return CreateValueFieldWriterViaStrategy<T, V, C, StringReader_WithStringCache_Strategy, string>(setValueAndReturn, fieldTypeReader);
                        else return CreateValueFieldWriterViaStrategy<T, V, C, StringReader_WithoutStringCache_Strategy, string>(setValueAndReturn, fieldTypeReader);
                    }
                    if (typeof(V) == typeof(char)) return CreateValueFieldWriterViaStrategy<T, V, C, CharReaderStrategy, char>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(sbyte)) return CreateValueFieldWriterViaStrategy<T, V, C, SByteReaderStrategy, sbyte>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(byte)) return CreateValueFieldWriterViaStrategy<T, V, C, ByteReaderStrategy, byte>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(short)) return CreateValueFieldWriterViaStrategy<T, V, C, Int16ReaderStrategy, short>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(ushort)) return CreateValueFieldWriterViaStrategy<T, V, C, UInt16ReaderStrategy, ushort>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(int)) return CreateValueFieldWriterViaStrategy<T, V, C, Int32ReaderStrategy, int>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(uint)) return CreateValueFieldWriterViaStrategy<T, V, C, UInt32ReaderStrategy, uint>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(long)) return CreateValueFieldWriterViaStrategy<T, V, C, Int64ReaderStrategy, long>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(ulong)) return CreateValueFieldWriterViaStrategy<T, V, C, UInt64ReaderStrategy, ulong>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(float)) return CreateValueFieldWriterViaStrategy<T, V, C, FloatReaderStrategy, float>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(double)) return CreateValueFieldWriterViaStrategy<T, V, C, DoubleReaderStrategy, double>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(bool)) return CreateValueFieldWriterViaStrategy<T, V, C, BoolReaderStrategy, bool>(setValueAndReturn, fieldTypeReader);
                    return CreateValueFieldWriterViaStrategy<T, V, C, GenericReaderStrategy<V>, V>(setValueAndReturn, fieldTypeReader);
                }
                else
                {
                    return parentItem =>
                    {
                        V fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName);
                        parentItem = setValueAndReturn((T)parentItem, fieldValue);
                        return parentItem;
                    };
                }
            }
        }
        else
        {
            BinaryExpression assignExpression = Expression.Assign(memberAccess, value);
            var lambdaSetter = Expression.Lambda<Action<T, V>>(assignExpression, target, value);
            Action<T, V> setValue = lambdaSetter.Compile();

            var lambdaGetter = Expression.Lambda<Func<T, V>>(memberAccess, target);
            Func<T, V> getValue = lambdaGetter.Compile();
            if (fieldTypeReader.CanBePopulated)
            {
                return parentItem =>
                {
                    V fieldValue = getValue((T)parentItem);
                    fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName, fieldValue);
                    setValue((T)parentItem, fieldValue);
                    return parentItem;
                };
            }
            else
            {
                if (fieldTypeReader.IsNoCheckPossible<V>())
                {
                    if (typeof(V) == typeof(string))
                    {
                        if (CheckUseStringCache(memberSettings)) return CreateObjFieldWriterViaStrategy<T, V, C, StringReader_WithStringCache_Strategy, string>(setValue, fieldTypeReader);
                        else return CreateObjFieldWriterViaStrategy<T, V, C, StringReader_WithoutStringCache_Strategy, string>(setValue, fieldTypeReader);
                    }
                    if (typeof(V) == typeof(char)) return CreateObjFieldWriterViaStrategy<T, V, C, CharReaderStrategy, char>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(sbyte)) return CreateObjFieldWriterViaStrategy<T, V, C, SByteReaderStrategy, sbyte>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(byte)) return CreateObjFieldWriterViaStrategy<T, V, C, ByteReaderStrategy, byte>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(short)) return CreateObjFieldWriterViaStrategy<T, V, C, Int16ReaderStrategy, short>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(ushort)) return CreateObjFieldWriterViaStrategy<T, V, C, UInt16ReaderStrategy, ushort>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(int)) return CreateObjFieldWriterViaStrategy<T, V, C, Int32ReaderStrategy, int>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(uint)) return CreateObjFieldWriterViaStrategy<T, V, C, UInt32ReaderStrategy, uint>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(long)) return CreateObjFieldWriterViaStrategy<T, V, C, Int64ReaderStrategy, long>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(ulong)) return CreateObjFieldWriterViaStrategy<T, V, C, UInt64ReaderStrategy, ulong>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(float)) return CreateObjFieldWriterViaStrategy<T, V, C, FloatReaderStrategy, float>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(double)) return CreateObjFieldWriterViaStrategy<T, V, C, DoubleReaderStrategy, double>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(bool)) return CreateObjFieldWriterViaStrategy<T, V, C, BoolReaderStrategy, bool>(setValue, fieldTypeReader);
                    return CreateObjFieldWriterViaStrategy<T, V, C, GenericReaderStrategy<V>, V>(setValue, fieldTypeReader);
                }
                else
                {
                    return parentItem =>
                    {
                        V fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName);
                        setValue((T)parentItem, fieldValue);
                        return parentItem;
                    };
                }
            }
        }
    }

    private bool CheckUseStringCache(BaseTypeSettings memberSettings)
    {
        if (memberSettings?.member_useStringCache == null) return useStringCache;
        return memberSettings.member_useStringCache.Value;
    }

    private bool CheckUseStringCache(BaseTypeSettings elementSettings, BaseTypeSettings containerSettings)
    {
        if (elementSettings?.member_useStringCache != null) return elementSettings.member_useStringCache.Value;
        return CheckUseStringCache(containerSettings);
    }

    // Element settings that only override string caching still allow the specialized (no-check) collection readers.
    private static bool IsOnlyStringCacheOverride(BaseTypeSettings s) =>
        s.member_useStringCache != null &&
        s.mappedType == null && s.multiOptionMappedTypes.Count == 0 &&
        s.dataAccess == null && s.backingFieldMode == null && s.enableReferenceResolution == null &&
        s.applyProposedTypes == null && s.populateAsMember == null && s.castObjectArrayToCommonTypeArray == null &&
        s.allowUninitializedObjectCreation == null && s.unknownFieldPolicy == null &&
        s.constructor == null && s.collectionConstructor == null && s.customTypeReader == null &&
        s.memberSettingsDict.Count == 0 && s.elementSettings == null && s.recursiveSettings == null && s.keyParser == null;

    private Func<C, C> CreatePropertyWriterUsingExpression<T, V, C>(PropertyInfo propertyInfo, ByteSegment fieldName, BaseTypeSettings memberSettings) where T : C
    {
        Type itemType = typeof(T);
        Type fieldType = typeof(V);

        var fieldTypeReader = GetCachedTypeReader(fieldType, memberSettings);

        var target = Expression.Parameter(itemType, "target");
        var value = Expression.Parameter(fieldType, "value");
        var memberAccess = Expression.Property(target, propertyInfo);

        if (itemType.IsValueType)
        {
            // Create an expression to set the field value on the struct
            var assignExpression = Expression.Assign(memberAccess, value);

            // Create a block expression that modifies the struct
            var body = Expression.Block(
                assignExpression,
                target // Return the modified struct
            );

            var lambdaSetter = Expression.Lambda<Func<T, V, T>>(body, target, value);
            var setValueAndReturn = lambdaSetter.Compile();

            var lambdaGetter = Expression.Lambda<Func<T, V>>(memberAccess, target);
            Func<T, V> getValue = lambdaGetter.Compile();

            if (fieldTypeReader.CanBePopulated && propertyInfo.CanRead)
            {
                return parentItem =>
                {
                    V fieldValue = getValue((T)parentItem);
                    fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName, fieldValue);
                    parentItem = setValueAndReturn((T)parentItem, fieldValue);
                    return parentItem;
                };
            }
            else
            {
                if (fieldTypeReader.IsNoCheckPossible<V>())
                {

                    if (typeof(V) == typeof(string))
                    {
                        if (CheckUseStringCache(memberSettings)) return CreateValueFieldWriterViaStrategy<T, V, C, StringReader_WithStringCache_Strategy, string>(setValueAndReturn, fieldTypeReader);
                        else return CreateValueFieldWriterViaStrategy<T, V, C, StringReader_WithoutStringCache_Strategy, string>(setValueAndReturn, fieldTypeReader);
                    }
                    if (typeof(V) == typeof(char)) return CreateValueFieldWriterViaStrategy<T, V, C, CharReaderStrategy, char>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(sbyte)) return CreateValueFieldWriterViaStrategy<T, V, C, SByteReaderStrategy, sbyte>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(byte)) return CreateValueFieldWriterViaStrategy<T, V, C, ByteReaderStrategy, byte>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(short)) return CreateValueFieldWriterViaStrategy<T, V, C, Int16ReaderStrategy, short>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(ushort)) return CreateValueFieldWriterViaStrategy<T, V, C, UInt16ReaderStrategy, ushort>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(int)) return CreateValueFieldWriterViaStrategy<T, V, C, Int32ReaderStrategy, int>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(uint)) return CreateValueFieldWriterViaStrategy<T, V, C, UInt32ReaderStrategy, uint>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(long)) return CreateValueFieldWriterViaStrategy<T, V, C, Int64ReaderStrategy, long>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(ulong)) return CreateValueFieldWriterViaStrategy<T, V, C, UInt64ReaderStrategy, ulong>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(float)) return CreateValueFieldWriterViaStrategy<T, V, C, FloatReaderStrategy, float>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(double)) return CreateValueFieldWriterViaStrategy<T, V, C, DoubleReaderStrategy, double>(setValueAndReturn, fieldTypeReader);
                    if (typeof(V) == typeof(bool)) return CreateValueFieldWriterViaStrategy<T, V, C, BoolReaderStrategy, bool>(setValueAndReturn, fieldTypeReader);
                    return CreateValueFieldWriterViaStrategy<T, V, C, GenericReaderStrategy<V>, V>(setValueAndReturn, fieldTypeReader);
                }
                else
                {
                    return parentItem =>
                    {
                        V fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName);
                        parentItem = setValueAndReturn((T)parentItem, fieldValue);
                        return parentItem;
                    };
                }
            }
        }
        else
        {
            BinaryExpression assignExpression = Expression.Assign(memberAccess, value);
            var lambdaSetter = Expression.Lambda<Action<T, V>>(assignExpression, target, value);
            Action<T, V> setValue = lambdaSetter.Compile();

            var lambdaGetter = Expression.Lambda<Func<T, V>>(memberAccess, target);
            Func<T, V> getValue = lambdaGetter.Compile();

            if (fieldTypeReader.CanBePopulated && propertyInfo.CanRead)
            {
                return parentItem =>
                {
                    V fieldValue = getValue((T)parentItem);
                    fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName, fieldValue);
                    setValue((T)parentItem, fieldValue);
                    return parentItem;
                };
            }
            else
            {
                if (fieldTypeReader.IsNoCheckPossible<V>())
                {
                    if (typeof(V) == typeof(string))
                    {
                        if (CheckUseStringCache(memberSettings)) return CreateObjFieldWriterViaStrategy<T, V, C, StringReader_WithStringCache_Strategy, string>(setValue, fieldTypeReader);
                        else return CreateObjFieldWriterViaStrategy<T, V, C, StringReader_WithoutStringCache_Strategy, string>(setValue, fieldTypeReader);
                    }
                    if (typeof(V) == typeof(char)) return CreateObjFieldWriterViaStrategy<T, V, C, CharReaderStrategy, char>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(sbyte)) return CreateObjFieldWriterViaStrategy<T, V, C, SByteReaderStrategy, sbyte>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(byte)) return CreateObjFieldWriterViaStrategy<T, V, C, ByteReaderStrategy, byte>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(short)) return CreateObjFieldWriterViaStrategy<T, V, C, Int16ReaderStrategy, short>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(ushort)) return CreateObjFieldWriterViaStrategy<T, V, C, UInt16ReaderStrategy, ushort>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(int)) return CreateObjFieldWriterViaStrategy<T, V, C, Int32ReaderStrategy, int>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(uint)) return CreateObjFieldWriterViaStrategy<T, V, C, UInt32ReaderStrategy, uint>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(long)) return CreateObjFieldWriterViaStrategy<T, V, C, Int64ReaderStrategy, long>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(ulong)) return CreateObjFieldWriterViaStrategy<T, V, C, UInt64ReaderStrategy, ulong>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(float)) return CreateObjFieldWriterViaStrategy<T, V, C, FloatReaderStrategy, float>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(double)) return CreateObjFieldWriterViaStrategy<T, V, C, DoubleReaderStrategy, double>(setValue, fieldTypeReader);
                    if (typeof(V) == typeof(bool)) return CreateObjFieldWriterViaStrategy<T, V, C, BoolReaderStrategy, bool>(setValue, fieldTypeReader);
                    return CreateObjFieldWriterViaStrategy<T, V, C, GenericReaderStrategy<V>, V>(setValue, fieldTypeReader);
                }
                else
                {
                    return parentItem =>
                    {
                        V fieldValue = fieldTypeReader.ReadFieldValue<V>(fieldName);
                        setValue((T)parentItem, fieldValue);
                        return parentItem;
                    };
                }
            }
        }
    }

    private TypeReaderInitializer CreateArrayTypeReader(Type arrayType, CachedTypeReader cachedTypeReader)
    {
        if (arrayType == typeof(byte[]))
        {
            return CreateByteArrayTypeReader(cachedTypeReader);
        }
        else if (arrayType.GetArrayRank() > 1)
        {
            return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateMultiDimArrayTypeReader), new Type[] { arrayType, arrayType.GetElementType() }, cachedTypeReader);
        }
        else if (!cachedTypeReader.ResolveRefs &&
                 GetElementSettings(arrayType.GetElementType(), cachedTypeReader.TypeSettings) == null &&                 
                 TryCreateNumberContainerReader(arrayType.GetElementType(), false, cachedTypeReader, out var integerInitializer))
        {
            return integerInitializer;
        }
        else
        {
            return this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericArrayTypeReader), new Type[] { arrayType.GetElementType() }, cachedTypeReader);
        }
    }

    /// <summary>
    /// Creates a reader for multi-dimensional arrays (e.g. int[,]), which are represented as nested JSON arrays.
    /// The JSON is read via the reader of the equivalent jagged array type (e.g. int[][]) and then copied
    /// into the rectangular array. Non-rectangular input fails.
    /// </summary>
    private TypeReaderInitializer CreateMultiDimArrayTypeReader<T, E>(CachedTypeReader cachedTypeReader) where T : class
    {
        int rank = typeof(T).GetArrayRank();
        Type jaggedType = typeof(E);
        for (int i = 0; i < rank; i++) jaggedType = jaggedType.MakeArrayType();
        CachedTypeReader jaggedReader = null;
#if NET6_0_OR_GREATER
        Action<Array, int[], E> setElement = null;
#else
        // Typed setter avoiding the boxing of Array.SetValue, compiled once per reader.
        var arrayParam = Expression.Parameter(typeof(Array));
        var indicesParam = Expression.Parameter(typeof(int[]));
        var valueParam = Expression.Parameter(typeof(E));
        var indexExpressions = new Expression[rank];
        for (int d = 0; d < rank; d++) indexExpressions[d] = Expression.ArrayIndex(indicesParam, Expression.Constant(d));
        var access = Expression.ArrayAccess(Expression.Convert(arrayParam, typeof(T)), indexExpressions);
        Action<Array, int[], E> setElement = Expression.Lambda<Action<Array, int[], E>>(Expression.Assign(access, valueParam), arrayParam, indicesParam, valueParam).Compile();
#endif

        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            if (jaggedReader == null) jaggedReader = GetCachedTypeReader(jaggedType, cachedTypeReader.TypeSettings);
            Array jagged = jaggedReader.ReadValue_IgnoreProposed<object>() as Array;
            if (jagged == null) return default;

            int[] lengths = new int[rank];
            Array level = jagged;
            for (int d = 0; d < rank; d++)
            {
                lengths[d] = level.Length;
                if (d + 1 < rank) level = level.Length > 0 ? (Array)level.GetValue(0) : null;
                if (level == null) break;
            }

            Array result = Array.CreateInstance(typeof(E), lengths);
            int[] indices = new int[rank];
            int flatIndex = 0;
            CopyJaggedToMultiDim<E>(jagged, result, lengths, indices, 0, ref flatIndex, setElement);
            return (T)(object)result;
        };

        return TypeReaderInitializer.Create(this, reader, null, false, cachedTypeReader.TypeSettings);
    }

    /// <summary>
    /// Copies the jagged source into the rectangular target without boxing: on .NET 6+ each leaf row is
    /// block-copied into the contiguous array data, otherwise the compiled multi-index setter is used
    /// (<paramref name="setElement"/> is null and unused on .NET 6+).
    /// </summary>
    private static void CopyJaggedToMultiDim<E>(Array source, Array target, int[] lengths, int[] indices, int dimension, ref int flatIndex, Action<Array, int[], E> setElement)
    {
        if (source == null || source.Length != lengths[dimension]) throw new Exception("Failed reading multi-dimensional Array: input is not rectangular");
        if (dimension == lengths.Length - 1)
        {
            E[] leaf = (E[])source;
#if NET6_0_OR_GREATER
            ref E first = ref System.Runtime.CompilerServices.Unsafe.As<byte, E>(ref MemoryMarshal.GetArrayDataReference(target));
            leaf.AsSpan().CopyTo(MemoryMarshal.CreateSpan(ref System.Runtime.CompilerServices.Unsafe.Add(ref first, flatIndex), leaf.Length));
#else
            for (int i = 0; i < leaf.Length; i++)
            {
                indices[dimension] = i;
                setElement(target, indices, leaf[i]);
            }
#endif
            flatIndex += leaf.Length;
            return;
        }
        for (int i = 0; i < source.Length; i++)
        {
            indices[dimension] = i;
            CopyJaggedToMultiDim<E>((Array)source.GetValue(i), target, lengths, indices, dimension + 1, ref flatIndex, setElement);
        }
    }


    /// <summary>
    /// Creates a reader that uses the shared number bulk parser for the given element type, either
    /// producing an array or a <see cref="List{T}"/>. Returns false for non-number element types.
    /// </summary>
    private bool TryCreateNumberContainerReader(Type elementType, bool asList, CachedTypeReader cachedTypeReader, out TypeReaderInitializer initializer)
    {
        Type parserType = null;
        if (elementType == typeof(sbyte)) parserType = typeof(SByteElementParser);
        else if (elementType == typeof(byte)) parserType = typeof(ByteElementParser);
        else if (elementType == typeof(short)) parserType = typeof(Int16ElementParser);
        else if (elementType == typeof(ushort)) parserType = typeof(UInt16ElementParser);
        else if (elementType == typeof(int)) parserType = typeof(Int32ElementParser);
        else if (elementType == typeof(uint)) parserType = typeof(UInt32ElementParser);
        else if (elementType == typeof(long)) parserType = typeof(Int64ElementParser);
        else if (elementType == typeof(ulong)) parserType = typeof(UInt64ElementParser);
        else if (elementType == typeof(double)) parserType = typeof(DoubleElementParser);
        else if (elementType == typeof(float)) parserType = typeof(SingleElementParser);

        if (parserType == null)
        {
            initializer = null;
            return false;
        }

        string methodName = asList ? nameof(CreateNumberListTypeReader) : nameof(CreateNumberArrayTypeReader);
        initializer = this.InvokeGenericMethod<TypeReaderInitializer>(methodName, new Type[] { elementType, parserType }, cachedTypeReader);
        return true;
    }

    private TypeReaderInitializer CreateNumberArrayTypeReader<E, TParser>(CachedTypeReader cachedTypeReader)
        where E : struct
        where TParser : struct, INumberElementParser<E>
    {
        // The specialized number-array reader does not set reference paths for the created container,
        // so it may only be used when reference resolution is not required.
        var scratch = new NumberScratch<E>();
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            return ReadArrayFromNumbers<E, TParser>(scratch);
        };

        return TypeReaderInitializer.Create(this, reader, null, false, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateNumberListTypeReader<E, TParser>(CachedTypeReader cachedTypeReader)
        where E : struct
        where TParser : struct, INumberElementParser<E>
    {
        var scratch = new NumberScratch<E>();
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            return ReadListFromNumbers<E, TParser>(scratch);
        };

        return TypeReaderInitializer.Create(this, reader, null, false, cachedTypeReader.TypeSettings);
    }

    private TypeReaderInitializer CreateGenericArrayTypeReader<E>(CachedTypeReader cachedTypeReader)
    {
        var pool = new Pool<List<E>>(() => new List<E>(), l => l.Clear(), 10, false);

        var elementTypeReader = GetCachedTypeReaderForElement(typeof(E), cachedTypeReader.TypeSettings);
        var arrayElementSettings = GetElementSettings(typeof(E), cachedTypeReader.TypeSettings);
        if ((arrayElementSettings == null || IsOnlyStringCacheOverride(arrayElementSettings)) && elementTypeReader.IsNoCheckPossible<E>())
        {
            if (typeof(E) == typeof(string))
            {
                return CreateStringArrayTypeReader(CheckUseStringCache(arrayElementSettings, cachedTypeReader.TypeSettings), cachedTypeReader);
            }
            if (typeof(E) == typeof(char)) return CreateGenericArrayTypeReaderViaStrategy<E, CharReaderStrategy, char>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(sbyte)) return CreateGenericArrayTypeReaderViaStrategy<E, SByteReaderStrategy, sbyte>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(byte)) return CreateGenericArrayTypeReaderViaStrategy<E, ByteReaderStrategy, byte>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(short)) return CreateGenericArrayTypeReaderViaStrategy<E, Int16ReaderStrategy, short>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(ushort)) return CreateGenericArrayTypeReaderViaStrategy<E, UInt16ReaderStrategy, ushort>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(int)) return CreateGenericArrayTypeReaderViaStrategy<E, Int32ReaderStrategy, int>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(uint)) return CreateGenericArrayTypeReaderViaStrategy<E, UInt32ReaderStrategy, uint>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(long)) return CreateGenericArrayTypeReaderViaStrategy<E, Int64ReaderStrategy, long>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(ulong)) return CreateGenericArrayTypeReaderViaStrategy<E, UInt64ReaderStrategy, ulong>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(bool)) return CreateGenericArrayTypeReaderViaStrategy<E, BoolReaderStrategy, bool>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(float)) return CreateGenericArrayTypeReaderViaStrategy<E, FloatReaderStrategy, float>(elementTypeReader, pool, cachedTypeReader);
            if (typeof(E) == typeof(double)) return CreateGenericArrayTypeReaderViaStrategy<E, DoubleReaderStrategy, double>(elementTypeReader, pool, cachedTypeReader);
            return CreateGenericArrayTypeReaderViaStrategy<E, GenericReaderStrategy<E>, E>(elementTypeReader, pool, cachedTypeReader);
        }
        else
        {
            var elementReaderPool = new Pool<ElementReader<E>>(() => new ElementReader<E>(this, elementTypeReader), l => l.Reset(), 10, false);
            bool setItemRef = elementTypeReader.ResolveRefs;
            var reader = () =>
            {
                if (TryReadNullValue()) return default;
                byte b = buffer.CurrentByte;
                if (b != '[') throw new Exception("Failed reading Array");
                if (!buffer.TryNextByte()) throw new Exception("Failed reading Array");
                List<E> elementBuffer = pool.Take();
                var elementReader = elementReaderPool.Take();
                elementBuffer.AddRange(elementReader);
                E[] item = elementBuffer.ToArray();
                //TODO: Too late... the elements may already reference the item,
                //so we would need to set the ref path for them as well.
                //We should set the ref path for the item before reading the elements, but then we cannot use the constructor taking the element list,
                //so we would need to use a parameterless constructor and add the elements to the collection after setting the ref path.                
                if (setItemRef) SetRefInCurrentItemInfo(item);
                pool.Return(elementBuffer);
                elementReaderPool.Return(elementReader);
                if (buffer.CurrentByte != ']') throw new Exception("Failed reading Array");
                buffer.TryNextByte();
                return item;
            };

            return TypeReaderInitializer.Create(this, reader, null, elementTypeReader.WriteRefPath, cachedTypeReader.TypeSettings);
        }
    }

    private bool TryCreateEnumerableTypeReader(Type itemType, CachedTypeReader cachedTypeReader, out TypeReaderInitializer initializer)
    {
        // Exact List<T> of a supported number type, without reference tracking or a custom collection
        // constructor: parse in bulk into reusable scratch storage and create the final list with its exact size.
        if (!cachedTypeReader.ResolveRefs && // The bulk reader does not set reference paths
            itemType.IsGenericType && itemType.GetGenericTypeDefinition() == typeof(List<>) &&
            cachedTypeReader.TypeSettings?.collectionConstructor == null &&
            GetElementSettings(itemType.GetGenericArguments()[0], cachedTypeReader.TypeSettings) == null &&
            TryCreateNumberContainerReader(itemType.GetGenericArguments()[0], true, cachedTypeReader, out initializer))
        {
            return true;
        }

        // Mutable ICollection<T> with reference tracking: construct and register the target before
        // reading its elements, then add each element directly so self/cyclic references can resolve.
        if (cachedTypeReader.ResolveRefs && // We only do the special handling if required, due to reference resolution
            itemType.TryGetTypeParamsOfGenericInterface(typeof(ICollection<>), out Type elementType) &&
            this.InvokeGenericMethod<bool>(nameof(IsMutableCollectionType), [itemType, elementType], []))
        {
            initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericMutableCollectionTypeReader), [itemType, elementType], cachedTypeReader);
        }
        // Mutable non-generic IList with reference tracking: same early-registration approach, but
        // elements are read as object because no generic element type is available.
        else if(cachedTypeReader.ResolveRefs && // We only do the special handling if required, due to reference resolution
            itemType.IsAssignableTo(typeof(IList)) &&            
            this.InvokeGenericMethod<bool>(nameof(IsMutableNonGenericListType), [itemType], []))
        {
            initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateNonGenericMutableListTypeReader), [itemType], cachedTypeReader);
        }
        // Generic mutable ICollection<T> without an IEnumerable<T> constructor (e.g. a class derived from List<T>,
        // Collection<T>): the buffering reader below could not construct it, so its elements are added one by one.
        else if (cachedTypeReader.TypeSettings?.collectionConstructor == null &&
            !itemType.IsAbstract &&
            itemType.TryGetTypeParamsOfGenericInterface(typeof(ICollection<>), out elementType) &&
            itemType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [typeof(IEnumerable<>).MakeGenericType(elementType)], null) == null &&
            this.InvokeGenericMethod<bool>(nameof(IsMutableCollectionType), [itemType, elementType], []))
        {
            initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericMutableCollectionTypeReader), [itemType, elementType], cachedTypeReader);
        }
        // Generic enumerable target: buffer typed elements, then invoke the configured or discovered
        // IEnumerable<T> constructor. This also covers List<T> when no earlier special path applies.
        else if (itemType.TryGetTypeParamsOfGenericInterface(typeof(IEnumerable<>), out elementType))
        {
            initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateGenericEnumerableTypeReader), [itemType, elementType], cachedTypeReader);
        }
        // Non-generic mutable IList without an IEnumerable constructor (e.g. ArrayList): the buffering reader
        // below could not construct it, so its elements are added one by one.
        else if (itemType.IsAssignableTo(typeof(IList)) &&
            cachedTypeReader.TypeSettings?.collectionConstructor == null &&
            !itemType.IsAbstract && itemType.GetConstructor(Type.EmptyTypes) != null &&
            itemType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [typeof(IEnumerable)], null) == null &&
            this.InvokeGenericMethod<bool>(nameof(IsMutableNonGenericListType), [itemType], []))
        {
            initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateNonGenericMutableListTypeReader), [itemType], cachedTypeReader);
        }
        // Non-generic enumerable target: buffer object elements, then invoke the configured or
        // discovered IEnumerable constructor.
        else if (itemType.ImplementsInterface(typeof(IEnumerable)))
        {
            initializer = this.InvokeGenericMethod<TypeReaderInitializer>(nameof(CreateEnumerableTypeReader), [itemType], cachedTypeReader);
        }
        // The type is not a supported enumerable target.
        else
        {
            initializer = null;
            return false;
        }

        return true;
    }

    // The probes need an instance to read IsReadOnly; types that cannot be instantiated via a parameterless
    // constructor (abstract types, interfaces, types without a parameterless constructor) are reported as not mutable, so the
    // caller falls back to the buffering readers (which handle abstract placeholders and custom constructors).
    private static bool IsMutableCollectionType<T,E>() where T : ICollection<E>
    {
        if (!CanProbeInstance(typeof(T))) return false;
        T probe = (T)Activator.CreateInstance(typeof(T), nonPublic: true);
        return !probe.IsReadOnly; 
    }

    private static bool IsMutableNonGenericListType<T>() where T : IList
    {
        if (!CanProbeInstance(typeof(T))) return false;
        T probe = (T)Activator.CreateInstance(typeof(T), nonPublic: true);
        return !probe.IsReadOnly;
    }

    private static bool CanProbeInstance(Type type)
    {
        return !type.IsAbstract && !type.IsInterface && !type.ContainsGenericParameters &&
               type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null;
    }

    private TypeReaderInitializer CreateGenericMutableCollectionTypeReader<T, E>(CachedTypeReader cachedTypeReader) where T : ICollection<E>
    {
        var elementTypeReader = GetCachedTypeReaderForElement(typeof(E), cachedTypeReader.TypeSettings);
        var typeSettings = cachedTypeReader.TypeSettings;
        if (typeof(T).IsAbstract)
        {
            // For abstract types we cannot create a type reader, but we want to create a placeholder type reader that throws an exception when trying to read a value.
            // If the user wants to deserialize to an abstract type, they either have to provide a proposed type with the $type property or
            // use the type mapping in the settings.
            return TypeReaderInitializer.Create<T>(this, null, null, elementTypeReader.WriteRefPath, typeSettings);
        }

        Func<T> constructor = GetConstructor<T>(null, typeSettings);
        // Also used without reference resolution for collections lacking an IEnumerable<E> constructor.
        var setItemRef = cachedTypeReader.ResolveRefs;
        Func<T> reader = () =>
        {
            if (TryReadNullValue()) return default;
            var b = buffer.CurrentByte;
            if (b != '[') throw new Exception("Failed reading Array");
            if (!buffer.TryNextByte()) throw new Exception("Failed reading Array");
            T item = constructor();
            if (setItemRef) SetRefInCurrentItemInfo(item);
            int index = -1;
            E value;
            bool afterComma = false;
            while (true)
            {
                b = SkipWhiteSpaces();
                if (b == ']')
                {
                    if (afterComma) OnTrailingComma();
                    break;
                }
                value = elementTypeReader.ReadFieldValue<E>(GetArrayElementName(++index));
                item.Add(value);
                b = SkipWhiteSpaces();
                if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                else if (b == ']') break;
                else ThrowMissingComma(b, (byte)']');
            }
            if (buffer.CurrentByte != ']') throw new Exception("Failed reading Array");
            buffer.TryNextByte();
            return item;
        };

        return TypeReaderInitializer.Create(this, reader, null, setItemRef || elementTypeReader.WriteRefPath, typeSettings);
    }

    private TypeReaderInitializer CreateNonGenericMutableListTypeReader<T>(CachedTypeReader cachedTypeReader) where T : IList
    {
        var elementTypeReader = GetCachedTypeReaderForElement(typeof(object), cachedTypeReader.TypeSettings);
        var typeSettings = cachedTypeReader.TypeSettings;        
        if (typeof(T).IsAbstract)
        {
            // For abstract types we cannot create a type reader, but we want to create a placeholder type reader that throws an exception when trying to read a value.
            // If the user wants to deserialize to an abstract type, they either have to provide a proposed type with the $type property or
            // use the type mapping in the settings.
            return TypeReaderInitializer.Create<T>(this, null, null, true, typeSettings);
        }

        Func<T> constructor = GetConstructor<T>(null, typeSettings);
        var setItemRef = cachedTypeReader.ResolveRefs;
        Func<T> reader = () =>
        {
            if (TryReadNullValue()) return default;
            var b = buffer.CurrentByte;
            if (b != '[') throw new Exception("Failed reading Array");
            if (!buffer.TryNextByte()) throw new Exception("Failed reading Array");
            T item = constructor();
            if (setItemRef) SetRefInCurrentItemInfo(item);
            int index = -1;
            object value;
            bool afterComma = false;
            while (true)
            {
                b = SkipWhiteSpaces();
                if (b == ']')
                {
                    if (afterComma) OnTrailingComma();
                    break;
                }
                value = elementTypeReader.ReadFieldValue<object>(GetArrayElementName(++index));
                item.Add(value);
                b = SkipWhiteSpaces();
                if (b == ',') { buffer.TryNextByte(); afterComma = true; }
                else if (b == ']') break;
                else ThrowMissingComma(b, (byte)']');
            }
            if (buffer.CurrentByte != ']') throw new Exception("Failed reading Array");
            buffer.TryNextByte();
            return item;
        };

        return TypeReaderInitializer.Create(this, reader, null, true, typeSettings);
    }

    private TypeReaderInitializer CreateGenericEnumerableTypeReader<T, E>(CachedTypeReader cachedTypeReader)
    {
        var elementTypeReader = GetCachedTypeReaderForElement(typeof(E), cachedTypeReader.TypeSettings);
        var typeSettings = cachedTypeReader.TypeSettings;

        if (typeof(T).IsAbstract)
        {
            // For abstract types we cannot create a type reader, but we want to create a placeholder type reader that throws an exception when trying to read a value.
            // If the user wants to deserialize to an abstract type, they either have to provide a proposed type with the $type property or
            // use the type mapping in the settings.
            return TypeReaderInitializer.Create<T>(this, null, null, elementTypeReader.WriteRefPath, typeSettings);
        }

        Func<IEnumerable<E>, T> constructor = GetConstructor<T, IEnumerable<E>>(typeSettings);        
        Pool<List<E>> bufferPool = new Pool<List<E>>(() => new List<E>(), l => l.Clear(), 10, false);

        var enumerableElementSettings = GetElementSettings(typeof(E), typeSettings);
        if ((enumerableElementSettings == null || IsOnlyStringCacheOverride(enumerableElementSettings)) && elementTypeReader.IsNoCheckPossible<E>())
        {
            if (typeof(E) == typeof(string))
            {
                bool useCache = CheckUseStringCache(enumerableElementSettings, typeSettings);
                if (typeof(T) == typeof(List<string>) && typeSettings?.collectionConstructor == null) return CreateStringListTypeReader(useCache, cachedTypeReader);
                if (useCache) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, StringCollectionReader_WithStringCache_Strategy, string>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
                else return CreateGenericEnumerableTypeReaderViaStrategy<T, E, StringCollectionReader_WithoutStringCache_Strategy, string>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            }
            if (typeof(E) == typeof(char)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, CharReaderStrategy, char>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(sbyte)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, SByteReaderStrategy, sbyte>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(byte)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, ByteReaderStrategy, byte>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(short)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, Int16ReaderStrategy, short>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(ushort)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, UInt16ReaderStrategy, ushort>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(int)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, Int32ReaderStrategy, int>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(uint)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, UInt32ReaderStrategy, uint>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(long)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, Int64ReaderStrategy, long>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(ulong)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, UInt64ReaderStrategy, ulong>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(bool)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, BoolReaderStrategy, bool>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(float)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, FloatReaderStrategy, float>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            if (typeof(E) == typeof(double)) return CreateGenericEnumerableTypeReaderViaStrategy<T, E, DoubleReaderStrategy, double>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
            return CreateGenericEnumerableTypeReaderViaStrategy<T, E, GenericReaderStrategy<E>, E>(elementTypeReader, constructor, bufferPool, cachedTypeReader);
        }
        else
        {
            var setItemRef = elementTypeReader.ResolveRefs;
            var elementReaderPool = new Pool<ElementReader<E>>(() => new ElementReader<E>(this, elementTypeReader), l => l.Reset(), 10, false);
            var reader = () =>
            {
                if (TryReadNullValue()) return default;
                var b = buffer.CurrentByte;
                if (b != '[') throw new Exception("Failed reading Array");
                if (!buffer.TryNextByte()) throw new Exception("Failed reading Array");
                var elementReader = elementReaderPool.Take();
                List<E> elementBuffer = bufferPool.Take();
                elementBuffer.AddRange(elementReader);
                // On an exception the reader is simply not returned (the pool creates a new one).
                elementReaderPool.Return(elementReader);
                T item = constructor(elementBuffer);
                //TODO: Too late... the elements may already reference the item,
                //so we would need to set the ref path for them as well.
                //We should set the ref path for the item before reading the elements, but then we cannot use the constructor taking the element list,
                //so we would need to use a parameterless constructor and add the elements to the collection after setting the ref path.                
                if (setItemRef) SetRefInCurrentItemInfo(item);
                bufferPool.Return(elementBuffer);
                if (buffer.CurrentByte != ']') throw new Exception("Failed reading Array");
                buffer.TryNextByte();
                return item;
            };

            return TypeReaderInitializer.Create(this, reader, null, elementTypeReader.WriteRefPath, typeSettings);
        }
    }

    private TypeReaderInitializer CreateEnumerableTypeReader<T>(CachedTypeReader cachedTypeReader)
    {
        var typeSettings = cachedTypeReader.TypeSettings;
        if (typeof(T).IsAbstract)
        {
            // For abstract types we cannot create a type reader, but we want to create a placeholder type reader that throws an exception when trying to read a value.
            // If the user wants to deserialize to an abstract type, they either have to provide a proposed type with the $type property or
            // use the type mapping in the settings.
            return TypeReaderInitializer.Create<T>(this, null, null, true, typeSettings);
        }

        Func<IEnumerable, T> constructor = GetConstructor<T, IEnumerable>(typeSettings);
        Pool<List<object>> pool = new Pool<List<object>>(() => new List<object>(), l => l.Clear(), 1000, false);
        var elementTypeReader = GetCachedTypeReaderForElement(typeof(object), typeSettings);
        Pool<ElementReader<object>> elementReaderPool = new Pool<ElementReader<object>>(() => new ElementReader<object>(this, elementTypeReader), l => l.Reset(), 1000, false);
        var setItemRef = cachedTypeReader.ResolveRefs;
        var reader = () =>
        {
            if (TryReadNullValue()) return default;
            var b = buffer.CurrentByte;
            if (b != '[') throw new Exception("Failed reading Array");
            if (!buffer.TryNextByte()) throw new Exception("Failed reading Array");
            ElementReader<object> elementReader = elementReaderPool.Take();
            List<object> elementBuffer = pool.Take();
            elementBuffer.AddRange(elementReader);
            // On an exception the reader is simply not returned (the pool creates a new one).
            elementReaderPool.Return(elementReader);
            T item = constructor(elementBuffer);
            //TODO: Too late... the elements may already reference the item,
            //so we would need to set the ref path for them as well.
            //We should set the ref path for the item before reading the elements, but then we cannot use the constructor taking the element list,
            //so we would need to use a parameterless constructor and add the elements to the collection after setting the ref path.
            if (setItemRef) SetRefInCurrentItemInfo(item);
            pool.Return(elementBuffer);
            if (buffer.CurrentByte != ']') throw new Exception("Failed reading Array");
            buffer.TryNextByte();
            return item;
        };

        return TypeReaderInitializer.Create(this, reader, null, true, typeSettings);
    }


    readonly List<ByteSegment> arrayElementNameCache = new List<ByteSegment>();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ByteSegment GetArrayElementName(int index)
    {
        while (arrayElementNameCache.Count <= index)
        {
            arrayElementNameCache.Add(new ByteSegment($"[{arrayElementNameCache.Count}]".ToByteArray(), true));
        }
        return arrayElementNameCache[index];
    }

    private sealed class ElementReader<T> : IEnumerable<T>, IEnumerator<T>, IEnumerable, IEnumerator
    {
        JsonDeserializer deserializer;
        CachedTypeReader reader;
        T current = default;
        int index = -1;
        // Set by a comma and cleared by a closing bracket after an element, so a closing bracket at the
        // start of MoveNext can tell a trailing comma from an empty or regularly closed array.
        bool afterComma = false;
        readonly bool writeRefPath;

        public ElementReader(JsonDeserializer deserializer, CachedTypeReader reader)
        {
            this.deserializer = deserializer;
            writeRefPath = reader.WriteRefPath;
            this.reader = reader;
        }

        public T Current => current;

        object IEnumerator.Current => current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            byte b = deserializer.SkipWhiteSpaces();
            if (b == ']')
            {
                if (afterComma)
                {
                    afterComma = false;
                    deserializer.OnTrailingComma();
                }
                return false;
            }
            if (writeRefPath) current = reader.ReadFieldValue<T>(deserializer.GetArrayElementName(++index));
            else current = reader.ReadValue_CheckProposed<T>();
            b = deserializer.SkipWhiteSpaces();
            if (b == ',') { deserializer.buffer.TryNextByte(); afterComma = true; }
            else if (b == ']') afterComma = false;
            else ThrowMissingComma(b, (byte)']');
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reset()
        {
            index = -1;
            afterComma = false;
            current = default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            Reset();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IEnumerator<T> GetEnumerator() => this;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        IEnumerator IEnumerable.GetEnumerator() => this;
    }

    private static bool CanTypeBePopulated(Type type)
    {
        if (type.IsPrimitive || type.IsEnum || type == typeof(string)) return false;

        type = Nullable.GetUnderlyingType(type);
        if (type == null) return true;
        if (type.IsPrimitive || type.IsEnum) return false;

        return true;
    }


    private Type GetFieldOrPropertyType(MemberInfo fieldOrPropertyInfo)
    {
        if (fieldOrPropertyInfo is FieldInfo fieldInfo) return fieldInfo.FieldType;
        else if (fieldOrPropertyInfo is PropertyInfo propertyInfo) return propertyInfo.PropertyType;
        throw new Exception("Not a FieldType or PropertyType");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetRefInCurrentItemInfo(object item)
    {
#if NET5_0_OR_GREATER
        ref ItemInfo itemInfo = ref CollectionsMarshal.AsSpan(itemInfos)[currentItemInfoIndex];
        itemInfo.itemRef = item;
#else
        var itemInfo = itemInfos[currentItemInfoIndex];
        itemInfo.itemRef = item;
        itemInfos[currentItemInfoIndex] = itemInfo;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetIdInCurrentItemInfo(ByteSegment id)
    {
        anyItemIdWritten = true;
        id.EnsureHashCode();
#if NET5_0_OR_GREATER
        ref ItemInfo itemInfo = ref CollectionsMarshal.AsSpan(itemInfos)[currentItemInfoIndex];
        itemInfo.id = id;
#else
        var itemInfo = itemInfos[currentItemInfoIndex];
        itemInfo.id = id;
        itemInfos[currentItemInfoIndex] = itemInfo;
#endif
    }

    private Func<T> GetConstructor<T>(Type derivedType, BaseTypeSettings typeSettings)
    {
        Func<T> constructor = null;
        Type type = derivedType ?? typeof(T);
        if (typeSettings?.constructor != null && typeSettings.constructor is Func<T> castedConstructor) constructor = castedConstructor;        
        else if (type.IsValueType) return () => default;
        else if (!TryCompileConstructor<T>(out constructor, derivedType))
        {
            bool canUseUninitialized = (typeSettings?.allowUninitializedObjectCreation ?? settings.allowUninitializedObjectCreation) &&
                                       (typeSettings?.dataAccess ?? settings.dataAccess) == DataAccess.PublicAndPrivateFields;

            if (canUseUninitialized)
            {
                constructor = () => CreateUninitialized<T>();
            }
            else
            {
                throw new Exception(
                    $"No default constructor for type {TypeNameHelper.Shared.GetSimplifiedTypeName(type)}. " +
                    $"Either add a custom constructor in settings, or enable uninitialized creation with {nameof(DataAccess.PublicAndPrivateFields)}.");
            }
        }

        return constructor;
    }

    private Func<P, T> GetConstructor<T, P>(BaseTypeSettings typeSettings)
    {
        Func<P, T> constructor = null;
        Type type = typeof(T);
        if (typeSettings?.collectionConstructor != null && typeSettings.collectionConstructor is Func<P, T> castedConstructor) constructor = castedConstructor;        
        else if (!TryCompileConstructor(out constructor))
        {
            throw new Exception($"No constructor for type {TypeNameHelper.Shared.GetSimplifiedTypeName(type)} with parameter {TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(P))}. Use AddConstructorWithParameter in Settings.");
        }

        return constructor;
    }

    static T CreateUninitialized<T>()
    {
#if NET5_0_OR_GREATER
        return (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
#else
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
#endif
    }

    private static bool TryCompileConstructor<T>(out Func<T> constructor, Type derivedType = null)
    {
        if (derivedType == null)
        {
            derivedType = typeof(T);
        }
        else
        {
            // Ensure the derivedType is actually a subclass of T
            if (!typeof(T).IsAssignableFrom(derivedType)) throw new ArgumentException($"{derivedType.Name} is not a subclass of {typeof(T).Name}");
        }

        constructor = null; // Ensure the out parameter is initialized

        var type = derivedType;

        // Try to get the parameterless constructor, including non-public ones
        var constructorInfo = type.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            Type.EmptyTypes,
            null);

        if (constructorInfo == null)
        {
            return false; // No parameterless constructor found
        }

        // Create a new expression for the constructor
        var newExpression = Expression.New(constructorInfo);

        // Compile the lambda into a delegate
        constructor = Expression.Lambda<Func<T>>(newExpression, Array.Empty<ParameterExpression>()).Compile();

        return true;
    }

    private static bool TryCompileConstructor<T, P>(out Func<P, T> constructor, Type derivedType = null)
    {
        if (derivedType == null)
        {
            derivedType = typeof(T);
        }
        else
        {
            // Ensure the derivedType is actually a subclass of T
            if (!typeof(T).IsAssignableFrom(derivedType)) throw new ArgumentException($"{derivedType.Name} is not a subclass of {typeof(T).Name}");
        }

        constructor = null; // Ensure the out parameter is initialized

        var type = derivedType;
        var paramType = typeof(P);

        // Try to get the constructor that takes a single parameter of type P, including non-public ones
        var constructorInfo = type.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(P) },
            null);

        if (constructorInfo == null)
        {
            return false; // No matching constructor found
        }

        // Create a parameter expression for the input parameter
        var parameter = Expression.Parameter(typeof(P), "param");

        // Create a new expression for the constructor
        var newExpression = Expression.New(constructorInfo, parameter);

        // Compile the lambda into a delegate
        constructor = Expression.Lambda<Func<P, T>>(newExpression, parameter).Compile();

        return true;
    }
}


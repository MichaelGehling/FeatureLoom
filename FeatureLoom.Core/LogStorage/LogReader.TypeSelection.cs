using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using FeatureLoom.Collections;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

// Payload types covered by a query for T: T itself and all types assignable to it.
public sealed partial class LogReader
{
    // TypeSelection<T> by T.
    private readonly ConcurrentDictionary<Type, object> typeSelections = new ConcurrentDictionary<Type, object>();
    // Definitions of unregistered types of the log by name. Not added to the registry: the types can still be registered later.
    private readonly ConcurrentDictionary<string, LogPayloadType> unregisteredTypes = new ConcurrentDictionary<string, LogPayloadType>(StringComparer.Ordinal);

    /// <summary>Immutable set of the log's payload types that are assignable to <typeparamref name="T"/>, with their ids in this log.</summary>
    private sealed class TypeSelection<T>
    {
        public static readonly TypeSelection<T> Empty = new TypeSelection<T>(null, null, null, null, 0, null);

        private readonly PersistedTypeMap map;
        private readonly object registrationVersion;
        // Null if all type names were found.
        private readonly int? assemblyLoadCount;
        private readonly LogPayloadType<T> exact;
        private readonly ushort exactId;
        private readonly Dictionary<ushort, LogPayloadType> others;

        public TypeSelection(PersistedTypeMap map, object registrationVersion, int? assemblyLoadCount, LogPayloadType<T> exact, ushort exactId, Dictionary<ushort, LogPayloadType> others)
        {
            this.map = map;
            this.registrationVersion = registrationVersion;
            this.assemblyLoadCount = assemblyLoadCount;
            this.exact = exact;
            this.exactId = exactId;
            this.others = others;
            var ids = new List<ushort>();
            if (exact != null) ids.Add(exactId);
            if (others != null) ids.AddRange(others.Keys);
            Ids = ids.ToArray();
        }

        public ushort[] Ids { get; }

        public bool IsValid(PersistedTypeMap currentMap, object currentRegistrationVersion) =>
            ReferenceEquals(map, currentMap) && ReferenceEquals(registrationVersion, currentRegistrationVersion)
            && (!assemblyLoadCount.HasValue || assemblyLoadCount.Value == LogActualTypes.AssemblyLoadCount);

        public bool Contains(ushort typeId) => (exact != null && typeId == exactId) || (others != null && others.ContainsKey(typeId));

        /// <summary>False if the type was added to the log after this selection was created.</summary>
        public bool IsKnown(ushort typeId) => map != null && map.Map.TryGetName(typeId, out _);

        public bool TryDecode(ushort typeId, ByteSegment data, out T payload)
        {
            if (exact != null && typeId == exactId) return exact.Codec.TryDecode(data, out payload);
            if (others != null && others.TryGetValue(typeId, out var type) && type.TryDecodeObject(data, out object value))
            {
                payload = (T)value;
                return true;
            }
            payload = default;
            return false;
        }

        /// <summary>
        /// Restricts <paramref name="query"/> to the selected types: a single one is returned as <paramref name="typeId"/>, several are set
        /// in a copy of the query. False if no entry can match.
        /// </summary>
        public bool TryRestrict(ref LogQuery query, out ushort? typeId)
        {
            typeId = null;
            var requested = query?.TypeIds;
            if (Ids.Length == 1)
            {
                typeId = Ids[0];
                return requested == null || LogReader.Contains(requested, Ids[0]);
            }
            var ids = requested == null ? Ids : Array.FindAll(Ids, id => LogReader.Contains(requested, id));
            if (ids.Length == 0) return false;
            query = query?.Clone() ?? new LogQuery();
            query.TypeIds = ids;
            return true;
        }
    }

    /// <summary>
    /// Finds the types of the log that are assignable to <typeparamref name="T"/>: registered types, and if implicit types are allowed, also
    /// unregistered ones whose name belongs to a type of a loaded assembly.
    /// </summary>
    /// <param name="refresh">Checks for types added to the log since the last call (not needed if the type is final and known).</param>
    private TypeSelection<T> SelectTypes<T>(bool refresh = true)
    {
        var cached = typeSelections.TryGetValue(typeof(T), out object value) ? (TypeSelection<T>)value : null;
        TypeSelection<T> selection;
        if (DeclaredType<T>.IsFinal)
        {
            // Neither the definition nor the id of a type can change once both are known.
            if (cached != null) return cached;
            if (!TryResolveType(out LogPayloadType<T> payloadType, out ushort typeId)) return TypeSelection<T>.Empty;
            selection = new TypeSelection<T>(null, null, null, payloadType, typeId, null);
        }
        else
        {
            var types = PayloadTypes;
            var map = Volatile.Read(ref persistedTypes);
            if (refresh || map == null) map = GetPersistedTypes();
            object registrationVersion = types.RegistrationVersion;
            if (cached != null && cached.IsValid(map, registrationVersion)) return cached;
            selection = CreateTypeSelection<T>(types, map, registrationVersion);
        }
        typeSelections[typeof(T)] = selection;
        return selection;
    }

    private TypeSelection<T> CreateTypeSelection<T>(LogPayloadTypeRegistry types, PersistedTypeMap map, object registrationVersion)
    {
        // Read before looking for types, so types of an assembly loaded meanwhile are looked up again.
        int assemblyLoadCount = LogActualTypes.AssemblyLoadCount;
        bool hasUnknownNames = false;

        types.TryGet(out LogPayloadType<T> exact);
        ushort exactId = 0;
        bool exists = (exact != null || types.AllowImplicitTypes)
            && map.Map.TryGetId(exact?.Name ?? TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(T)), out exactId);
        exact = exists ? exact ?? types.GetOrRegister<T>() : null;

        Dictionary<ushort, LogPayloadType> others = null;
        foreach (var entry in map.Map.Entries)
        {
            if (exact != null && entry.Value == exactId) continue;
            if (!types.TryGet(entry.Key, out var type))
            {
                if (!types.AllowImplicitTypes) continue;
                if (!unregisteredTypes.TryGetValue(entry.Key, out type))
                {
                    type = LogActualTypes.TryCreateByName(entry.Key);
                    if (type == null)
                    {
                        hasUnknownNames = true;
                        continue;
                    }
                    unregisteredTypes[entry.Key] = type;
                }
                // Registered with another name: only entries with that name are read, as by a query for the type itself.
                if (types.Contains(type.PayloadType)) continue;
            }
            if (!typeof(T).IsAssignableFrom(type.PayloadType)) continue;
            others ??= new Dictionary<ushort, LogPayloadType>();
            others[entry.Value] = type;
        }
        return new TypeSelection<T>(map, registrationVersion, hasUnknownNames ? assemblyLoadCount : (int?)null, exact, exactId, others);
    }
}

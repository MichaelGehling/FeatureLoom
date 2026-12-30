using FeatureLoom.Extensions;
using FeatureLoom.Synchronization;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

namespace FeatureLoom.Helpers
{

    /// <summary>
    /// Fast, boxing-free operations for enums of any underlying type: cached names (also as UTF-8),
    /// name and number parsing, numeric conversions and flag operations.
    /// </summary>
    /// <remarks>
    /// Names of defined values are cached once per enum type. For enums marked with <see cref="FlagsAttribute"/>,
    /// the names of flag combinations (e.g. "A, C") are cached as well, up to a fixed number of distinct combinations.
    /// Further combinations and undefined values of other enums fall back to <see cref="Enum.ToString()"/>, which allocates.
    /// Numeric conversions and flag operations work on the raw value and never need a defined name.
    /// Only <see cref="ToInt(T)"/> is limited to underlying types that fit into an int (see <see cref="IsIntCompatible"/>).
    /// </remarks>
    /// <typeparam name="T">Enum type to be handled.</typeparam>
    public static class EnumHelper<T> where T:struct, Enum
    {
        /// <summary>
        /// The <see cref="TypeCode"/> of the underlying type of <typeparamref name="T"/>.
        /// </summary>
        public static readonly TypeCode UnderlyingTypeCode = Type.GetTypeCode(Enum.GetUnderlyingType(typeof(T)));

        /// <summary>
        /// True if every value fits into an <see cref="int"/> (underlying type int, short, ushort, byte or sbyte),
        /// which is required by <see cref="ToInt(T)"/>.
        /// </summary>
        public static readonly bool IsIntCompatible = UnderlyingTypeCode == TypeCode.Int32 ||
                                                      UnderlyingTypeCode == TypeCode.Int16 ||
                                                      UnderlyingTypeCode == TypeCode.UInt16 ||
                                                      UnderlyingTypeCode == TypeCode.Byte ||
                                                      UnderlyingTypeCode == TypeCode.SByte;

        /// <summary>
        /// True if <typeparamref name="T"/> is marked with <see cref="FlagsAttribute"/>.
        /// </summary>
        public static readonly bool IsFlags = typeof(T).IsDefined(typeof(FlagsAttribute), false);

        // Caches for defined values, keyed by the value as returned by ToLong (values of ulong-based
        // enums are reinterpreted, which keeps the keys unique). For enums with contiguous values the
        // arrays are used (index = value - sequentialOffset), otherwise the dictionaries.
        static volatile Dictionary<long, string> valueToName;
        static volatile Dictionary<long, byte[]> valueToUtf8Name;
        static volatile Dictionary<long, T> valueToEnum;
        static volatile string[] sequentialNames;
        static volatile byte[][] sequentialUtf8Names;

        // Names sorted by their UTF-8 bytes, so a name can be resolved directly from UTF-8
        // input without allocating a string first. Entries are ordered by length and then
        // by byte content, which allows a binary search over the whole table.
        static volatile Utf8NameEntry[] utf8NameEntries;

        // Direct array lookup for enums with contiguous values, avoiding the dictionary
        // lookup above. Null when the values are not contiguous.
        static volatile T[] sequentialValueToEnum;
        static long sequentialOffset;

        // Names of flag combinations without a defined name. Copy-on-write, so lookups need no lock.
        // Bounded, because the number of distinct combinations grows exponentially with the number of flags.
        const int MaxCachedCombinationNames = 256;
        static volatile Dictionary<long, CombinationName> combinationNames;
        static MicroValueLock combinationNamesLock = new MicroValueLock();

        // Lock and flag for thread-safe, one-time initialization
        static MicroValueLock initLock = new MicroValueLock();
        static volatile bool initialized = false;

        /// <summary>
        /// Initializes the name and value lookup tables for the enum type.
        /// Ensures thread safety and only runs once per enum type.
        /// </summary>
        private static void Init()
        {
            if (initialized) return;

            initLock.Enter();
            try
            {
                if (initialized) return;

                // Build lookup tables for value <-> name and value <-> enum. Aliases share a key;
                // the cached name is the one Enum.ToString() returns for the value.
                var nameDict = new Dictionary<long, string>();
                var utf8NameDict = new Dictionary<long, byte[]>();
                var enumDict = new Dictionary<long, T>();
                foreach (T enumValue in Enum.GetValues(typeof(T)))
                {
                    long key = ToLong(enumValue);
                    string name = enumValue.ToString();
                    nameDict[key] = name;
                    utf8NameDict[key] = Encoding.UTF8.GetBytes(name);
                    enumDict[key] = enumValue;
                }

                // Check if keys are sequential (contiguous) regardless of starting value.
                // The keys are distinct and sorted, so keys[i - 1] + 1 cannot overflow.
                var keys = nameDict.Keys.OrderBy(k => k).ToArray();
                bool sequentialKeys = keys.Length > 0;
                for (int i = 1; sequentialKeys && i < keys.Length; i++)
                {
                    if (keys[i] != keys[i - 1] + 1) sequentialKeys = false;
                }

                if (sequentialKeys)
                {
                    sequentialNames = keys.Select(k => nameDict[k]).ToArray();
                    sequentialUtf8Names = keys.Select(k => utf8NameDict[k]).ToArray();
                    sequentialOffset = keys[0];
                    sequentialValueToEnum = keys.Select(k => enumDict[k]).ToArray();
                }
                else
                {
                    valueToName = nameDict;
                    valueToUtf8Name = utf8NameDict;
                    valueToEnum = enumDict;
                }

                // Build the searchable UTF-8 name table from all declared names, so aliases
                // (several names mapping to the same value) stay resolvable.
                var entries = new List<Utf8NameEntry>();
                foreach (string name in Enum.GetNames(typeof(T)))
                {
                    entries.Add(new Utf8NameEntry(Encoding.UTF8.GetBytes(name), (T)Enum.Parse(typeof(T), name)));
                }
                entries.Sort((x, y) => CompareUtf8(x.name, y.name));
                utf8NameEntries = entries.ToArray();

                initialized = true;
            }
            finally
            {
                initLock.Exit();
            }
        }

        /// <summary>
        /// Compares two enum values using the default comparer.
        /// </summary>
        public static int Compare(T left, T right)
        {
            return Comparer<T>.Default.Compare(left, right);
        }

        /// <summary>
        /// Gets the name of the enum value. Defined values return a cached string. Values without a defined name
        /// return <see cref="Enum.ToString()"/> (e.g. "A, B" or "42"); for <see cref="FlagsAttribute"/> enums this result is
        /// cached as well (for a bounded number of distinct values), otherwise it allocates on every call.
        /// </summary>
        public static string ToName (T enumValue)
        {
            if (!initialized) Init();
            long value = ToLong(enumValue);
            var names = sequentialNames;
            if (names != null)
            {
                ulong index = (ulong)(value - sequentialOffset);
                if (index < (ulong)names.Length) return names[(int)index];
            }
            else if (valueToName.TryGetValue(value, out string name)) return name;
            return IsFlags ? GetCombinationName(enumValue, value).name : enumValue.ToString();
        }

        /// <summary>
        /// Gets the name of the enum value as a cached UTF-8 encoded byte array, avoiding the
        /// string-to-UTF8 conversion at the call site. Enum names are identifiers, which never contain
        /// quotes, backslashes or control characters, so the bytes can be written into JSON strings without escaping.
        /// Values without a defined name return the UTF-8 bytes of <see cref="Enum.ToString()"/> (e.g. "A, B" or "42");
        /// they are cached for <see cref="FlagsAttribute"/> enums (bounded), otherwise a new array is returned.
        /// WARNING: The returned array may be the shared cached instance and MUST NOT be modified.
        /// </summary>
        public static byte[] ToUtf8Name(T enumValue)
        {
            if (!initialized) Init();
            long value = ToLong(enumValue);
            var names = sequentialUtf8Names;
            if (names != null)
            {
                ulong index = (ulong)(value - sequentialOffset);
                if (index < (ulong)names.Length) return names[(int)index];
            }
            else if (valueToUtf8Name.TryGetValue(value, out byte[] name)) return name;
            return IsFlags ? GetCombinationName(enumValue, value).utf8Name : Encoding.UTF8.GetBytes(enumValue.ToString());
        }

        private sealed class CombinationName
        {
            public readonly string name;
            public readonly byte[] utf8Name;

            public CombinationName(string name)
            {
                this.name = name;
                utf8Name = Encoding.UTF8.GetBytes(name);
            }
        }

        private static CombinationName GetCombinationName(T enumValue, long value)
        {
            var cache = combinationNames;
            if (cache != null && cache.TryGetValue(value, out CombinationName entry)) return entry;

            entry = new CombinationName(enumValue.ToString());
            combinationNamesLock.Enter();
            try
            {
                cache = combinationNames;
                if (cache == null) cache = new Dictionary<long, CombinationName>();
                else if (cache.TryGetValue(value, out CombinationName existing)) return existing;
                else if (cache.Count >= MaxCachedCombinationNames) return entry;
                else cache = new Dictionary<long, CombinationName>(cache);
                cache[value] = entry;
                combinationNames = cache;
            }
            finally
            {
                combinationNamesLock.Exit();
            }
            return entry;
        }

        /// <summary>
        /// Converts the enum value to its underlying integer value.
        /// </summary>
        /// <exception cref="NotSupportedException">The underlying type does not fit into an int (uint, long, ulong);
        /// use <see cref="ToLong(T)"/> or <see cref="ToUlong(T)"/> instead.</exception>
        public static int ToInt(T enumValue)
        {
            if (!IsIntCompatible) ThrowNotIntCompatible();
            return (int)ToLong(enumValue);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNotIntCompatible()
        {
            throw new NotSupportedException($"ToInt cannot be used with enum type {typeof(T)}, because its underlying type does not fit into an int. Use ToLong or ToUlong instead.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static TResult ThrowUnsupportedUnderlyingType<TResult>()
        {
            throw new NotSupportedException($"EnumHelper cannot be used with enum type {typeof(T)}, because its underlying type {UnderlyingTypeCode} is not supported.");
        }

        // All switches over UnderlyingTypeCode are resolved by the JIT, because it is a static readonly
        // value of a generic class instantiated over a value type. Every Unsafe.As call reinterprets
        // the enum as exactly its underlying type, so no cross-type reinterpretation happens.

        /// <summary>
        /// Returns the underlying value as <see cref="long"/>. Works for all underlying types and for values without a defined name.
        /// Values of ulong-based enums above <see cref="long.MaxValue"/> wrap around; use <see cref="ToUlong(T)"/> for them.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ToLong(T enumValue)
        {
            switch (UnderlyingTypeCode)
            {
                case TypeCode.Int32: return Unsafe.As<T, int>(ref enumValue);
                case TypeCode.Byte: return Unsafe.As<T, byte>(ref enumValue);
                case TypeCode.Int16: return Unsafe.As<T, short>(ref enumValue);
                case TypeCode.UInt16: return Unsafe.As<T, ushort>(ref enumValue);
                case TypeCode.SByte: return Unsafe.As<T, sbyte>(ref enumValue);
                case TypeCode.UInt32: return Unsafe.As<T, uint>(ref enumValue);
                case TypeCode.Int64: return Unsafe.As<T, long>(ref enumValue);
                case TypeCode.UInt64: return (long)Unsafe.As<T, ulong>(ref enumValue);
                default: return ThrowUnsupportedUnderlyingType<long>();
            }
        }

        /// <summary>
        /// Returns the underlying value as <see cref="ulong"/>. Intended for ulong-based enums; negative values of
        /// signed underlying types are returned in two's complement (e.g. -1 becomes <see cref="ulong.MaxValue"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ToUlong(T enumValue)
        {
            if (UnderlyingTypeCode == TypeCode.UInt64) return Unsafe.As<T, ulong>(ref enumValue);
            return unchecked((ulong)ToLong(enumValue));
        }

        /// <summary>
        /// Creates the enum value from a long, truncating it to the underlying type (used for bit operations).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T FromLongUnchecked(long value)
        {
            switch (UnderlyingTypeCode)
            {
                case TypeCode.Int32: { int v = (int)value; return Unsafe.As<int, T>(ref v); }
                case TypeCode.Byte: { byte v = (byte)value; return Unsafe.As<byte, T>(ref v); }
                case TypeCode.Int16: { short v = (short)value; return Unsafe.As<short, T>(ref v); }
                case TypeCode.UInt16: { ushort v = (ushort)value; return Unsafe.As<ushort, T>(ref v); }
                case TypeCode.SByte: { sbyte v = (sbyte)value; return Unsafe.As<sbyte, T>(ref v); }
                case TypeCode.UInt32: { uint v = (uint)value; return Unsafe.As<uint, T>(ref v); }
                case TypeCode.Int64:
                case TypeCode.UInt64: return Unsafe.As<long, T>(ref value);
                default: return ThrowUnsupportedUnderlyingType<T>();
            }
        }

        /// <summary>
        /// Converts the number to the enum value if it fits into the underlying type. Unlike <see cref="TryFromInt(int, out T)"/>,
        /// the value does not need a defined name (e.g. flag combinations are accepted).
        /// </summary>
        public static bool TryFromNumber(long number, out T enumValue)
        {
            switch (UnderlyingTypeCode)
            {
                case TypeCode.Int32:
                    if (number < int.MinValue || number > int.MaxValue) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.Byte:
                    if (number < byte.MinValue || number > byte.MaxValue) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.Int16:
                    if (number < short.MinValue || number > short.MaxValue) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.UInt16:
                    if (number < ushort.MinValue || number > ushort.MaxValue) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.SByte:
                    if (number < sbyte.MinValue || number > sbyte.MaxValue) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.UInt32:
                    if (number < uint.MinValue || number > uint.MaxValue) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.Int64:
                    enumValue = FromLongUnchecked(number);
                    return true;
                case TypeCode.UInt64:
                    if (number < 0) break;
                    enumValue = FromLongUnchecked(number);
                    return true;
            }
            enumValue = default;
            return false;
        }

        /// <summary>
        /// Converts the number to the enum value if it fits into the underlying type. Unlike <see cref="TryFromInt(int, out T)"/>,
        /// the value does not need a defined name (e.g. flag combinations are accepted).
        /// </summary>
        public static bool TryFromNumber(ulong number, out T enumValue)
        {
            if (UnderlyingTypeCode == TypeCode.UInt64)
            {
                enumValue = Unsafe.As<ulong, T>(ref number);
                return true;
            }
            if (number > long.MaxValue)
            {
                enumValue = default;
                return false;
            }
            return TryFromNumber((long)number, out enumValue);
        }

        /// <summary>
        /// Checks whether the value has a defined name (like <see cref="Enum.IsDefined(Type, object)"/>, but without boxing).
        /// Flag combinations without an own name are not defined.
        /// </summary>
        public static bool IsDefined(T enumValue)
        {
            if (!initialized) Init();
            long value = ToLong(enumValue);
            var names = sequentialNames;
            if (names != null) return (ulong)(value - sequentialOffset) < (ulong)names.Length;
            return valueToName.ContainsKey(value);
        }

        /// <summary>
        /// Tries to parse an enum value from a string (case-insensitive).
        /// </summary>
        public static bool TryFromString(string enumString, out T enumValue)
        {
            if (!initialized) Init();
            return Enum.TryParse(enumString, true, out enumValue);
        }

        private struct Utf8NameEntry
        {
            public readonly byte[] name;
            public readonly T value;

            public Utf8NameEntry(byte[] name, T value)
            {
                this.name = name;
                this.value = value;
            }
        }

        /// <summary>
        /// Orders UTF-8 names by length first and then by byte content, so a lookup can reject
        /// a candidate by its length before comparing any bytes.
        /// </summary>
        private static int CompareUtf8(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return left.Length - right.Length;
            for (int i = 0; i < left.Length; i++)
            {
                int diff = left[i] - right[i];
                if (diff != 0) return diff;
            }
            return 0;
        }

        /// <summary>
        /// Tries to resolve an enum value directly from the UTF-8 bytes of its name, without
        /// allocating an intermediate string. Comma-separated name lists, as written for flag combinations
        /// (e.g. "A, C"), are resolved by combining the values like <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> does;
        /// whitespace around the names is ignored. The match is case-sensitive and numbers are not accepted,
        /// so callers must fall back to <see cref="TryFromString(string, out T)"/> when this returns false.
        /// </summary>
        public static bool TryFromUtf8Name(ArraySegment<byte> utf8Name, out T enumValue)
        {
            if (!initialized) Init();

            var entries = utf8NameEntries;
            byte[] array = utf8Name.Array;
            if (array != null && entries != null)
            {
                // The exact match is the common case; the list parser only runs when it fails.
                if (TryFindName(entries, array, utf8Name.Offset, utf8Name.Count, out enumValue)) return true;
                if (TryParseNameList(entries, array, utf8Name.Offset, utf8Name.Count, out enumValue)) return true;
            }

            enumValue = default;
            return false;
        }

        private static bool TryFindName(Utf8NameEntry[] entries, byte[] array, int offset, int count, out T enumValue)
        {
            int low = 0;
            int high = entries.Length - 1;
            while (low <= high)
            {
                int mid = (int)(((uint)(low + high)) >> 1);
                byte[] candidate = entries[mid].name;

                int diff = candidate.Length - count;
                if (diff == 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        diff = candidate[i] - array[offset + i];
                        if (diff != 0) break;
                    }
                }

                if (diff == 0)
                {
                    enumValue = entries[mid].value;
                    return true;
                }
                if (diff < 0) low = mid + 1;
                else high = mid - 1;
            }

            enumValue = default;
            return false;
        }

        private static bool TryParseNameList(Utf8NameEntry[] entries, byte[] array, int offset, int count, out T enumValue)
        {
            int end = offset + count;
            long bits = 0;
            int partStart = offset;
            while (true)
            {
                int comma = Array.IndexOf(array, (byte)',', partStart, end - partStart);
                int partEnd = comma < 0 ? end : comma;
                int start = partStart;
                while (start < partEnd && IsWhiteSpace(array[start])) start++;
                while (partEnd > start && IsWhiteSpace(array[partEnd - 1])) partEnd--;

                if (start == partEnd || !TryFindName(entries, array, start, partEnd - start, out T part))
                {
                    enumValue = default;
                    return false;
                }
                // Sign extension of signed underlying types is harmless: FromLongUnchecked truncates again.
                bits |= ToLong(part);

                if (comma < 0) break;
                partStart = comma + 1;
            }

            enumValue = FromLongUnchecked(bits);
            return true;
        }

        private static bool IsWhiteSpace(byte b) => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';

        /// <summary>
        /// Tries to get the defined enum value for the given number. Returns false for values without a defined name;
        /// use <see cref="TryFromNumber(long, out T)"/> to accept any value that fits into the underlying type.
        /// </summary>
        public static bool TryFromInt(int intValue, out T enumValue)
        {
            if (!initialized) Init();

            // Keys of ulong-based enums are reinterpreted as long, so a negative number would alias a large value.
            if (UnderlyingTypeCode == TypeCode.UInt64 && intValue < 0)
            {
                enumValue = default;
                return false;
            }

            // Contiguous enums resolve through a plain array, which avoids the interface
            // dispatch that a dictionary lookup would cost on this hot path.
            var sequential = sequentialValueToEnum;
            if (sequential != null)
            {
                ulong index = (ulong)(intValue - sequentialOffset);
                if (index < (ulong)sequential.Length)
                {
                    enumValue = sequential[(int)index];
                    return true;
                }
                enumValue = default;
                return false;
            }

            return valueToEnum.TryGetValue(intValue, out enumValue);
        }

        /// <summary>
        /// Checks whether the value shares at least one bit with <paramref name="enumFlag"/>.
        /// Unlike <see cref="Enum.HasFlag(Enum)"/>, a combined flag matches if any of its bits is set, and a zero flag never matches;
        /// use <see cref="HasAllFlags(T, T)"/> for the semantics of <see cref="Enum.HasFlag(Enum)"/>.
        /// </summary>
        public static bool IsFlagSet(T enumValue, T enumFlag)
        {
            return (ToLong(enumValue) & ToLong(enumFlag)) != 0;
        }

        /// <summary>
        /// Checks whether all bits of <paramref name="flags"/> are set in the value, like <see cref="Enum.HasFlag(Enum)"/> but without boxing.
        /// A zero <paramref name="flags"/> value always matches.
        /// </summary>
        public static bool HasAllFlags(T enumValue, T flags)
        {
            long flagBits = ToLong(flags);
            return (ToLong(enumValue) & flagBits) == flagBits;
        }

        /// <summary>
        /// Returns the value with all bits of <paramref name="flags"/> set (bitwise OR).
        /// </summary>
        public static T WithFlags(T enumValue, T flags) => FromLongUnchecked(ToLong(enumValue) | ToLong(flags));

        /// <summary>
        /// Returns the value with all bits of <paramref name="flags"/> cleared.
        /// </summary>
        public static T WithoutFlags(T enumValue, T flags) => FromLongUnchecked(ToLong(enumValue) & ~ToLong(flags));
    }

    /// <summary>
    /// Non-generic helper for enum operations, inferring the enum type from usage.
    /// </summary>
    public static class EnumHelper
    {
        /// <summary>
        /// Gets the name of the enum value (falls back to <see cref="Enum.ToString()"/> for values without a defined name).
        /// </summary>
        public static string ToName<T>(T enumValue) where T : struct, Enum => EnumHelper<T>.ToName(enumValue);

        /// <summary>
        /// Gets the name of the enum value as UTF-8 bytes. Defined values return the shared cached instance,
        /// which MUST NOT be modified.
        /// </summary>
        public static byte[] ToUtf8Name<T>(T enumValue) where T : struct, Enum => EnumHelper<T>.ToUtf8Name(enumValue);

        /// <summary>
        /// Converts the enum value to its underlying integer value (only for int-compatible underlying types).
        /// </summary>
        public static int ToInt<T>(T enumValue) where T : struct, Enum => EnumHelper<T>.ToInt(enumValue);

        /// <summary>
        /// Returns the underlying value as <see cref="long"/> (all underlying types; ulong values above long.MaxValue wrap around).
        /// </summary>
        public static long ToLong<T>(T enumValue) where T : struct, Enum => EnumHelper<T>.ToLong(enumValue);

        /// <summary>
        /// Returns the underlying value as <see cref="ulong"/> (negative values in two's complement).
        /// </summary>
        public static ulong ToUlong<T>(T enumValue) where T : struct, Enum => EnumHelper<T>.ToUlong(enumValue);

        /// <summary>
        /// Tries to parse an enum value from a string (case-insensitive).
        /// </summary>
        public static bool TryFromString<T>(string enumString, out T enumValue) where T : struct, Enum => EnumHelper<T>.TryFromString(enumString, out enumValue);

        /// <summary>
        /// Tries to resolve an enum value directly from the UTF-8 bytes of its name or of a comma-separated name list.
        /// </summary>
        public static bool TryFromUtf8Name<T>(ArraySegment<byte> utf8Name, out T enumValue) where T : struct, Enum => EnumHelper<T>.TryFromUtf8Name(utf8Name, out enumValue);

        /// <summary>
        /// Tries to get the defined enum value for the given number (false for values without a defined name).
        /// </summary>
        public static bool TryFromInt<T>(int intValue, out T enumValue) where T : struct, Enum => EnumHelper<T>.TryFromInt(intValue, out enumValue);

        /// <summary>
        /// Converts the number to the enum value if it fits into the underlying type; the value does not need a defined name.
        /// </summary>
        public static bool TryFromNumber<T>(long number, out T enumValue) where T : struct, Enum => EnumHelper<T>.TryFromNumber(number, out enumValue);

        /// <summary>
        /// Converts the number to the enum value if it fits into the underlying type; the value does not need a defined name.
        /// </summary>
        public static bool TryFromNumber<T>(ulong number, out T enumValue) where T : struct, Enum => EnumHelper<T>.TryFromNumber(number, out enumValue);

        /// <summary>
        /// Checks whether the value has a defined name, without boxing.
        /// </summary>
        public static bool IsDefined<T>(T enumValue) where T : struct, Enum => EnumHelper<T>.IsDefined(enumValue);

        /// <summary>
        /// Checks whether the value shares at least one bit with <paramref name="enumFlag"/> (see <see cref="EnumHelper{T}.IsFlagSet(T, T)"/>).
        /// </summary>
        public static bool IsFlagSet<T>(T enumValue, T enumFlag) where T : struct, Enum => EnumHelper<T>.IsFlagSet(enumValue, enumFlag);

        /// <summary>
        /// Checks whether all bits of <paramref name="flags"/> are set, like <see cref="Enum.HasFlag(Enum)"/> but without boxing.
        /// </summary>
        public static bool HasAllFlags<T>(T enumValue, T flags) where T : struct, Enum => EnumHelper<T>.HasAllFlags(enumValue, flags);

        /// <summary>
        /// Returns the value with all bits of <paramref name="flags"/> set.
        /// </summary>
        public static T WithFlags<T>(T enumValue, T flags) where T : struct, Enum => EnumHelper<T>.WithFlags(enumValue, flags);

        /// <summary>
        /// Returns the value with all bits of <paramref name="flags"/> cleared.
        /// </summary>
        public static T WithoutFlags<T>(T enumValue, T flags) where T : struct, Enum => EnumHelper<T>.WithoutFlags(enumValue, flags);
    }

}

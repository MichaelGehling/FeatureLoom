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
using System.Threading.Tasks;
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
using static FeatureLoom.Serialization.JsonSerializer;

#if !NETSTANDARD2_0
using System.Buffers.Text;
using System.Buffers;
#endif

namespace FeatureLoom.Serialization;

public sealed partial class JsonDeserializer
{        
    readonly Buffer buffer = new Buffer();

    MicroValueLock serializerLock = new MicroValueLock();                        
    
    static readonly ByteSegment rootName = new ByteSegment("$".ToByteArray(), true);
    ByteSegment currentItemName = rootName;
    int currentItemInfoIndex = -1;
    List<ItemInfo> itemInfos = new List<ItemInfo>();
    bool anyItemIdWritten = false;
    bool isPopulating = false;

    struct ItemInfo
    {
        public readonly ByteSegment name;            
        public readonly int parentIndex;
        public object itemRef;
        public ByteSegment id;

        public ItemInfo(ByteSegment name, int parentIndex)
        {
            this.name = name;
            this.parentIndex = parentIndex;
        }

        public ItemInfo(ByteSegment id)
        {            
            this.parentIndex = -1;
            this.id = id;
        }
    }

    static ulong[] CreateExponentFactorMap(int maxExponent)
    {
        ulong[] map = new ulong[maxExponent + 1];
        ulong factor = 1;
        map[0] = factor;
        for (int i = 1; i < map.Length; i++)
        {
            factor *= 10;
            map[i] = factor;
        }
        return map;
    }

    /// <summary>
    /// Determines which members of an object are filled from the JSON input.
    /// Members marked with <see cref="JsonIgnoreAttribute"/> are always skipped, members marked with <see cref="JsonIncludeAttribute"/> are always included.
    /// </summary>
    public enum DataAccess
    {
        /// <summary>All instance fields, public and private, including private fields of base types (auto-property backing fields included).</summary>
        PublicAndPrivateFields = 0,
        /// <summary>Public instance fields and public instance properties with a setter.</summary>
        PublicFieldsAndProperties = 1
    }

    readonly CompiledSettings settings;
    // Cached once, because it is checked on every single deserialization. Reading it from the
    // settings object each time is a dependent load on the entry path.
    readonly bool refResolutionEnabled;

    /// <summary>
    /// Creates a deserializer and configures its settings with a callback, so an instance can be
    /// built in a single expression without preparing a <see cref="Settings"/> object first.
    /// </summary>
    /// <param name="buildSettings">Configuration action; may be <see langword="null"/>.</param>
    public JsonDeserializer(Action<Settings> buildSettings) : this(Settings.Build(buildSettings))
    {

    }

    /// <summary>
    /// Creates a deserializer from the given settings, or from the defaults if none are provided.
    /// The settings are compiled on construction, so later changes to the passed instance have
    /// no effect on this deserializer.
    /// </summary>
    /// <param name="deserializerSettings">Settings to use; may be <see langword="null"/>.</param>
    public JsonDeserializer(Settings deserializerSettings = null)
    {
        deserializerSettings = deserializerSettings ?? new Settings();
        this.settings = new CompiledSettings(deserializerSettings);            
        this.refResolutionEnabled = settings.referenceResolutionMode != Settings.ReferenceResolutionMode.ForceDisabled;
        buffer.Init(settings.initialBufferSize, settings.maxBufferSize);
        preparationApi = new PreparationApi(this);
        extensionApi = new ExtensionApi(this);
        isPopulating = settings.populateExistingMembers;
        useStringCache = settings.useStringCache;

        if (settings.anyAllowsProposedTypes)
        {
            foreach (var kvp in settings.customTypeNames)
            {
                if (kvp.Key.EmptyOrNull()) continue;
                var cachedTypeReader = GetCachedTypeReader(kvp.Value);
                AddCustomTypeNameToProposedCache(kvp.Key, kvp.Value, cachedTypeReader, settings.addCaseVariantsForCustomTypeNames);
            }
        }

        if (settings.anyUsesStringCache)
        {
            stringCache = new Utf8StringCache(settings.stringCacheBitSize, settings.stringCacheMaxLength);
        }
    }

    /// <summary>
    /// Number of string-cache lookups that were resolved from an existing entry, avoiding a new
    /// string allocation. Zero when string caching is not used.
    /// </summary>
    public long StringCacheHitCount => stringCache?.HitCount ?? 0;

    /// <summary>
    /// Number of string-cache lookups that had to decode and store a new string.
    /// Zero when string caching is not used.
    /// </summary>
    public long StringCacheMissCount => stringCache?.MissCount ?? 0;

    /// <summary>
    /// Ratio of string-cache hits to total lookups in the range [0..1].
    /// <para>
    /// This is the main indicator for tuning string-cache usage: a low ratio means the cached
    /// members mostly carry unique values, paying hashing, probing and eviction cost without
    /// saving allocations. Those members can be excluded individually via
    /// <c>ConfigureMember(..., ms =&gt; ms.SetUseStringCache(false))</c>.
    /// </para>
    /// </summary>
    public double StringCacheHitRatio => stringCache?.HitRatio ?? 0d;

    /// <summary>
    /// Resets the string-cache hit/miss statistics without dropping the cached strings.
    /// </summary>
    public void ResetStringCacheStatistics() => stringCache?.ResetStatistics();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddCustomTypeNameToProposedCache(string customTypeName, Type type, CachedTypeReader cachedTypeReader, bool addCaseVariants)
    {
        // Proposed type names are looked up by their raw, still escaped payload bytes, so the keys
        // must be escaped the same way the serializer writes them.
        AddCustomTypeNameKey(customTypeName, type, cachedTypeReader);

        if (!addCaseVariants) return;

        string lower = customTypeName.ToLowerInvariant();
        if (lower != customTypeName)
        {
            AddCustomTypeNameKey(lower, type, cachedTypeReader);
        }

        string upper = customTypeName.ToUpperInvariant();
        if (upper != customTypeName && upper != lower)
        {
            AddCustomTypeNameKey(upper, type, cachedTypeReader);
        }
    }

    private void AddCustomTypeNameKey(string name, Type type, CachedTypeReader cachedTypeReader)
    {
        var key = new ByteSegment(JsonNameEscaping.EscapedUtf8(name), true);
        proposedTypeReaderCache[key] = (key, type, true, cachedTypeReader);
        customTypeNameTypes[key] = type;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Reset()
    {
        buffer.ResetAfterReading();
        isPopulating = settings.populateExistingMembers;
        ResetRefResolutionHelper();
    }

    // Current nesting depth of reads. Not decremented via finally (hot path), so it is reset by
    // ResetRefResolutionHelper (top-level entry, error and retry paths) and restored at catch sites
    // that swallow exceptions and continue parsing.
    internal int currentDepth;
    // The stack check is comparably expensive, so it is only done every 32 levels.
    const int STACK_CHECK_MASK = 32 - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnterNesting()
    {
        int depth = ++currentDepth;
        // Typed leaf values are also read via type readers and count one level, so one extra level is allowed
        // to make maxDepth correspond to the nesting of objects/arrays (like in the serializer).
        // maxDepth is a multiple of 32, so checking at depth % 32 == 2 hits maxDepth + 2 exactly.
        if ((depth & STACK_CHECK_MASK) == 2) CheckNesting(depth);
    }

    /// <summary>Rounds a maxDepth setting up to a multiple of 32 (min 32), allowing depth and stack checks to be combined.</summary>
    internal static int RoundUpMaxDepth(int maxDepth)
    {
        if (maxDepth <= 0) return 32;
        if (maxDepth > int.MaxValue - 64) return int.MaxValue & ~STACK_CHECK_MASK;
        return (maxDepth + STACK_CHECK_MASK) & ~STACK_CHECK_MASK;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckNesting(int depth)
    {
        if (depth > settings.maxDepth + 1) throw new InvalidOperationException($"Maximum nesting depth of {settings.maxDepth} exceeded.");
        RuntimeHelpers.EnsureSufficientExecutionStack();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResetRefResolutionHelper()
    {
        currentDepth = 0;
        if (!refResolutionEnabled) return;

        currentItemName = rootName;
        currentItemInfoIndex = -1;
        anyItemIdWritten = false;
        // Clearing an already empty collection is the common case on the entry path, so the
        // non-inlined Clear() calls are skipped unless something was actually recorded.
        if (itemInfos.Count > 0) itemInfos.Clear();
        if (refObjectCache.Count > 0) refObjectCache.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    CachedTypeReader GetCachedTypeReader(Type itemType)
    {
        if (ambientRecursiveSettings == null && typeReaderCache.TryGetValue(itemType, out var cachedTypeReader)) return cachedTypeReader;
        else return CreateCachedTypeReader(itemType);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    CachedTypeReader GetCachedTypeReader(Type itemType, BaseTypeSettings typeSettings)
    {
        if (typeSettings == null && ambientRecursiveSettings == null && typeReaderCache.TryGetValue(itemType, out var cachedTypeReader)) return cachedTypeReader;
        else return CreateCachedTypeReader(itemType, typeSettings);
    }

    CachedTypeReader lastTypeReader = null;
    Type lastTypeReaderType = null;

    /// <summary>
    /// Fast path of the generic deserialization. It is kept free of a retry loop and of a
    /// finally-funclet, because both add fixed cost to every single call. Reset() is invoked
    /// explicitly on each exit instead, and the rare recovery/retry handling is delegated to
    /// the cold <see cref="TryDeserializeUnlockedAfterBufferExceeded{T}(out T)"/>.
    /// </summary>
    private bool TryDeserializeUnlocked<T>(out T item)
    {
        try
        {
            if (!buffer.TryPrepareDeserialization())
            {
                item = default;
                Reset();
                return false;
            }

            // Return false if only whitespaces are left (otherwise we would throw an exception)
            byte b = SkipWhiteSpaces();
            if (IsWhiteSpace(b))
            {
                item = default;
                Reset();
                return false;
            }

            var itemType = typeof(T);
            if (lastTypeReaderType == itemType)
            {
                item = lastTypeReader.ReadFieldValue<T>(rootName);
            }
            else
            {
                var reader = GetCachedTypeReader(itemType);
                lastTypeReader = reader;
                lastTypeReaderType = itemType;
                item = reader.ReadFieldValue<T>(rootName);
            }
            Reset();
            return true;
        }
        catch (BufferExceededException)
        {
            return TryDeserializeUnlockedAfterBufferExceeded(out item);
        }
        catch (Exception e)
        {
            ResetDecodingState();
            if (settings.logCatchedExceptions) OptLog.ERROR()?.Build($"Exception occurred on deserialation at buffer position {buffer.BufferPos}. SampleFromBuffer(50 chars before and after): {buffer.ShowBufferAroundCurrentPosition(50, 50)}", e);
            if (settings.jsonLines) SkipFailedJsonLineUnlocked();
            Reset();
            if (settings.rethrowExceptions) throw;
            item = default;
            return false;
        }
    }

    /// <summary>
    /// Cold continuation of <see cref="TryDeserializeUnlocked{T}(out T)"/> that refills the buffer
    /// and retries after a <see cref="BufferExceededException"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryDeserializeUnlockedAfterBufferExceeded<T>(out T item)
    {
        while (true)
        {
            if (!TryPrepareRetryAfterBufferExceeded())
            {
                item = default;
                return false;
            }

            if (!buffer.TryReadFromStream() && !IsAnyDataLeftUnlocked())
            {
                item = default;
                Reset();
                return false;
            }

            try
            {
                if (!buffer.TryPrepareDeserialization())
                {
                    item = default;
                    Reset();
                    return false;
                }

                // Return false if only whitespaces are left (otherwise we would throw an exception)
                byte b = SkipWhiteSpaces();
                if (IsWhiteSpace(b))
                {
                    item = default;
                    Reset();
                    return false;
                }

                var itemType = typeof(T);
                if (lastTypeReaderType == itemType)
                {
                    item = lastTypeReader.ReadFieldValue<T>(rootName);
                }
                else
                {
                    var reader = GetCachedTypeReader(itemType);
                    lastTypeReader = reader;
                    lastTypeReaderType = itemType;
                    item = reader.ReadFieldValue<T>(rootName);
                }
                Reset();
                return true;
            }
            catch (BufferExceededException)
            {
                continue;
            }
            catch (Exception e)
            {
                ResetDecodingState();
                if (settings.logCatchedExceptions) OptLog.ERROR()?.Build($"Exception occurred on deserialation at buffer position {buffer.BufferPos}. SampleFromBuffer(50 chars before and after): {buffer.ShowBufferAroundCurrentPosition(50, 50)}", e);
                if (settings.jsonLines) SkipFailedJsonLineUnlocked();
                Reset();
                if (settings.rethrowExceptions) throw;
                item = default;
                return false;
            }
        }
    }

    /// <summary>
    /// Makes room in the buffer after a <see cref="BufferExceededException"/>, so reading the value can be repeated.
    /// Returns false (or throws, if configured) if the value is too large.
    /// </summary>
    private bool TryPrepareRetryAfterBufferExceeded()
    {
        if (buffer.TryResetAfterBufferExceededException())
        {
            ResetRefResolutionHelper();
            return true;
        }
        var e = new InvalidDataException($"A JSON value is larger than the maximum buffer size ({buffer.MaxSize} bytes).");
        ResetDecodingState();
        // The rest of the value is not awaited here: it may be endless, and the caller may want to stop reading.
        if (!settings.jsonLines || !buffer.TryMoveToLineFeed()) buffer.DiscardTooLargeValue(e);
        Reset();
        if (settings.logCatchedExceptions) OptLog.ERROR()?.Build("Deserialization failed.", e);
        if (settings.rethrowExceptions) throw e;
        return false;
    }

    private bool TryDeserializeUnlocked(Type itemType, out object item)
    {
        item = default;
        bool retry = false;
        do
        {
            retry = false;
            try
            {
                if (!buffer.TryPrepareDeserialization())
                {
                    item = default;
                    return false;
                }

                // Return false if only whitespaces are left (otherwise we would throw an exception)
                byte b = SkipWhiteSpaces();
                if (IsWhiteSpace(b)) return false;

                if (lastTypeReaderType == itemType)
                {
                    item = lastTypeReader.ReadFieldValue<object>(rootName);
                }
                else
                {
                    var reader = GetCachedTypeReader(itemType);
                    lastTypeReader = reader;
                    lastTypeReaderType = itemType;
                    item = reader.ReadFieldValue<object>(rootName);
                }
                return true;
            }
            catch (BufferExceededException)
            {
                if (!TryPrepareRetryAfterBufferExceeded()) return false;

                if (!buffer.TryReadFromStream() && !IsAnyDataLeftUnlocked())
                {
                    item = default;
                    return false;
                }

                retry = true;
            }
            catch (Exception e)
            {
                ResetDecodingState();
                if (settings.logCatchedExceptions) OptLog.ERROR()?.Build($"Exception occurred on deserialation at buffer position {buffer.BufferPos}. SampleFromBuffer(50 chars before and after): {buffer.ShowBufferAroundCurrentPosition(50, 50)}", e);
                if (settings.jsonLines) SkipFailedJsonLineUnlocked();
                if (settings.rethrowExceptions) throw;
            }
            finally
            {
                if (!retry)
                {
                    Reset();
                }
            }
        } while (retry);

        return false;
    }

    private bool TryPopulateLocked<T>(ref T item)
    {
        bool retry = false;
        do
        {
            isPopulating = true;
            retry = false;
            try
            {
                if (!buffer.TryPrepareDeserialization())
                {                        
                    return false;
                }

                // Return false if only whitespaces are left (otherwise we would throw an exception)
                byte b = SkipWhiteSpaces();
                if (IsWhiteSpace(b)) return false;
                
                var itemType = item != null ? item.GetType() : typeof(T);
                if (lastTypeReaderType == itemType)
                {
                    item = lastTypeReader.ReadFieldValue(rootName, item);
                }
                else
                {
                    var reader = GetCachedTypeReader(itemType);
                    lastTypeReader = reader;
                    lastTypeReaderType = itemType;
                    item = reader.ReadFieldValue(rootName, item);
                }
                return true;
            }
            catch (BufferExceededException)
            {
                if (!TryPrepareRetryAfterBufferExceeded()) return false;

                if (!buffer.TryReadFromStream() && !IsAnyDataLeftUnlocked())
                {
                    // At this point the item is probably partially populated
                    return false;
                }

                retry = true;
            }
            catch (Exception e)
            {
                ResetDecodingState();
                if (settings.logCatchedExceptions) OptLog.ERROR()?.Build($"Exception occurred on deserialation at buffer position {buffer.BufferPos}. SampleFromBuffer(50 chars before and after): {buffer.ShowBufferAroundCurrentPosition(50, 50)}", e);
                if (settings.jsonLines) SkipFailedJsonLineUnlocked();
                if (settings.rethrowExceptions) throw;
            }
            finally
            {
                if (!retry)
                {
                    Reset();
                }
            }
        } while (retry);

        return false;
    }

    /// <summary>
    /// Deserializes the next value from the current data source (see <see cref="SetDataSource(Stream)"/>).
    /// </summary>
    /// <param name="item">The deserialized value, or default on failure.</param>
    /// <returns>
    /// True on success; false if no data source is set, only whitespace is left or reading failed.
    /// Failures are logged (if enabled) and rethrown instead if <c>rethrowExceptions</c> is set.
    /// </returns>
    public bool TryDeserialize<T>(out T item)
    {
        serializerLock.Enter();
        try
        {
            return TryDeserializeUnlocked(out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Asynchronously deserializes the next value from the current stream data source.
    /// The complete value is awaited asynchronously (without blocking a thread) before it is parsed
    /// synchronously from the buffer; meanwhile further data is read ahead in the background.
    /// Completes synchronously if the value is already buffered.
    /// Large values make the buffer grow up front.
    /// </summary>
    /// <returns>Success flag and the deserialized item.</returns>
    public Task<(bool success, T item)> TryDeserializeAsync<T>()
    {
        if (TryDeserializeBuffered(out T item, out bool success)) return Task.FromResult((success, item));
        return TryDeserializeSlowAsync<T>();
    }

#if !NETSTANDARD2_0
    /// <summary>
    /// Like <see cref="TryDeserializeAsync{T}()"/>, but returns a <see cref="ValueTask{TResult}"/>, so no
    /// allocation is needed if the value is already buffered (the common case for many small values).
    /// </summary>
    /// <returns>Success flag and the deserialized item.</returns>
    public ValueTask<(bool success, T item)> TryDeserializeValueAsync<T>()
    {
        if (TryDeserializeBuffered(out T item, out bool success)) return new ValueTask<(bool success, T item)>((success, item));
        return new ValueTask<(bool success, T item)>(TryDeserializeSlowAsync<T>());
    }
#endif

    // Fast path: if the complete next value is already buffered, it is parsed synchronously without
    // an async state machine and the lock is released. Returns false if waiting for stream data is
    // required; in that case the lock is STILL HELD and must be passed on to TryDeserializeSlowAsync,
    // so the lock is only acquired once per call.
    private bool TryDeserializeBuffered<T>(out T item, out bool success)
    {
        serializerLock.Enter();
        try
        {
            if (!buffer.HasPendingRead && IsFullValueBufferedUnlocked())
            {
                success = TryDeserializeUnlocked(out item);
                serializerLock.Exit();
                return true;
            }
        }
        catch
        {
            serializerLock.Exit();
            throw;
        }
        item = default;
        success = false;
        return false;
    }

    // Expects the serializer lock to be held by the caller (see TryDeserializeBuffered) and releases it.
    private async Task<(bool success, T item)> TryDeserializeSlowAsync<T>()
    {
        // MicroValueLock is not thread-affine, so it may be held across the await.
        try
        {
            buffer.ReadAheadEnabled = true;
            if (!await WaitForValueStartUnlockedAsync(true).ConfiguredAwait())
            {
                Reset();
                return (false, default);
            }
            bool success = TryDeserializeUnlocked(out T item);
            return (success, item);
        }
        finally
        {
            buffer.ReadAheadEnabled = false;
            buffer.ScanLineFeeds = false;
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the stream as data source and asynchronously deserializes the next value.
    /// See <see cref="TryDeserializeAsync{T}()"/>.
    /// </summary>
    public async Task<(bool success, T item)> TryDeserializeAsync<T>(Stream stream)
    {
        SetDataSource(stream);
        return await TryDeserializeAsync<T>().ConfiguredAwait();
    }

    /// <summary>
    /// Deserializes the next value from the current data source as <paramref name="type"/>.
    /// </summary>
    /// <param name="type">The target type.</param>
    /// <param name="item">The deserialized value, or null on failure.</param>
    /// <returns>True on success; false if no data source is set, only whitespace is left or reading failed.</returns>
    public bool TryDeserialize(Type type, out object item)
    {
        serializerLock.Enter();
        try
        {
            return TryDeserializeUnlocked(type, out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the stream as data source and deserializes the first value. Further values can be read with <see cref="TryDeserialize{T}(out T)"/>.
    /// </summary>
    /// <param name="stream">The stream providing UTF-8 JSON.</param>
    /// <param name="item">The deserialized value, or default on failure.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryDeserialize<T>(Stream stream, out T item)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(stream);
            return TryDeserializeUnlocked(out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the stream as data source and deserializes the first value as <paramref name="type"/>.
    /// </summary>
    /// <param name="stream">The stream providing UTF-8 JSON.</param>
    /// <param name="type">The target type.</param>
    /// <param name="item">The deserialized value, or null on failure.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryDeserialize(Stream stream, Type type, out object item)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(stream);
            return TryDeserializeUnlocked(type, out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the JSON string as data source and deserializes the first value. Further values can be read with <see cref="TryDeserialize{T}(out T)"/>.
    /// </summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="item">The deserialized value, or default on failure.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryDeserialize<T>(string json , out T item)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(json);
            return TryDeserializeUnlocked(out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the JSON string as data source and deserializes the first value as <paramref name="type"/>.
    /// </summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="type">The target type.</param>
    /// <param name="item">The deserialized value, or null on failure.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryDeserialize(string json, Type type, out object item)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(json);
            return TryDeserializeUnlocked(type, out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the UTF-8 bytes as data source and deserializes the first value. Further values can be read with <see cref="TryDeserialize{T}(out T)"/>.
    /// </summary>
    /// <param name="utf8Bytes">The UTF-8 encoded JSON.</param>
    /// <param name="item">The deserialized value, or default on failure.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryDeserialize<T>(ByteSegment utf8Bytes, out T item)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(utf8Bytes);
            return TryDeserializeUnlocked(out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the UTF-8 bytes as data source and deserializes the first value as <paramref name="type"/>.
    /// </summary>
    /// <param name="utf8Bytes">The UTF-8 encoded JSON.</param>
    /// <param name="type">The target type.</param>
    /// <param name="item">The deserialized value, or null on failure.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryDeserialize(ByteSegment utf8Bytes, Type type, out object item)
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(utf8Bytes);
            return TryDeserializeUnlocked(type, out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <inheritdoc cref="TryDeserialize{T}(ByteSegment, out T)"/>
    public bool TryDeserialize<T>(byte[] utf8Bytes, out T item) => TryDeserialize(new ByteSegment(utf8Bytes, true), out item);

    /// <inheritdoc cref="TryDeserialize(ByteSegment, Type, out object)"/>
    public bool TryDeserialize(byte[] utf8Bytes, Type type, out object item) => TryDeserialize(new ByteSegment(utf8Bytes, true), type, out item);

    /// <summary>
    /// Sets the JSON fragment as data source and deserializes the first value. Further values can be read with <see cref="TryDeserialize{T}(out T)"/>.
    /// </summary>
    /// <param name="json">The JSON fragment (string or UTF-8 based).</param>
    /// <param name="item">The deserialized value, or default on failure.</param>
    /// <returns>True on success; false if the fragment is empty, no value is available or reading failed.</returns>
    public bool TryDeserialize<T>(JsonFragment json, out T item)
    {
        serializerLock.Enter();
        try
        {
            if (json.IsString) SetDataSourceUnlocked(json.JsonString);
            else if (json.IsUtf8) SetDataSourceUnlocked(json.JsonUtf8);
            else
            {
                item = default;
                return false;
            }
            return TryDeserializeUnlocked(out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the JSON fragment as data source and deserializes the first value as <paramref name="type"/>.
    /// </summary>
    /// <param name="json">The JSON fragment (string or UTF-8 based).</param>
    /// <param name="type">The target type.</param>
    /// <param name="item">The deserialized value, or null on failure.</param>
    /// <returns>True on success; false if the fragment is empty, no value is available or reading failed.</returns>
    public bool TryDeserialize(JsonFragment json, Type type, out object item)
    {
        serializerLock.Enter();
        try
        {
            if (json.IsString) SetDataSourceUnlocked(json.JsonString);
            else if (json.IsUtf8) SetDataSourceUnlocked(json.JsonUtf8);
            else
            {
                item = default;
                return false;
            }
            return TryDeserializeUnlocked(type, out item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }


    /// <summary>
    /// Populates the struct with the next value from the current data source: members present in the JSON are
    /// overwritten, all others keep their values.
    /// </summary>
    /// <param name="item">The struct to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no data source is set, only whitespace is left or reading failed.</returns>
    public bool TryPopulate<T>(ref T item) where T : struct
    {
        serializerLock.Enter();
        try
        {
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the stream as data source and populates the struct with the first value.
    /// </summary>
    /// <param name="stream">The stream providing UTF-8 JSON.</param>
    /// <param name="item">The struct to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryPopulate<T>(Stream stream, ref T item) where T : struct
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(stream);
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the JSON string as data source and populates the struct with the first value.
    /// </summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="item">The struct to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryPopulate<T>(string json, ref T item) where T : struct
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(json);
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the JSON fragment as data source and populates the struct with the first value.
    /// </summary>
    /// <param name="json">The JSON fragment (string or UTF-8 based).</param>
    /// <param name="item">The struct to populate; unchanged if the fragment is empty, and possibly partially populated if reading fails.</param>
    /// <returns>True on success; false if the fragment is empty, no value is available or reading failed.</returns>
    public bool TryPopulate<T>(JsonFragment json, ref T item) where T : struct
    {
        serializerLock.Enter();
        try
        {
            if (json.IsString) SetDataSourceUnlocked(json.JsonString);
            else if (json.IsUtf8) SetDataSourceUnlocked(json.JsonUtf8);
            else return false;
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <inheritdoc cref="TryPopulate{T}(ByteSegment, ref T)"/>
    public bool TryPopulate<T>(byte[] utf8Bytes, ref T item) where T : struct => TryPopulate(new ByteSegment(utf8Bytes, true), ref item);

    /// <summary>
    /// Sets the UTF-8 bytes as data source and populates the struct with the first value.
    /// </summary>
    /// <param name="utf8Bytes">The UTF-8 encoded JSON.</param>
    /// <param name="item">The struct to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryPopulate<T>(ByteSegment utf8Bytes, ref T item) where T : struct
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(utf8Bytes);
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Populates the existing object with the next value from the current data source: members present in the JSON are
    /// overwritten, all others keep their values. The reader is selected by the runtime type of <paramref name="item"/>.
    /// </summary>
    /// <remarks>
    /// The object is populated in place. If the reader has to replace the instance (e.g. for a JSON <c>null</c>),
    /// the replacement cannot be passed back and is discarded; use <c>TryDeserialize</c> in such cases.
    /// </remarks>
    /// <param name="item">The object to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no data source is set, only whitespace is left or reading failed.</returns>
    public bool TryPopulate<T>(T item) where T : class
    {
        serializerLock.Enter();
        try
        {
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the stream as data source and populates the existing object with the first value.
    /// </summary>
    /// <param name="stream">The stream providing UTF-8 JSON.</param>
    /// <param name="item">The object to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryPopulate<T>(Stream stream, T item) where T : class
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(stream);
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the JSON string as data source and populates the existing object with the first value.
    /// </summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="item">The object to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryPopulate<T>(string json, T item) where T : class
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(json);
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <summary>
    /// Sets the UTF-8 bytes as data source and populates the existing object with the first value.
    /// </summary>
    /// <param name="utf8Bytes">The UTF-8 encoded JSON.</param>
    /// <param name="item">The object to populate; it may be partially populated if reading fails.</param>
    /// <returns>True on success; false if no value is available or reading failed.</returns>
    public bool TryPopulate<T>(ByteSegment utf8Bytes, T item) where T : class
    {
        serializerLock.Enter();
        try
        {
            SetDataSourceUnlocked(utf8Bytes);
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

    /// <inheritdoc cref="TryPopulate{T}(ByteSegment, T)"/>
    public bool TryPopulate<T>(byte[] utf8Bytes, T item) where T : class => TryPopulate(new ByteSegment(utf8Bytes, true), item);

    /// <summary>
    /// Sets the JSON fragment as data source and populates the existing object with the first value.
    /// </summary>
    /// <param name="json">The JSON fragment (string or UTF-8 based).</param>
    /// <param name="item">The object to populate; unchanged if the fragment is empty, and possibly partially populated if reading fails.</param>
    /// <returns>True on success; false if the fragment is empty, no value is available or reading failed.</returns>
    public bool TryPopulate<T>(JsonFragment json, T item) where T : class
    {
        serializerLock.Enter();
        try
        {
            if (json.IsString) SetDataSourceUnlocked(json.JsonString);
            else if (json.IsUtf8) SetDataSourceUnlocked(json.JsonUtf8);
            else return false;
            return TryPopulateLocked(ref item);
        }
        finally
        {
            serializerLock.Exit();
        }
    }

}

using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace FeatureLoom.Serialization;

public sealed partial class JsonSerializer
{
    /// <summary>
    /// Curated API for writing a single JSON value. Deliberately offers no structural tokens
    /// (braces, brackets, commas, field names), so a value handler cannot produce output that
    /// breaks the wrapper the serializer builds around it.
    /// </summary>
    public sealed class ValueWriteApi
    {
        internal readonly JsonUTF8StreamWriter writer;

        internal ValueWriteApi(JsonUTF8StreamWriter writer) => this.writer = writer;

        /// <summary>Writes <c>null</c>.</summary>
        public void WriteNull() => writer.WriteNullValue();
        /// <summary>Writes the string as escaped JSON string, or <c>null</c> if it is null.</summary>
        public void WriteString(string value) => writer.WriteStringValue(value);
        /// <summary>Writes the text segment as escaped JSON string, or <c>null</c> if the segment is invalid.</summary>
        public void WriteString(TextSegment value) => writer.WriteTextSegmentValue(value);
#if !NETSTANDARD2_0
        /// <summary>Writes the characters as escaped JSON string.</summary>
        public void WriteString(ReadOnlySpan<char> value) => writer.WriteStringValue(value);
#endif
        /// <summary>Writes <c>true</c> or <c>false</c>.</summary>
        public void WriteBool(bool value) => writer.WriteBoolValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteInt(int value) => writer.WriteIntValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteLong(long value) => writer.WriteLongValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteUlong(ulong value) => writer.WriteUlongValue(value);
        /// <summary>Writes the value as JSON number; NaN and infinities are written as the strings "NaN", "Infinity" and "-Infinity".</summary>
        public void WriteDouble(double value) => writer.WriteDoubleValue(value);
        /// <summary>Writes the value as JSON number; NaN and infinities are written as the strings "NaN", "Infinity" and "-Infinity".</summary>
        public void WriteFloat(float value) => writer.WriteFloatValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteDecimal(decimal value) => writer.WriteDecimalValue(value);
        /// <summary>Writes the value as JSON string in the format <c>xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx</c>.</summary>
        public void WriteGuid(Guid value) => writer.WriteGuidValue(value);
        /// <summary>Writes the value as ISO 8601 JSON string, including fractional seconds and the time zone designator depending on <see cref="DateTime.Kind"/>.</summary>
        public void WriteDateTime(DateTime value) => writer.WriteDateTimeValue(value);

        /// <summary>
        /// Writes an already formatted JSON fragment. The caller is responsible for it being
        /// valid JSON; nothing is escaped or validated.
        /// </summary>
        public void WriteRawJson(string json) => writer.WriteRawJsonFragment(json);

        /// <inheritdoc cref="WriteRawJson(string)"/>
        public void WriteRawJson(JsonFragment json) => writer.WriteRawJsonFragment(json);

        /// <inheritdoc cref="WriteRawJson(string)"/>
        public void WriteRawJson(TextSegment json) => writer.WriteRawJsonFragment(json);

#if !NETSTANDARD2_0
        /// <inheritdoc cref="WriteRawJson(string)"/>
        public void WriteRawJson(ReadOnlySpan<char> json) => writer.WriteRawJsonFragment(json);
#endif
    }

    /// <summary>
    /// Escape hatch API for handlers that need full control over the emitted tokens, including
    /// structure. Everything the serializer would normally guarantee (balanced braces, correct
    /// separators) becomes the handler's responsibility.
    /// </summary>
    public sealed class RawWriteApi
    {
        internal readonly JsonUTF8StreamWriter writer;

        internal RawWriteApi(JsonUTF8StreamWriter writer) => this.writer = writer;

        /// <summary>Writes <c>{</c> (increasing the indentation level if indented formatting is enabled).</summary>
        /// <exception cref="InvalidOperationException">The configured maximum nesting depth is exceeded.</exception>
        public void OpenObject() => writer.OpenObject();
        /// <summary>Writes <c>}</c> (decreasing the indentation level if indented formatting is enabled).</summary>
        public void CloseObject() => writer.CloseObject();
        /// <summary>Writes <c>[</c> (increasing the indentation level if indented formatting is enabled).</summary>
        /// <exception cref="InvalidOperationException">The configured maximum nesting depth is exceeded.</exception>
        public void OpenArray() => writer.OpenArray();
        /// <summary>Writes <c>]</c> (decreasing the indentation level if indented formatting is enabled).</summary>
        public void CloseArray() => writer.CloseArray();
        /// <summary>Writes <c>,</c> (followed by a line break if indented formatting is enabled).</summary>
        public void WriteComma() => writer.WriteComma();
        /// <summary>Writes <c>:</c>.</summary>
        public void WriteColon() => writer.WriteColon();
        /// <summary>Writes the field name as escaped JSON string followed by the colon.</summary>
        public void WriteFieldName(string fieldName) => writer.WriteFieldName(fieldName);
        /// <summary>Writes the field name as escaped JSON string followed by the colon.</summary>
        public void WriteFieldName(TextSegment fieldName) => writer.WriteFieldName(fieldName);
#if !NETSTANDARD2_0
        /// <summary>Writes the field name as escaped JSON string followed by the colon.</summary>
        public void WriteFieldName(ReadOnlySpan<char> fieldName) => writer.WriteFieldName(fieldName);
#endif

        /// <summary>
        /// Writes a field name (including the trailing colon) that was encoded once via
        /// <see cref="WriterPreparationApi.PrepareFieldName(string)"/>.
        /// </summary>
        public void WritePrepared(byte[] preparedBytes) => writer.WritePreparedBytes(preparedBytes);

        /// <inheritdoc cref="WritePrepared(byte[])"/>
        public void WritePrepared(ByteSegment preparedBytes) => writer.WritePreparedBytes(preparedBytes);

#if !NETSTANDARD2_0
        /// <inheritdoc cref="WritePrepared(byte[])"/>
        public void WritePrepared(ReadOnlySpan<byte> preparedBytes) => writer.WritePreparedBytes(preparedBytes);
#endif

        /// <summary>Writes <c>null</c>.</summary>
        public void WriteNull() => writer.WriteNullValue();
        /// <summary>Writes the string as escaped JSON string, or <c>null</c> if it is null.</summary>
        public void WriteString(string value) => writer.WriteStringValue(value);
        /// <summary>Writes the text segment as escaped JSON string, or <c>null</c> if the segment is invalid.</summary>
        public void WriteString(TextSegment value) => writer.WriteTextSegmentValue(value);
#if !NETSTANDARD2_0
        /// <summary>Writes the characters as escaped JSON string.</summary>
        public void WriteString(ReadOnlySpan<char> value) => writer.WriteStringValue(value);
#endif
        /// <summary>Writes <c>true</c> or <c>false</c>.</summary>
        public void WriteBool(bool value) => writer.WriteBoolValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteInt(int value) => writer.WriteIntValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteUint(uint value) => writer.WriteUintValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteLong(long value) => writer.WriteLongValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteUlong(ulong value) => writer.WriteUlongValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteShort(short value) => writer.WriteShortValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteUshort(ushort value) => writer.WriteUshortValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteByte(byte value) => writer.WriteByteValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteSbyte(sbyte value) => writer.WriteSbyteValue(value);
        /// <summary>Writes the value as JSON number; NaN and infinities are written as the strings "NaN", "Infinity" and "-Infinity".</summary>
        public void WriteDouble(double value) => writer.WriteDoubleValue(value);
        /// <summary>Writes the value as JSON number; NaN and infinities are written as the strings "NaN", "Infinity" and "-Infinity".</summary>
        public void WriteFloat(float value) => writer.WriteFloatValue(value);
        /// <summary>Writes the value as JSON number.</summary>
        public void WriteDecimal(decimal value) => writer.WriteDecimalValue(value);
        /// <summary>Writes the value as JSON string in the format <c>xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx</c>.</summary>
        public void WriteGuid(Guid value) => writer.WriteGuidValue(value);
        /// <summary>Writes the value as ISO 8601 JSON string, including fractional seconds and the time zone designator depending on <see cref="DateTime.Kind"/>.</summary>
        public void WriteDateTime(DateTime value) => writer.WriteDateTimeValue(value);

        /// <summary>
        /// Writes an already formatted JSON fragment. The caller is responsible for it being
        /// valid JSON; nothing is escaped or validated.
        /// </summary>
        public void WriteRawJson(string json) => writer.WriteRawJsonFragment(json);

        /// <inheritdoc cref="WriteRawJson(string)"/>
        public void WriteRawJson(JsonFragment json) => writer.WriteRawJsonFragment(json);

        /// <inheritdoc cref="WriteRawJson(string)"/>
        public void WriteRawJson(TextSegment json) => writer.WriteRawJsonFragment(json);

#if !NETSTANDARD2_0
        /// <inheritdoc cref="WriteRawJson(string)"/>
        public void WriteRawJson(ReadOnlySpan<char> json) => writer.WriteRawJsonFragment(json);
#endif
    }

    /// <summary>
    /// Phase-1 API for building a custom type writer.
    /// <para>
    /// Every method prepares a writer that is used later for each value of the type. Anything
    /// done here happens once per type; anything done in the returned delegate happens per
    /// value. Moving work into this phase is what makes a custom writer fast.
    /// </para>
    /// </summary>
    public sealed class WriterPreparationApi
    {
        readonly JsonSerializer serializer;

        internal WriterPreparationApi(JsonSerializer serializer) => this.serializer = serializer;

        internal JsonSerializer Serializer => serializer;

        /// <summary>
        /// Encodes a field name (including the trailing colon) once, so it can be emitted with a
        /// single buffer copy via <see cref="RawWriteApi.WritePrepared(byte[])"/>. The name is escaped like
        /// names written by the serializer (quotes, backslashes, control characters and lone surrogates).
        /// </summary>
        public byte[] PrepareFieldName(string fieldName)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            return serializer.writer.PrepareFieldNameBytes(fieldName);
        }

        /// <summary>
        /// Encodes a constant JSON fragment as UTF-8 once, so writing it later is a plain buffer
        /// copy instead of a transcoding pass.
        /// </summary>
        /// <remarks>
        /// The returned fragment is deliberately materialized as UTF-8 here: <see cref="JsonFragment"/>
        /// converts lazily and caches into itself, which a copied struct would silently redo on
        /// every write.
        /// </remarks>
        public JsonFragment PrepareRawJson(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            var fragment = new JsonFragment(json);
            _ = fragment.JsonUtf8;
            return fragment;
        }

        /// <summary>
        /// Encodes a <c>"$type":"..."</c> member once, so a writer can emit type information the
        /// serializer would not emit by itself.
        /// <para>
        /// Intended for values that must claim to be a different type than their CLR type, e.g.
        /// when mimicking a DTO or an older version of a class. Combine it with
        /// <see cref="BaseTypeWriteSettings.SetTypeInfoHandling(TypeInfoHandling)"/> set to
        /// <see cref="TypeInfoHandling.AddNoTypeInfo"/> for the same type scope, otherwise the
        /// serializer's own envelope is written in addition to this one.
        /// </para>
        /// </summary>
        /// <param name="typeName">
        /// The name to write, used verbatim. It does not have to name a type that exists in this
        /// process, which is what allows targeting a type that only the consuming system knows.
        /// </param>
        public byte[] PrepareTypeInfo(string typeName)
        {
            if (typeName == null) throw new ArgumentNullException(nameof(typeName));
            return serializer.writer.PrepareTypeInfo(typeName);
        }

        /// <summary>
        /// Encodes a <c>"$type":"..."</c> member for <typeparamref name="TOther"/>, resolving the
        /// name exactly as the serializer would, so a configured custom type name or the
        /// configured name format is honored instead of being hardcoded.
        /// </summary>
        /// <remarks>See <see cref="PrepareTypeInfo(string)"/> for how to suppress the serializer's own envelope.</remarks>
        public byte[] PrepareTypeInfo<TOther>() => serializer.writer.PrepareTypeInfo(serializer.ResolveTypeName(typeof(TOther)));

        /// <summary>
        /// Prepares a writer that represents the value as a single JSON value, e.g. a string or
        /// a number. Such a value has no children, so it can never contain a reference.
        /// </summary>
        public CustomWriter<T> PrepareValueWriter<T>(Action<ValueWriteApi, T> write)
        {
            if (write == null) throw new ArgumentNullException(nameof(write));
            var api = new ValueWriteApi(serializer.writer);
            return new CustomWriter<T>(item => write(api, item), CustomWriterShape.Value, childrenMayContainRefs: false);
        }

        /// <summary>
        /// Prepares a writer that represents the value as a JSON object built from declared
        /// fields. The serializer emits the braces and separators.
        /// </summary>
        public CustomWriter<T> PrepareObjectWriter<T>(Action<ObjectWriterBuilder<T>> build)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            var builder = new ObjectWriterBuilder<T>(serializer);
            build(builder);
            return builder.Build();
        }

        /// <summary>
        /// Prepares a writer that represents the value as a JSON array of <typeparamref name="TItem"/>.
        /// Each item is written by the serializer's writer for <typeparamref name="TItem"/>, so
        /// nested custom writers and settings still apply. The serializer emits the brackets and
        /// separators.
        /// </summary>
        public CustomWriter<T> PrepareArrayWriter<T, TItem>(Func<T, IEnumerable<TItem>> getItems)
            => PrepareArrayWriter(getItems, (Action<BaseTypeWriteSettings>)null);

        /// <summary>
        /// Prepares a writer that represents the value as a JSON array of <typeparamref name="TItem"/>,
        /// written with settings that deviate from the ones configured for that type.
        /// </summary>
        /// <remarks>
        /// The deviating settings are local to this writer and are not shared via the per-type cache.
        /// If an item is polymorphic, the type independent part of the settings is carried over to
        /// the writer of the deviating runtime type as well; settings bound to the declared type,
        /// i.e. a custom type name or custom writer, apply to <typeparamref name="TItem"/> only.
        /// </remarks>
        /// <param name="getItems">Returns the items to write; a null collection results in an empty array.</param>
        /// <param name="configure">Callback that applies the deviating settings.</param>
        public CustomWriter<T> PrepareArrayWriter<T, TItem>(Func<T, IEnumerable<TItem>> getItems, Action<BaseTypeWriteSettings> configure)
        {
            if (getItems == null) throw new ArgumentNullException(nameof(getItems));

            var itemSettings = ObjectWriterBuilder<T>.CreateFieldSettings(configure);
            var itemWriter = serializer.GetCachedTypeWriter(typeof(TItem), itemSettings);
            var writeElement = serializer.CreatePolymorphicValueWriter<TItem>(itemWriter, itemSettings);
            return CreateArrayWriter(getItems, (element, elementName) => writeElement(element, elementName), !JsonSerializer.NoRefTypesIncludingRuntimeTypes<TItem>(itemWriter));
        }

        /// <summary>
        /// Prepares a writer that represents the value as a JSON array whose items are written as
        /// objects built from declared fields. A null item is written as the JSON null literal.
        /// </summary>
        public CustomWriter<T> PrepareArrayWriter<T, TItem>(Func<T, IEnumerable<TItem>> getItems, Action<ObjectWriterBuilder<TItem>> build)
        {
            if (getItems == null) throw new ArgumentNullException(nameof(getItems));
            if (build == null) throw new ArgumentNullException(nameof(build));

            var nested = new ObjectWriterBuilder<TItem>(serializer);
            build(nested);
            var writeNested = nested.Build().writeBody;
            var w = serializer.writer;
            bool canBeNull = ObjectWriterBuilder<TItem>.CanBeNull(typeof(TItem));
            bool trackNames = serializer.settings.requiresItemNames;

            return CreateArrayWriter(getItems, (element, elementName) =>
            {
                if (canBeNull && element == null)
                {
                    w.WriteNullValue();
                    return;
                }
                if (trackNames) serializer.CreateItemInfoForStruct(elementName);
                w.OpenObject();
                writeNested(element);
                w.CloseObject();
                if (trackNames) serializer.UseParentItemInfo();
            }, nested.ChildrenMayContainRefs);
        }

        /// <summary>
        /// Prepares a writer that represents the value as a JSON array whose items are written
        /// with full control over the emitted tokens. The serializer still emits the brackets and
        /// separators, so the action must write exactly one JSON value per item.
        /// </summary>
        public CustomWriter<T> PrepareArrayWriter<T, TItem>(Func<T, IEnumerable<TItem>> getItems, Action<RawWriteApi, TItem> writeItem)
        {
            if (getItems == null) throw new ArgumentNullException(nameof(getItems));
            if (writeItem == null) throw new ArgumentNullException(nameof(writeItem));

            var api = new RawWriteApi(serializer.writer);
            return CreateArrayWriter(getItems, (element, _) => writeItem(api, element), itemsMayContainRefs: true);
        }

        CustomWriter<T> CreateArrayWriter<T, TItem>(Func<T, IEnumerable<TItem>> getItems, Action<TItem, ByteSegment> writeItem, bool itemsMayContainRefs)
        {
            var w = serializer.writer;

            void WriteItems(T item)
            {
                var items = getItems(item);
                if (items == null) return;
                // Index names are only needed for JSONPath refs; GetCollectionIndexName returns default otherwise.
                int index = 0;
                foreach (var element in items)
                {
                    if (index != 0) w.WriteComma();
                    writeItem(element, w.GetCollectionIndexName(index++));
                }
            }

            return new CustomWriter<T>(WriteItems, CustomWriterShape.Array, itemsMayContainRefs);
        }

        /// <summary>
        /// Prepares a writer with full control over the emitted tokens. Use only when the value,
        /// object and array builders cannot express the desired output: the serializer can make
        /// no assumptions about the result, so it must conservatively assume that written
        /// children may contain references.
        /// </summary>
        public CustomWriter<T> PrepareRawWriter<T>(Action<RawWriteApi, T> write)
        {
            if (write == null) throw new ArgumentNullException(nameof(write));
            var api = new RawWriteApi(serializer.writer);
            return new CustomWriter<T>(item => write(api, item), CustomWriterShape.Raw, childrenMayContainRefs: true);
        }

        /// <summary>
        /// Resolves the writer for another type once, so a custom handler can delegate nested
        /// values without paying for a lookup per value.
        /// </summary>
        public Action<TOther> PrepareTypeWriter<TOther>()
        {
            var typeWriter = serializer.GetCachedTypeWriter(typeof(TOther));
            var writeValue = serializer.CreatePolymorphicValueWriter<TOther>(typeWriter);
            return item => writeValue(item, default);
        }

        /// <summary>
        /// Resolves the writer for another type once, using settings that deviate from the ones
        /// configured for that type, e.g. a different type info handling or an own custom writer.
        /// <para>
        /// The resulting writer is local to this preparation and is not shared via the per-type
        /// cache, so the deviating settings cannot leak into other usages of that type.
        /// </para>
        /// </summary>
        /// <param name="configure">Callback that applies the deviating settings.</param>
        public Action<TOther> PrepareTypeWriter<TOther>(Action<TypeWriteSettings<TOther>> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var typeSettings = new TypeWriteSettings<TOther>();
            configure(typeSettings);
            var typeWriter = serializer.GetCachedTypeWriter(typeof(TOther), typeSettings);
            var writeValue = serializer.CreatePolymorphicValueWriter<TOther>(typeWriter, typeSettings);
            return item => writeValue(item, default);
        }
    }

    /// <summary>
    /// Declares the fields of a custom object writer. Field names are encoded once here, so
    /// writing a value only copies prepared bytes.
    /// <para>
    /// Fields are written in declaration order. Declaring them in the order they are most often
    /// read does not change correctness, but keeps the produced JSON stable and comparable.
    /// </para>
    /// </summary>
    public sealed class ObjectWriterBuilder<T>
    {
        readonly JsonSerializer serializer;

        /// <summary>
        /// The declared field writers. Each receives whether a property was already written and
        /// returns that state for the next one, which is what allows a dynamic field to emit any
        /// number of properties, including none.
        /// </summary>
        readonly List<Func<T, bool, bool>> fieldWriters = new();
        bool childrenMayContainRefs;

        /// <summary>
        /// True once a field was declared that writes a variable number of properties. From then on
        /// the separating comma can no longer be baked into the prepared field names, because it is
        /// not known at preparation time whether anything precedes them.
        /// </summary>
        bool needsRuntimeComma;

        internal ObjectWriterBuilder(JsonSerializer serializer) => this.serializer = serializer;

        /// <summary>
        /// Registers a field writer that emits exactly one property, taking care of the separating
        /// comma in whichever way the current declaration state requires.
        /// </summary>
        void AddSingleFieldWriter(byte[] preparedName, bool runtimeComma, Action<T> writeValue)
        {
            var w = serializer.writer;
            fieldWriters.Add((item, anyWritten) =>
            {
                if (runtimeComma && anyWritten) w.WriteComma();
                w.WritePreparedBytes(preparedName);
                writeValue(item);
                return true;
            });
        }

        /// <summary>
        /// Adds a field whose value is written by the serializer's writer for
        /// <typeparamref name="TValue"/>, so nested custom writers and settings still apply.
        /// </summary>
        public ObjectWriterBuilder<T> AddField<TValue>(string fieldName, Func<T, TValue> getValue)
            => AddField(fieldName, getValue, null);

        /// <summary>
        /// Adds a field whose value is written with settings that deviate from the ones configured
        /// for <typeparamref name="TValue"/>, e.g. a different type info handling or type name.
        /// </summary>
        /// <remarks>
        /// The deviating settings are local to this field and are not shared via the per-type cache.
        /// If the value is polymorphic, the type independent part of the settings is carried over to
        /// the writer of the deviating runtime type as well; settings bound to the declared type,
        /// i.e. a custom type name or custom writer, apply to <typeparamref name="TValue"/> only.
        /// </remarks>
        /// <param name="fieldName">Name of the JSON field.</param>
        /// <param name="getValue">Returns the field value from the instance.</param>
        /// <param name="configure">Callback that applies the deviating settings.</param>
        public ObjectWriterBuilder<T> AddField<TValue>(string fieldName, Func<T, TValue> getValue, Action<BaseTypeWriteSettings> configure)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (getValue == null) throw new ArgumentNullException(nameof(getValue));

            byte[] preparedName = PrepareName(fieldName);
            var itemName = PrepareItemName(fieldName);
            bool runtimeComma = needsRuntimeComma;
            var fieldSettings = CreateFieldSettings(configure);
            var valueWriter = serializer.GetCachedTypeWriter(typeof(TValue), fieldSettings);
            if (!JsonSerializer.NoRefTypesIncludingRuntimeTypes<TValue>(valueWriter)) childrenMayContainRefs = true;
            var writeValue = serializer.CreatePolymorphicValueWriter<TValue>(valueWriter, fieldSettings);

            AddSingleFieldWriter(preparedName, runtimeComma, item => writeValue(getValue(item), itemName));
            return this;
        }

        /// <summary>
        /// The item name of a field as used in JSONPath refs, or default if the settings do not
        /// track item names. Encoded like the written field name, so the reader can match it.
        /// </summary>
        ByteSegment PrepareItemName(string fieldName)
            => serializer.settings.requiresItemNames ? new ByteSegment(JsonNameEscaping.EscapedUtf8(fieldName), true) : default;

        /// <summary>
        /// Builds the settings object for a field, or returns <see langword="null"/> if nothing was
        /// configured, so the shared writer of the type can be used.
        /// </summary>
        internal static BaseTypeWriteSettings CreateFieldSettings(Action<BaseTypeWriteSettings> configure)
        {
            if (configure == null) return null;
            var fieldSettings = new BaseTypeWriteSettings();
            configure(fieldSettings);
            return fieldSettings;
        }

        /// <summary>
        /// Adds a field whose value is written with full control over the emitted tokens. Use only
        /// when the other field methods cannot express the desired output: the serializer can make
        /// no assumptions about the result, so it must conservatively assume that written children
        /// may contain references. The action must write exactly one JSON value.
        /// </summary>
        public ObjectWriterBuilder<T> AddRawField(string fieldName, Action<RawWriteApi, T> writeRaw)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (writeRaw == null) throw new ArgumentNullException(nameof(writeRaw));

            byte[] preparedName = PrepareName(fieldName);
            bool runtimeComma = needsRuntimeComma;
            var api = new RawWriteApi(serializer.writer);
            childrenMayContainRefs = true;

            AddSingleFieldWriter(preparedName, runtimeComma, item => writeRaw(api, item));
            return this;
        }

        /// <summary>
        /// Adds a field that is written as a nested JSON object, built with its own field
        /// declarations. The serializer emits the braces and separators; a null value is written
        /// as the JSON null literal.
        /// </summary>
        public ObjectWriterBuilder<T> AddObject<TValue>(string fieldName, Func<T, TValue> getValue, Action<ObjectWriterBuilder<TValue>> build)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (getValue == null) throw new ArgumentNullException(nameof(getValue));
            if (build == null) throw new ArgumentNullException(nameof(build));

            byte[] preparedName = PrepareName(fieldName);
            var itemName = PrepareItemName(fieldName);
            bool runtimeComma = needsRuntimeComma;
            var nested = new ObjectWriterBuilder<TValue>(serializer);
            build(nested);
            var writeNested = nested.Build().writeBody;
            if (nested.childrenMayContainRefs) childrenMayContainRefs = true;
            var w = serializer.writer;
            bool canBeNull = CanBeNull(typeof(TValue));

            AddSingleFieldWriter(preparedName, runtimeComma, item =>
            {
                var value = getValue(item);
                if (canBeNull && value == null)
                {
                    w.WriteNullValue();
                    return;
                }
                // The nested object is no tracked item itself, but it is a JSONPath segment for refs to its children.
                if (itemName.IsValid) serializer.CreateItemInfoForStruct(itemName);
                w.OpenObject();
                writeNested(value);
                w.CloseObject();
                if (itemName.IsValid) serializer.UseParentItemInfo();
            });
            return this;
        }

        /// <summary>
        /// Adds a field that is written as a JSON array. Each item is written by the serializer's
        /// writer for <typeparamref name="TItem"/>, so nested custom writers and settings still
        /// apply. A null collection is written as the JSON null literal.
        /// </summary>
        public ObjectWriterBuilder<T> AddArray<TItem>(string fieldName, Func<T, IEnumerable<TItem>> getItems)
            => AddArray(fieldName, getItems, (Action<BaseTypeWriteSettings>)null);

        /// <summary>
        /// Adds a field that is written as a JSON array whose items are written with settings that
        /// deviate from the ones configured for <typeparamref name="TItem"/>.
        /// </summary>
        /// <inheritdoc cref="AddField{TValue}(string, Func{T, TValue}, Action{BaseTypeWriteSettings})" path="/remarks"/>
        /// <param name="fieldName">Name of the JSON field.</param>
        /// <param name="getItems">Returns the items from the instance; a null collection is written as the JSON null literal.</param>
        /// <param name="configure">Callback that applies the deviating settings.</param>
        public ObjectWriterBuilder<T> AddArray<TItem>(string fieldName, Func<T, IEnumerable<TItem>> getItems, Action<BaseTypeWriteSettings> configure)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (getItems == null) throw new ArgumentNullException(nameof(getItems));

            byte[] preparedName = PrepareName(fieldName);
            var itemSettings = CreateFieldSettings(configure);
            var itemWriter = serializer.GetCachedTypeWriter(typeof(TItem), itemSettings);
            if (!JsonSerializer.NoRefTypesIncludingRuntimeTypes<TItem>(itemWriter)) childrenMayContainRefs = true;
            var writeElement = serializer.CreatePolymorphicValueWriter<TItem>(itemWriter, itemSettings);
            var w = serializer.writer;

            AddArrayField(fieldName, preparedName, w, getItems, (element, elementName) => writeElement(element, elementName));
            return this;
        }

        /// <summary>
        /// Adds a field that is written as a JSON array of nested objects, each built with its own
        /// field declarations. A null collection is written as the JSON null literal.
        /// </summary>
        public ObjectWriterBuilder<T> AddArray<TItem>(string fieldName, Func<T, IEnumerable<TItem>> getItems, Action<ObjectWriterBuilder<TItem>> build)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (getItems == null) throw new ArgumentNullException(nameof(getItems));
            if (build == null) throw new ArgumentNullException(nameof(build));

            byte[] preparedName = PrepareName(fieldName);
            var nested = new ObjectWriterBuilder<TItem>(serializer);
            build(nested);
            var writeNested = nested.Build().writeBody;
            if (nested.childrenMayContainRefs) childrenMayContainRefs = true;
            var w = serializer.writer;
            bool canBeNull = CanBeNull(typeof(TItem));
            bool trackNames = serializer.settings.requiresItemNames;

            AddArrayField(fieldName, preparedName, w, getItems, (element, elementName) =>
            {
                if (canBeNull && element == null)
                {
                    w.WriteNullValue();
                    return;
                }
                if (trackNames) serializer.CreateItemInfoForStruct(elementName);
                w.OpenObject();
                writeNested(element);
                w.CloseObject();
                if (trackNames) serializer.UseParentItemInfo();
            });
            return this;
        }

        void AddArrayField<TItem>(string fieldName, byte[] preparedName, JsonUTF8StreamWriter w, Func<T, IEnumerable<TItem>> getItems, Action<TItem, ByteSegment> writeItem)
        {
            var itemName = PrepareItemName(fieldName);
            AddSingleFieldWriter(preparedName, needsRuntimeComma, item =>
            {
                var items = getItems(item);
                if (items == null)
                {
                    w.WriteNullValue();
                    return;
                }
                // The array is no tracked item itself, but it is a JSONPath segment for refs to its elements.
                if (itemName.IsValid) serializer.CreateItemInfoForStruct(itemName);
                w.OpenArray();
                int index = 0;
                foreach (var element in items)
                {
                    if (index != 0) w.WriteComma();
                    writeItem(element, w.GetCollectionIndexName(index++));
                }
                w.CloseArray();
                if (itemName.IsValid) serializer.UseParentItemInfo();
            });
        }

        static internal bool CanBeNull(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

        internal bool ChildrenMayContainRefs => childrenMayContainRefs;

        /// <summary>
        /// Adds all members the serializer would write for <typeparamref name="T"/> by default,
        /// so a custom writer can extend the regular output instead of replacing it. The data
        /// selection, the JsonIgnore/JsonInclude attributes and the per-member settings (including
        /// <c>SetIgnore</c>) are all honored, exactly as without a custom writer.
        /// </summary>
        /// <remarks>
        /// Only the members of <typeparamref name="T"/> itself are written. A value of a derived
        /// runtime type is not resolved here, because the members are determined once while the
        /// writer is prepared.
        /// </remarks>
        public ObjectWriterBuilder<T> AddExistingFields()
        {
            serializer.settings.TryGetTypeSettings(typeof(T), out var typeSettings);
            // The comma of the first member depends on what was declared before it, which is not
            // known here, so the members always write their own separators.
            var memberWriters = serializer.CreateMemberValueWriters<T>(typeof(T), typeSettings, mergeCommas: false, out bool allFieldsNoRefs);
            if (!allFieldsNoRefs) childrenMayContainRefs = true;
            if (memberWriters.Length == 0) return this;

            var w = serializer.writer;

            fieldWriters.Add((item, anyWritten) =>
            {
                for (int i = 0; i < memberWriters.Length; i++)
                {
                    if (anyWritten) w.WriteComma();
                    memberWriters[i].Invoke(item);
                    anyWritten = true;
                }
                return true;
            });
            return this;
        }

        /// <summary>
        /// Adds a field that writes a variable number of properties directly into the surrounding
        /// object, so an object can carry dynamic properties next to its declared fields without
        /// falling back to raw mode. The property names are written at runtime and are therefore
        /// not prepared; declared fields are the cheaper choice whenever the names are known.
        /// </summary>
        /// <remarks>
        /// The serializer emits the separating commas, so the callback may write no properties at
        /// all. Nothing prevents a name from colliding with another property of the same object;
        /// keeping the names distinct is up to the caller.
        /// </remarks>
        public ObjectWriterBuilder<T> AddDynamicFields(Action<DynamicFieldWriteApi, T> writeFields)
        {
            if (writeFields == null) throw new ArgumentNullException(nameof(writeFields));

            var w = serializer.writer;
            var api = new DynamicFieldWriteApi(serializer);
            // The number of properties is only known at write time, so every field that follows
            // has to decide about its separating comma at runtime as well.
            needsRuntimeComma = true;
            childrenMayContainRefs = true;

            fieldWriters.Add((item, anyWritten) =>
            {
                api.Begin(anyWritten);
                writeFields(api, item);
                return api.AnyWritten;
            });
            return this;
        }

        /// <summary>
        /// Adds a field that is written as a nested JSON object whose properties are all dynamic.
        /// The serializer emits the braces and separators; a null value is written as the JSON
        /// null literal.
        /// </summary>
        public ObjectWriterBuilder<T> AddDynamicObject<TValue>(string fieldName, Func<T, TValue> getValue, Action<DynamicFieldWriteApi, TValue> writeFields)
        {
            if (fieldName == null) throw new ArgumentNullException(nameof(fieldName));
            if (getValue == null) throw new ArgumentNullException(nameof(getValue));
            if (writeFields == null) throw new ArgumentNullException(nameof(writeFields));

            byte[] preparedName = PrepareName(fieldName);
            var itemName = PrepareItemName(fieldName);
            bool runtimeComma = needsRuntimeComma;
            var w = serializer.writer;
            var api = new DynamicFieldWriteApi(serializer);
            bool canBeNull = CanBeNull(typeof(TValue));
            childrenMayContainRefs = true;

            AddSingleFieldWriter(preparedName, runtimeComma, item =>
            {
                var value = getValue(item);
                if (canBeNull && value == null)
                {
                    w.WriteNullValue();
                    return;
                }
                if (itemName.IsValid) serializer.CreateItemInfoForStruct(itemName);
                w.OpenObject();
                api.Begin(false);
                writeFields(api, value);
                w.CloseObject();
                if (itemName.IsValid) serializer.UseParentItemInfo();
            });
            return this;
        }

        /// <summary>
        /// Encodes the field name, including its colon and, for all but the first field, the
        /// separating comma, so it can be emitted with a single buffer copy. Once a field with a
        /// variable number of properties was declared, the comma cannot be baked in anymore and is
        /// written at runtime instead.
        /// </summary>
        byte[] PrepareName(string fieldName)
        {
            byte[] nameAndColon = serializer.writer.PrepareFieldNameBytes(fieldName);
            if (fieldWriters.Count == 0 || needsRuntimeComma) return nameAndColon;

            var withComma = new byte[nameAndColon.Length + 1];
            withComma[0] = (byte)',';
            Array.Copy(nameAndColon, 0, withComma, 1, nameAndColon.Length);
            return withComma;
        }

        internal CustomWriter<T> Build()
        {
            var writers = fieldWriters.ToArray();
            Action<T> writeBody;
            switch (writers.Length)
            {
                case 0: writeBody = _ => { }; break;
                case 1:
                    var single = writers[0];
                    writeBody = item => single(item, false);
                    break;
                default:
                    writeBody = item =>
                    {
                        bool anyWritten = false;
                        for (int i = 0; i < writers.Length; i++) anyWritten = writers[i](item, anyWritten);
                    };
                    break;
            }
            return new CustomWriter<T>(writeBody, CustomWriterShape.Object, childrenMayContainRefs);
        }
    }

    /// <summary>
    /// Writes properties whose names are only known at write time. Handed to the callbacks of
    /// <see cref="ObjectWriterBuilder{T}.AddDynamicFields"/> and
    /// <see cref="ObjectWriterBuilder{T}.AddDynamicObject"/>, which take care of the surrounding
    /// object and of the separating commas, so any number of properties may be written, including
    /// none.
    /// </summary>
    public sealed class DynamicFieldWriteApi
    {
        readonly JsonSerializer serializer;
        readonly JsonUTF8StreamWriter writer;
        readonly Func<Type, CachedTypeWriter> resolveRuntimeWriter;
        bool anyWritten;

        internal DynamicFieldWriteApi(JsonSerializer serializer)
        {
            this.serializer = serializer;
            this.writer = serializer.writer;
            this.resolveRuntimeWriter = serializer.CreateDeviatingWriterResolver(null);
        }

        /// <summary>
        /// Resets the state for one object, carrying over whether a property was already written
        /// into the same object by a preceding declared field.
        /// </summary>
        internal void Begin(bool anyWritten) => this.anyWritten = anyWritten;

        /// <summary>True if this API wrote at least one property since <see cref="Begin"/>.</summary>
        internal bool AnyWritten => anyWritten;

        void WriteSeparator()
        {
            if (anyWritten) writer.WriteComma();
            anyWritten = true;
        }

        /// <summary>
        /// Writes a property whose value is written by the serializer's writer for
        /// <typeparamref name="TValue"/>, so nested custom writers and settings still apply.
        /// </summary>
        public void WriteField<TValue>(string name, TValue value)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            WriteSeparator();
            WriteValue(value, writer.WriteFieldNameWithItemName(name));
        }

        /// <inheritdoc cref="WriteField{TValue}(string, TValue)"/>
        public void WriteField<TValue>(TextSegment name, TValue value)
        {
            WriteSeparator();
            WriteValue(value, writer.WriteFieldNameWithItemName(name));
        }

#if !NETSTANDARD2_0
        /// <inheritdoc cref="WriteField{TValue}(string, TValue)"/>
        public void WriteField<TValue>(ReadOnlySpan<char> name, TValue value)
        {
            WriteSeparator();
            WriteValue(value, writer.WriteFieldNameWithItemName(name));
        }
#endif

        /// <summary>
        /// Writes the value with the writer of its runtime type, so a value declared as
        /// <see cref="object"/> is written with all its members. The writer is resolved per value
        /// because the type is only known at write time.
        /// </summary>
        void WriteValue<TValue>(TValue value, ByteSegment itemName)
        {
            if (value == null)
            {
                writer.WriteNullValue();
                return;
            }
            resolveRuntimeWriter(value.GetType()).WriteItemOfRuntimeType(value, itemName);
        }
    }

    /// <summary>Output shape a custom writer produces, which determines the wrapper around it.</summary>
    internal enum CustomWriterShape
    {
        Value,
        Object,
        Array,
        Raw
    }

    /// <summary>
    /// Result of a phase-1 preparation: the per-value write action plus the facts the serializer
    /// needs to wrap it correctly. Created only through <see cref="WriterPreparationApi"/>.
    /// </summary>
    public sealed class CustomWriter<T>
    {
        internal readonly Action<T> writeBody;
        internal readonly CustomWriterShape shape;
        internal readonly bool childrenMayContainRefs;

        internal CustomWriter(Action<T> writeBody, CustomWriterShape shape, bool childrenMayContainRefs)
        {
            this.writeBody = writeBody;
            this.shape = shape;
            this.childrenMayContainRefs = childrenMayContainRefs;
        }
    }

    /// <summary>
    /// Registered custom writer: matches types and runs the phase-1 preparation for them.
    /// Matching happens once per type, when the type's writer is created, never per value.
    /// </summary>
    internal sealed class CustomTypeWriterCreator<T> : ITypeHandlerCreator
    {
        readonly Func<WriterPreparationApi, CustomWriter<T>> prepare;
        readonly Func<Type, bool> supportsType;

        /// <summary>
        /// Exact type registration, stored in the type settings and found by direct lookup.
        /// </summary>
        internal CustomTypeWriterCreator(Func<WriterPreparationApi, CustomWriter<T>> prepare)
        {
            this.prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
        }

        /// <summary>
        /// Predicate registration, matched by scanning the registered convention based handlers.
        /// </summary>
        internal CustomTypeWriterCreator(Func<WriterPreparationApi, CustomWriter<T>> prepare, Func<Type, bool> supportsType)
        {
            this.prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
            this.supportsType = supportsType ?? throw new ArgumentNullException(nameof(supportsType));
        }

        public bool SupportsType(Type type)
        {
            if (supportsType != null) return supportsType(type);
            return typeof(T) == type;
        }

        public void CreateTypeHandler(JsonSerializer serializer, CachedTypeWriter typeWriter, Type type)
        {
            if (!type.IsAssignableTo(typeof(T))) throw new ArgumentException($"The custom writer for type {typeof(T).FullName} is not compatible with the actual item type {type.FullName}");

            var customWriter = prepare(new WriterPreparationApi(serializer));
            serializer.ApplyCustomWriter(typeWriter, customWriter, type);
        }
    }

    /// <summary>
    /// Wraps the prepared body according to its shape and applies it to the cached type writer.
    /// The shape is what tells the serializer how the value must be framed (type info object,
    /// braces, brackets) and whether written children can contain references.
    /// </summary>
    internal void ApplyCustomWriter<T>(CachedTypeWriter typeWriter, CustomWriter<T> customWriter, Type handlerType)
    {
        switch (customWriter.shape)
        {
            case CustomWriterShape.Value:
                typeWriter.SetItemWriter(CreatePrimitiveItemWriter(typeWriter, customWriter.writeBody), false);
                // A single value has no children, so it can never contain a reference path,
                // even when the handled type itself is a reference type (e.g. string).
                typeWriter.ForceNoRefTypes();
                break;
            case CustomWriterShape.Object:
                typeWriter.SetItemWriter(CreateObjectItemWriter(typeWriter, customWriter.writeBody), customWriter.childrenMayContainRefs);
                break;
            case CustomWriterShape.Array:
                typeWriter.SetItemWriter(CreateArrayItemWriter(typeWriter, customWriter.writeBody), customWriter.childrenMayContainRefs);
                break;
            case CustomWriterShape.Raw:
                typeWriter.SetItemWriter(CreatePrimitiveItemWriter(typeWriter, customWriter.writeBody), customWriter.childrenMayContainRefs);
                break;
        }
        typeWriter.OverrideHandlerType(handlerType);
    }
}

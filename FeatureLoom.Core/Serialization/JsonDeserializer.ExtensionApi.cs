using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using System;
using System.Collections;
using System.Collections.Generic;

namespace FeatureLoom.Serialization;

public sealed partial class JsonDeserializer
{
    PreparationApi preparationApi;
    ExtensionApi extensionApi;

    /// <summary>
    /// API passed to a custom type reader during its one-time preparation. It builds the reader delegates
    /// (value, object, array or nested type readers) that are later executed per value.
    /// </summary>
    public sealed class PreparationApi
    {
        readonly JsonDeserializer deserializer;
        BaseTypeSettings currentTypeSettings;
        /// <summary>Creates a preparation API bound to <paramref name="deserializer"/>. Normally provided by the deserializer.</summary>
        /// <param name="deserializer">The deserializer whose readers and settings are used.</param>
        public PreparationApi(JsonDeserializer deserializer)
        {
            this.deserializer = deserializer;
        }

        /// <summary>
        /// Prepares a reader for <typeparamref name="T"/> that reuses the normal deserialization of that type,
        /// e.g. to read a nested value from within a custom reader.
        /// </summary>
        /// <param name="typeSettingsOverride">
        /// Optional context-local settings. If null, the configured (cached) reader of <typeparamref name="T"/> is used;
        /// otherwise a separate reader is created with these settings applied.
        /// </param>
        /// <returns>A delegate reading the next value; its argument is an optional existing item to populate.</returns>
        public Func<T,T> PrepareTypeReader<T>(TypeSettings<T> typeSettingsOverride = null)
        {
            if (typeSettingsOverride == null)
            {
                var typeReader = deserializer.GetCachedTypeReader(typeof(T));
                if (typeReader.IsNoCheckPossible<T>()) return (itemToPopulate) => typeReader.ReadValue_NoCheck<T>(itemToPopulate);
                else return (itemToPopulate) => typeReader.ReadValue_CheckProposed<T>(itemToPopulate);
            }
            else
            {
                var typeReader = deserializer.CreateCachedTypeReader(typeof(T), typeSettingsOverride);
                if (typeReader.IsNoCheckPossible<T>()) return (itemToPopulate) => typeReader.ReadValue_NoCheck<T>(itemToPopulate);
                else return (itemToPopulate) => typeReader.ReadValue_CheckProposed<T>(itemToPopulate);
            }
        }

        /// <summary>
        /// Prepares a context-local reader using settings that are merged onto the configured settings for <typeparamref name="T"/>.
        /// </summary>
        /// <param name="configure">Callback configuring the local reader. It must not be <see langword="null"/>.</param>
        /// <remarks>The prepared reader is isolated from the shared per-type cache.</remarks>
        public Func<T, T> PrepareTypeReader<T>(Action<TypeSettings<T>> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));
            var typeSettings = new TypeSettings<T>();
            configure(typeSettings);
            return PrepareTypeReader(typeSettings);
        }

        /// <summary>
        /// Prepares the normal reader for <typeparamref name="T"/> while retaining its configured non-custom settings.
        /// </summary>
        /// <remarks>The configured custom reader is bypassed, preventing recursion when called from that reader's preparation.</remarks>
        public Func<T, T> PrepareNonCustomTypeReader<T>() =>
            PrepareTypeReader<T>(new TypeSettings<T> { suppressCustomTypeReader = true });

        /// <summary>Prepares a declarative JSON object reader.</summary>
        /// <param name="build">Callback declaring fields and unknown-field behavior.</param>
        public Func<ExtensionApi, T, T> PrepareObjectReader<T>(Action<ObjectReaderBuilder<T>> build)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            var builder = new ObjectReaderBuilder<T>(deserializer, currentTypeSettings);
            build(builder);
            return builder.Build();
        }

        /// <summary>Adapts a raw value-reading callback for use as a prepared custom reader.</summary>
        /// <param name="readValue">Callback that reads exactly one JSON value.</param>
        public Func<ExtensionApi, T> PrepareValueReader<T>(Func<ExtensionApi, T> readValue) =>
            readValue ?? throw new ArgumentNullException(nameof(readValue));

        /// <summary>Prepares an array reader using the configured reader for each element.</summary>
        /// <typeparam name="TCollection">Collection type returned by the constructor.</typeparam>
        /// <typeparam name="TElement">JSON array element type.</typeparam>
        /// <param name="constructor">Creates the result from the completely read element sequence.</param>
        public Func<ExtensionApi, TCollection> PrepareArrayReader<TCollection, TElement>(Func<IEnumerable<TElement>, TCollection> constructor) =>
            PrepareArrayReader(constructor, null);

        /// <summary>Prepares an array reader using context-local settings for each element.</summary>
        /// <typeparam name="TCollection">Collection type returned by the constructor.</typeparam>
        /// <typeparam name="TElement">JSON array element type.</typeparam>
        /// <param name="constructor">Creates the result from the completely read element sequence.</param>
        /// <param name="configureElement">Optional context-local element settings.</param>
        public Func<ExtensionApi, TCollection> PrepareArrayReader<TCollection, TElement>(
            Func<IEnumerable<TElement>, TCollection> constructor,
            Action<TypeSettings<TElement>> configureElement)
        {
            if (constructor == null) throw new ArgumentNullException(nameof(constructor));
            Func<TElement, TElement> readElement = configureElement == null
                ? PrepareTypeReader<TElement>()
                : PrepareTypeReader(configureElement);

            return api =>
            {
                if (api.TryReadNullValue()) return default;
                if (api.SkipWhiteSpaces() != (byte)'[') throw new Exception("Failed reading array");
                api.TryNextByte();
                var elements = new List<TElement>();
                bool afterComma = false;
                while (true)
                {
                    byte current = api.SkipWhiteSpaces();
                    if (current == (byte)']')
                    {
                        if (afterComma) deserializer.OnTrailingComma();
                        break;
                    }
                    elements.Add(readElement(default));
                    current = api.SkipWhiteSpaces();
                    if (current == (byte)',') { api.TryNextByte(); afterComma = true; }
                    else if (current == (byte)']') break;
                    else ThrowMissingComma(current, (byte)']');
                }
                api.TryNextByte();
                return constructor(elements);
            };
        }

        /// <summary>Converts a string into a UTF-8 <see cref="ByteSegment"/> as is (without JSON escaping).</summary>
        /// <param name="value">The string to convert.</param>
        /// <remarks>To prepare field names (e.g. for <see cref="ExtensionApi.TryReadObjectValue{T}(out T, ByteSegment)"/>), use <see cref="ConvertFieldNameToByteSegment(string)"/> instead.</remarks>
        public ByteSegment ConvertStringToByteSegment(string value) => new ByteSegment(value, true);

        /// <summary>
        /// Converts a field name into the UTF-8 <see cref="ByteSegment"/> form used by the deserializer, e.g. to prepare
        /// field names once instead of per value. Names are compared in their raw JSON form, so quotes, backslashes,
        /// control characters and lone surrogates are escaped the same way as by the built-in readers (all other names stay unchanged).
        /// </summary>
        /// <param name="fieldName">The unescaped field name.</param>
        /// <remarks>Pass the result as <c>fieldName</c> to <see cref="ExtensionApi.TryReadObjectValue{T}(out T, ByteSegment)"/> or <see cref="ExtensionApi.TryReadArrayValue{T}(out T, ByteSegment)"/>, so that reference paths (<c>$ref</c>) to the read value can be resolved.</remarks>
        public ByteSegment ConvertFieldNameToByteSegment(string fieldName) => new ByteSegment(JsonNameEscaping.EscapedUtf8(fieldName), true);

        /// <summary>Gets the constructor effective in the current reader-preparation context.</summary>
        public Func<T> GetConstructor<T>() => deserializer.GetConstructor<T>(null, currentTypeSettings);

        internal void PrepareReader<T>(ICustomTypeReader<T> reader, BaseTypeSettings typeSettings)
        {
            var previousTypeSettings = currentTypeSettings;
            currentTypeSettings = typeSettings;
            try
            {
                reader.PrepareReader(this);
            }
            finally
            {
                currentTypeSettings = previousTypeSettings;
            }
        }

    }

    /// <summary>
    /// API passed to custom type readers while reading a value. Offers primitive reads, untyped reads,
    /// raw access to the JSON and low-level byte navigation at the current read position.
    /// </summary>
    /// <remarks>
    /// Only valid during the current read operation. <c>TryRead...</c> methods skip leading whitespace and return false
    /// if the next value has a different shape. Do not swallow <see cref="BufferExceededException"/> in custom readers.
    /// </remarks>
    public sealed class ExtensionApi
    {
        readonly JsonDeserializer deserializer;
        /// <summary>Creates an extension API bound to <paramref name="deserializer"/>. Normally provided by the deserializer.</summary>
        /// <param name="deserializer">The deserializer whose current data source is read.</param>
        public ExtensionApi(JsonDeserializer deserializer)
        {
            this.deserializer = deserializer;
        }

        /// <summary>Creates a handle that remembers the current read position, allowing to roll back after a failed read attempt.</summary>
        /// <param name="initUndo">True if disposing the handle restores the position unless <see cref="UndoReadHandle.SetUndoReading(bool)"/> disables it.</param>
        public UndoReadHandle CreateUndoReadHandle(bool initUndo = true)
        {
            return deserializer.CreateUndoReadHandle(initUndo);
        }

        /// <summary>Returns the byte at the current read position without advancing.</summary>
        public byte GetCurrentByte() => deserializer.buffer.CurrentByte;
        /// <summary>Advances the read position by one byte, reading further stream data if needed.</summary>
        /// <returns>False if the end of the data is reached.</returns>
        public bool TryNextByte() => deserializer.buffer.TryNextByte();

        /// <summary>Skips the next JSON value of any shape (including leading whitespace).</summary>
        /// <exception cref="Exception">Thrown if the data is not valid JSON.</exception>
        public void SkipNextValue() => deserializer.SkipValue();        

        /// <summary>Reads the next JSON value unparsed as UTF-8 bytes.</summary>
        /// <param name="utf8Bytes">The raw JSON of the value; refers to the internal buffer, copy it if it must be kept beyond the current read.</param>
        /// <exception cref="Exception">Thrown if the data is not valid JSON.</exception>
        public void ReadRawJsonValue(out ByteSegment utf8Bytes)
        {
            deserializer.SkipWhiteSpaces();
            var rec = deserializer.buffer.StartRecording();            
            deserializer.SkipValue(true);
            // Only the EOF state proves that the current byte belongs to the value (see ReadJsonFragmentValue).
            utf8Bytes = rec.GetRecordedBytes(deserializer.buffer.BufferReadTillEnd);
        }

        /// <summary>Tries to read the next JSON value unparsed as UTF-8 bytes.</summary>
        /// <param name="utf8Bytes">The raw JSON of the value; refers to the internal buffer, copy it if it must be kept beyond the current read.</param>
        /// <returns>False if the value is not valid JSON; the read position is then restored (leading whitespace stays skipped).</returns>
        public bool TryReadRawJsonValue(out ByteSegment utf8Bytes)
        {
            deserializer.SkipWhiteSpaces();
            using (var undoHandle = deserializer.CreateUndoReadHandle(true)) 
            {
                int depth = deserializer.currentDepth;
                try
                {
                    deserializer.SkipValue(true);
                    utf8Bytes = undoHandle.GetReadBytes();
                    undoHandle.SetUndoReading(false);
                    return true;
                }
                catch (BufferExceededException)
                {
                    // The value must be read again from the start after the buffer was extended.
                    throw;
                }
                catch
                {
                    deserializer.currentDepth = depth;
                    utf8Bytes = default;
                    undoHandle.SetUndoReading(true);
                    return false;
                }
            }            
        }

        /// <summary>Reads the next JSON value unparsed as a string.</summary>
        /// <param name="jsonValue">The raw JSON text of the value.</param>
        /// <exception cref="Exception">Thrown if the data is not valid JSON.</exception>
        public void ReadRawJsonValue(out string jsonValue)
        {
            ReadRawJsonValue(out ByteSegment utf8Bytes);
            jsonValue = DecodeUtf8Bytes(utf8Bytes);
        }

        /// <summary>Tries to read the next JSON value unparsed as a string.</summary>
        /// <param name="jsonValue">The raw JSON text of the value, or null on failure.</param>
        /// <returns>False if the value is not valid JSON; the read position is then restored.</returns>
        public bool TryReadRawJsonValue(out string jsonValue)
        {
            jsonValue = null;
            if (!TryReadRawJsonValue(out ByteSegment utf8Bytes)) return false;
            jsonValue = DecodeUtf8Bytes(utf8Bytes);
            return true;
        }
        /// <summary>Skips whitespace and returns the first non-whitespace byte, which becomes the current byte.</summary>
        public byte SkipWhiteSpaces() => deserializer.SkipWhiteSpaces();

        /// <summary>Tries to read a JSON <c>null</c>.</summary>
        /// <returns>True if <c>null</c> was read; otherwise false and the position stays at the value start.</returns>
        public bool TryReadNullValue() => deserializer.TryReadNullValue();        
        /// <summary>Tries to read a JSON string or <c>null</c>.</summary>
        /// <param name="value">The decoded string, or null for JSON <c>null</c>.</param>
        /// <returns>False if the next value is neither a string nor <c>null</c>.</returns>
        public bool TryReadStringValueOrNull(out string value) => deserializer.TryReadStringValueOrNull(out value);
        /// <summary>Tries to read a JSON boolean (<c>true</c>/<c>false</c>).</summary>
        /// <param name="value">The read value.</param>
        /// <returns>False if the next value is not a boolean.</returns>
        public bool TryReadBoolValue(out bool value) => deserializer.TryReadBoolValue(out value);
        /// <summary>Tries to read an integer number (an exponent is allowed, a fraction is not).</summary>
        /// <param name="value">The read value.</param>
        /// <returns>False if the next value is not an integer number.</returns>
        /// <remarks>In non-strict mode, numbers enclosed in quotes are accepted, too (an empty string yields 0).</remarks>
        public bool TryReadSignedIntegerValue(out long value) => deserializer.TryReadSignedIntegerValue(out value);
        /// <summary>Tries to read a non-negative integer number (an exponent is allowed, a fraction or sign is not).</summary>
        /// <param name="value">The read value.</param>
        /// <returns>False if the next value is not a non-negative integer number.</returns>
        /// <remarks>In non-strict mode, numbers enclosed in quotes are accepted, too (an empty string yields 0).</remarks>
        public bool TryReadUnsignedIntegerValue(out ulong value) => deserializer.TryReadUnsignedIntegerValue(out value);
        /// <summary>Tries to read a number as <see cref="double"/>. The strings <c>"NaN"</c>, <c>"Infinity"</c> and <c>"-Infinity"</c> are accepted, too.</summary>
        /// <param name="value">The read value.</param>
        /// <returns>False if the next value is not a number.</returns>
        public bool TryReadFloatingPointValue(out double value) => deserializer.TryReadFloatingPointValue(out value);
        /// <summary>Tries to read the next value as <typeparamref name="T"/> using the configured reader of that type.</summary>
        /// <param name="obj">The read value, or default on failure.</param>
        /// <param name="fieldName">Name of the field holding the value, used for reference path tracking; pass <c>default</c> if not applicable.</param>
        /// <returns>False if reading failed (any exception is caught); the read position is then restored.</returns>
        public bool TryReadObjectValue<T>(out T obj, ByteSegment fieldName) => deserializer.TryReadObjectValue(out obj, fieldName);
        /// <summary>Tries to read the next JSON object untyped as a dictionary.</summary>
        /// <param name="obj">The read object, or null on failure.</param>
        /// <param name="fieldName">Name of the field holding the value, used for reference path tracking; pass <c>default</c> if not applicable.</param>
        /// <returns>False if reading failed (any exception is caught); the read position is then restored.</returns>
        public bool TryReadObjectValue(out Dictionary<string, object> obj, ByteSegment fieldName) => deserializer.TryReadObjectValue(out obj, fieldName);
        /// <summary>Tries to read the next JSON array as collection type <typeparamref name="T"/> using the configured reader of that type.</summary>
        /// <param name="array">The read collection, or default on failure.</param>
        /// <param name="fieldName">Name of the field holding the value, used for reference path tracking; pass <c>default</c> if not applicable.</param>
        /// <returns>False if reading failed (any exception is caught); the read position is then restored.</returns>
        public bool TryReadArrayValue<T>(out T array, ByteSegment fieldName) where T : IEnumerable => deserializer.TryReadArrayValue(out array, fieldName);
        /// <summary>Tries to read the next JSON array untyped as <c>object[]</c>.</summary>
        /// <param name="array">The read array, or null on failure.</param>
        /// <param name="fieldName">Name of the field holding the value, used for reference path tracking; pass <c>default</c> if not applicable.</param>
        /// <returns>False if reading failed (any exception is caught); the read position is then restored.</returns>
        public bool TryReadArrayValue(out object[] array, ByteSegment fieldName) => deserializer.TryReadArrayValue(out array, fieldName);

        /// <summary>Decodes UTF-8 bytes (e.g. from <see cref="ReadRawJsonValue(out ByteSegment)"/>) into a string.</summary>
        /// <param name="bytes">The UTF-8 bytes to decode.</param>
        public string DecodeUtf8Bytes(ByteSegment bytes)
        {
            string str = Utf8Converter.DecodeUtf8ToString(bytes, deserializer.stringBuilder);            
            deserializer.stringBuilder.Clear();
            return str;
        }
        
    }
}

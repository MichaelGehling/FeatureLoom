using System;
using System.IO;
using System.Threading;
using FeatureLoom.Collections;

namespace FeatureLoom.Serialization;

/// <summary>
/// Stores only the explicitly declared members of <typeparamref name="T"/> in a compact binary form and restores them into a new object.
/// Optimized for small output, then for speed.
/// </summary>
/// <remarks>
/// <para>Lossy by design: members that aren't declared keep the value the factory gives them.</para>
/// <para>
/// Compact member types: <see cref="bool"/>, all integer types, <see cref="char"/>, enums, <see cref="float"/>, <see cref="double"/>,
/// <see cref="decimal"/>, <see cref="DateTime"/> (ticks and kind, no time zone conversion), <see cref="DateTimeOffset"/>,
/// <see cref="TimeSpan"/>, DateOnly, TimeOnly, <see cref="Guid"/>, <see cref="string"/>, byte[] and the nullable forms of the value types.
/// Members of any other type are stored as JSON.
/// </para>
/// <para>
/// Members with the default value of their type (0, false, null, ...) need one bit, the others one bit plus their value.
/// Numbers take fewer bytes the smaller they are; floating-point numbers with few decimal places are stored as decimal numbers, always without loss.
/// </para>
/// <para>
/// Changing the declaration while old data exists: append new members with the next number (old data leaves them at the value of the factory,
/// older declarations ignore them), replace removed members by <see cref="Removed{V}"/> and never reuse a number.
/// The type of a member may only be widened: sbyte, short, int, long, or ushort, uint, ulong, or float, double.
/// Other changes aren't detected reliably. Renaming a member has no effect on the data.
/// </para>
/// <para>
/// Declare all members before the first use; afterwards the instance is thread-safe. Exceptions of getters, setters and the factory are passed on.
/// </para>
/// <example>
/// <code>
/// var serializer = new SelectiveSerializer&lt;Sample&gt;(() => new Sample())
///     .Member(1, s => s.SensorId, (s, v) => s.SensorId = v)
///     .Member(2, s => s.Value, (s, v) => s.Value = v);
/// </code>
/// </example>
/// </remarks>
public sealed class SelectiveSerializer<T>
{
    /// <summary>Highest number of members of a declaration, including removed ones.</summary>
    public const int MaxMemberCount = 62;

    /// <summary>Sets a member; required if <typeparamref name="T"/> is a struct.</summary>
    public delegate void RefSetter<V>(ref T item, V value);

    private readonly Func<T> factory;
    private readonly JsonFallback json;
    private MemberHandler[] members = Array.Empty<MemberHandler>();

    /// <summary>Creates a serializer without members.</summary>
    /// <param name="factory">Creates the object the members are restored into. Optional for structs (default value).</param>
    /// <param name="jsonSerializerSettings">Settings for members stored as JSON. Must not be modified afterwards.</param>
    /// <param name="jsonDeserializerSettings">Settings for members stored as JSON. Must not be modified afterwards.</param>
    public SelectiveSerializer(Func<T> factory = null, JsonSerializer.Settings jsonSerializerSettings = null, JsonDeserializer.Settings jsonDeserializerSettings = null)
    {
        if (factory == null && !typeof(T).IsValueType) throw new ArgumentNullException(nameof(factory), "A factory is required for reference types.");
        this.factory = factory;
        json = new JsonFallback(jsonSerializerSettings, jsonDeserializerSettings);
    }

    /// <summary>Declares a member of a class.</summary>
    /// <param name="number">Number of the member: 1 for the first one, then without gaps.</param>
    /// <param name="getter">Reads the value to store.</param>
    /// <param name="setter">Sets the restored value.</param>
    public SelectiveSerializer<T> Member<V>(int number, Func<T, V> getter, Action<T, V> setter)
    {
        if (setter == null) throw new ArgumentNullException(nameof(setter));
        // The setter would only change a copy.
        if (typeof(T).IsValueType) throw new ArgumentException($"{typeof(T).Name} is a struct: use a setter with a ref parameter.", nameof(setter));
        return Member(number, getter, (ref T item, V value) => setter(item, value));
    }

    /// <summary>Declares a member of a struct or class.</summary>
    /// <param name="number">Number of the member: 1 for the first one, then without gaps.</param>
    /// <param name="getter">Reads the value to store.</param>
    /// <param name="setter">Sets the restored value.</param>
    public SelectiveSerializer<T> Member<V>(int number, Func<T, V> getter, RefSetter<V> setter)
    {
        if (getter == null) throw new ArgumentNullException(nameof(getter));
        if (setter == null) throw new ArgumentNullException(nameof(setter));
        return Add(number, new MemberHandler<V>(GetCodec<V>(), getter, setter));
    }

    /// <summary>Keeps the number of a member that isn't stored anymore, so existing data stays readable.</summary>
    /// <typeparam name="V">Type the member had.</typeparam>
    /// <param name="number">Number the member had.</param>
    public SelectiveSerializer<T> Removed<V>(int number) => Add(number, new MemberHandler<V>(GetCodec<V>(), null, null));

    private CompactValueCodec<V> GetCodec<V>() => CompactValueCodecs.TryGet<V>(out var codec) ? codec : new JsonValueCodec<V>(json);

    private SelectiveSerializer<T> Add(int number, MemberHandler member)
    {
        int expected = members.Length + 1;
        // Reordered or inserted declarations would silently assign stored values to the wrong members.
        if (number != expected) throw new ArgumentException($"Member number {number} is out of order, expected {expected}.", nameof(number));
        if (number > MaxMemberCount) throw new ArgumentException($"More than {MaxMemberCount} members aren't supported.", nameof(number));
        var extended = new MemberHandler[number];
        members.CopyTo(extended, 0);
        extended[number - 1] = member;
        members = extended;
        return this;
    }

    /// <summary>Writes the declared members of <paramref name="item"/> to <paramref name="target"/>.</summary>
    public void Serialize(Stream target, T item)
    {
        var writer = CompactBinaryWriter.Rent();
        try
        {
            Write(writer, item);
            target.Write(writer.Buffer, 0, writer.Count);
        }
        finally
        {
            writer.Return();
        }
    }

    /// <summary>Returns the declared members of <paramref name="item"/> as bytes.</summary>
    public byte[] Serialize(T item)
    {
        var writer = CompactBinaryWriter.Rent();
        try
        {
            Write(writer, item);
            var result = new byte[writer.Count];
            Buffer.BlockCopy(writer.Buffer, 0, result, 0, result.Length);
            return result;
        }
        finally
        {
            writer.Return();
        }
    }

    // Layout: variable-length header (one bit per member: value follows; topmost bit set: marks the number of members), then the values.
    private void Write(CompactBinaryWriter writer, T item)
    {
        if (item == null)
        {
            writer.WriteByte(0);
            return;
        }

        var members = this.members;
        if (members.Length == 0) throw new InvalidOperationException("No members declared.");
        // The marker bit makes the header length independent of the values, so it can be filled in afterwards.
        writer.Skip(members.Length / 7 + 1);
        ulong header = 1UL << members.Length;
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].TryWrite(writer, item)) header |= 1UL << i;
        }
        writer.WriteVarUIntAt(0, header);
    }

    /// <summary>Restores an object from <paramref name="data"/>, which must contain exactly one serialized object.</summary>
    /// <returns>False if the data is invalid or doesn't match the declared members.</returns>
    public bool TryDeserialize(ByteSegment data, out T item)
    {
        item = default;
        if (!data.IsValid) return false;
        var reader = new CompactBinaryReader(data.AsArraySegment);
        if (!reader.TryReadVarUInt(out ulong header)) return false;
        if (header == 0) return !typeof(T).IsValueType && reader.IsAtEnd;

        var members = this.members;
        T result = factory == null ? default : factory();
        int i = 0;
        for (; i < members.Length && header > 1; i++, header >>= 1)
        {
            if ((header & 1) == 0) members[i].SetDefault(ref result);
            else if (!members[i].TryRead(ref reader, ref result)) return false;
        }
        // Remaining data is only valid if it was written with a newer declaration that has more members.
        if (header == 1 && !reader.IsAtEnd) return false;
        item = result;
        return true;
    }

    private abstract class MemberHandler
    {
        /// <summary>Writes the value unless it is the default value of its type.</summary>
        public abstract bool TryWrite(CompactBinaryWriter writer, T item);
        public abstract bool TryRead(ref CompactBinaryReader reader, ref T item);
        public abstract void SetDefault(ref T item);
    }

    /// <summary>Member without getter and setter: removed, existing values are skipped.</summary>
    private sealed class MemberHandler<V> : MemberHandler
    {
        private readonly CompactValueCodec<V> codec;
        private readonly Func<T, V> getter;
        private readonly RefSetter<V> setter;

        public MemberHandler(CompactValueCodec<V> codec, Func<T, V> getter, RefSetter<V> setter)
        {
            this.codec = codec;
            this.getter = getter;
            this.setter = setter;
        }

        public override bool TryWrite(CompactBinaryWriter writer, T item)
        {
            if (getter == null) return false;
            V value = getter(item);
            if (codec.IsDefault(value)) return false;
            codec.Write(writer, value);
            return true;
        }

        public override bool TryRead(ref CompactBinaryReader reader, ref T item)
        {
            if (!codec.TryRead(ref reader, out V value)) return false;
            setter?.Invoke(ref item, value);
            return true;
        }

        // The factory may have set another value.
        public override void SetDefault(ref T item) => setter?.Invoke(ref item, default);
    }

    /// <summary>JSON serializer and deserializer, created on first use because both hold sizeable buffers.</summary>
    private sealed class JsonFallback
    {
        private readonly JsonSerializer.Settings serializerSettings;
        private readonly JsonDeserializer.Settings deserializerSettings;
        private JsonSerializer serializer;
        private JsonDeserializer deserializer;

        public JsonFallback(JsonSerializer.Settings serializerSettings, JsonDeserializer.Settings deserializerSettings)
        {
            this.serializerSettings = serializerSettings;
            this.deserializerSettings = deserializerSettings;
        }

        public JsonSerializer Serializer => Volatile.Read(ref serializer) ?? Publish(ref serializer, new JsonSerializer(serializerSettings));
        public JsonDeserializer Deserializer => Volatile.Read(ref deserializer) ?? Publish(ref deserializer, new JsonDeserializer(deserializerSettings));

        private static I Publish<I>(ref I target, I instance) where I : class => Interlocked.CompareExchange(ref target, instance, null) ?? instance;
    }

    /// <summary>Stores values without a compact form as length-prefixed JSON.</summary>
    private sealed class JsonValueCodec<V> : CompactValueCodec<V>
    {
        private readonly JsonFallback json;

        public JsonValueCodec(JsonFallback json) => this.json = json;

        public override bool IsDefault(V value) => value == null;

        public override void Write(CompactBinaryWriter writer, V value)
        {
            var stream = writer.GetEmptyStream();
            json.Serializer.Serialize(stream, value);
            writer.WriteBytes(stream.GetBuffer(), (int)stream.Length);
        }

        public override bool TryRead(ref CompactBinaryReader reader, out V value)
        {
            value = default;
            return reader.TryReadBytes(out var bytes) && json.Deserializer.TryDeserialize(new ByteSegment(bytes), out value);
        }
    }
}

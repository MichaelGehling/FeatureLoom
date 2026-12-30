using FeatureLoom.Helpers;
using FeatureLoom.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Serialization
{
    public class JsonDeserializerProposedTypeTests
    {
        private static T Deserialize<T>(
            string json,
            JsonDeserializer.Settings.ProposedTypeMode proposedTypeHandling = JsonDeserializer.Settings.ProposedTypeMode.CheckAlways)
        {
            var settings = new JsonDeserializer.Settings
            {
                proposedTypeMode = proposedTypeHandling
            };
            var deserializer = new JsonDeserializer(settings);
            Assert.True(deserializer.TryDeserialize(json, out T value));
            return value;
        }

        private static bool TryDeserialize<T>(
            string json,
            out T value,
            JsonDeserializer.Settings.ProposedTypeMode proposedTypeHandling = JsonDeserializer.Settings.ProposedTypeMode.CheckAlways)
        {
            var settings = new JsonDeserializer.Settings
            {
                proposedTypeMode = proposedTypeHandling,
                rethrowExceptions = false,
                logCatchedExceptions = false
            };
            var deserializer = new JsonDeserializer(settings);
            return deserializer.TryDeserialize(json, out value);
        }

        [Fact]
        public void Deserialize_ProposedType_WithValueField()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(DerivedType));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":{{\"BaseValue\":1,\"DerivedValue\":2}}}}";

            BaseType value = Deserialize<BaseType>(json);

            Assert.IsType<DerivedType>(value);
            Assert.Equal(1, value.BaseValue);
            Assert.Equal(2, ((DerivedType)value).DerivedValue);
        }

        [Fact]
        public void Deserialize_ProposedType_EmbeddedFields()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(DerivedType));
            string json = $"{{\"$type\":\"{typeName}\",\"BaseValue\":1,\"DerivedValue\":2}}";

            BaseType value = Deserialize<BaseType>(json);

            Assert.IsType<DerivedType>(value);
            Assert.Equal(1, value.BaseValue);
            Assert.Equal(2, ((DerivedType)value).DerivedValue);
        }

        [Fact]
        public void Deserialize_ProposedType_Primitive_WithValueField()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(byte));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":1}}";

            object value = Deserialize<object>(json);

            Assert.IsType<byte>(value);
            Assert.Equal(1, (byte)value);
        }

        [Fact]
        public void Deserialize_ProposedType_GenericList_WithValueField()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(Queue<string>));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":[\"a\",\"b\"]}}";

            object value = Deserialize<object>(json);

            var queue = Assert.IsType<Queue<string>>(value);
            Assert.Equal(new[] { "a", "b" }, queue.ToArray());
        }

        private static string GetNewtonsoftCompatibleTypeName(Type type)
        {
            string typeName = type.AssemblyQualifiedName;
            Assert.False(string.IsNullOrWhiteSpace(typeName));
            return typeName;
        }

        [Fact]
        public void Deserialize_ProposedType_WithValueField_NewtonsoftCompatibleTypeName()
        {
            string typeName = GetNewtonsoftCompatibleTypeName(typeof(DerivedType));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":{{\"BaseValue\":1,\"DerivedValue\":2}}}}";

            BaseType value = Deserialize<BaseType>(json);

            Assert.IsType<DerivedType>(value);
            Assert.Equal(1, value.BaseValue);
            Assert.Equal(2, ((DerivedType)value).DerivedValue);
        }

        [Fact]
        public void Deserialize_ProposedType_GenericList_WithValuesField_NewtonsoftCompatible()
        {
            string typeName = GetNewtonsoftCompatibleTypeName(typeof(List<int>));
            string json = $"{{\"$type\":\"{typeName}\",\"$values\":[1,2,3]}}";

            object value = Deserialize<object>(json);

            var list = Assert.IsType<List<int>>(value);
            Assert.Equal(new[] { 1, 2, 3 }, list);
        }

        [Fact]
        public void Deserialize_ProposedType_WithValuesField_AndAdditionalFields_SkipsRemainder()
        {
            string typeName = GetNewtonsoftCompatibleTypeName(typeof(List<int>));
            string json = $"{{\"$type\":\"{typeName}\",\"$values\":[7,8],\"meta\":{{\"x\":1}}}}";

            object value = Deserialize<object>(json);

            var list = Assert.IsType<List<int>>(value);
            Assert.Equal(new[] { 7, 8 }, list);
        }

        [Fact]
        public void Deserialize_ProposedType_GenericDictionary_WithValueField()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(Dictionary<string, int>));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":{{\"a\":1,\"b\":2}}}}";

            object value = Deserialize<object>(json);

            var dict = Assert.IsType<Dictionary<string, int>>(value);
            Assert.Equal(1, dict["a"]);
            Assert.Equal(2, dict["b"]);
        }

        [Fact]
        public void Deserialize_ProposedType_GenericSet_WithValueField()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(HashSet<int>));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":[1,2,2]}}";

            object value = Deserialize<object>(json);

            var set = Assert.IsType<HashSet<int>>(value);
            Assert.True(set.SetEquals(new[] { 1, 2 }));
        }

        [Fact]
        public void Deserialize_ProposedType_UnknownType_ValueHandledAsUnknownType()
        {
            const string json = "{\"$type\":\"Unknown.Namespace.UnknownType\",\"$value\":1}";

            object value = Deserialize<object>(json);

            var intValue = Assert.IsType<int>(value);
            Assert.Equal(1, intValue);
        }

        [Fact]
        public void Deserialize_ProposedType_IncompatibleType_ReturnsFalse()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(byte));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":1}}";

            Assert.False(TryDeserialize(json, out BaseType value));
            Assert.Null(value);
        }

        [Fact]
        public void Deserialize_ProposedType_MalformedPayload_ReturnsFalse()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(DerivedType));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":[";

            Assert.False(TryDeserialize(json, out BaseType value));
            Assert.Null(value);
        }

        [Fact]
        public void Deserialize_ProposedTypeHandling_Ignore_UsesExpectedTypeOnly()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(DerivedType));
            string json = $"{{\"$type\":\"{typeName}\",\"BaseValue\":9,\"DerivedValue\":2}}";

            BaseType value = Deserialize<BaseType>(json, JsonDeserializer.Settings.ProposedTypeMode.Ignore);

            Assert.IsType<BaseType>(value);
            Assert.Equal(9, value.BaseValue);
        }

        [Fact]
        public void Deserialize_ProposedTypeHandling_CheckWherePossible_WrappedPrimitiveForInt_ReturnsFalse()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(byte));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":1}}";

            Assert.False(TryDeserialize(json, out int value, JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable));
            Assert.Equal(default, value);
        }

        [Fact]
        public void Deserialize_ProposedTypeHandling_CheckAlways_WrappedPrimitiveForInt_UsesValueField()
        {
            string typeName = TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(byte));
            string json = $"{{\"$type\":\"{typeName}\",\"$value\":1}}";

            Assert.True(TryDeserialize(json, out int value, JsonDeserializer.Settings.ProposedTypeMode.CheckAlways));
            Assert.Equal(1, value);
        }

        [Fact]
        public void ProposedType_ReusedDeserializer_SameLengthNameAtSamePosition_IsNotConfusedWithPreviousName()
        {
            // The last proposed type name per reader must not be a view into the read buffer:
            // a later document overwrites the buffer, and a name of the same length at the same
            // position would then wrongly match the previous type.
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { rethrowExceptions = true, logCatchedExceptions = false });
            string Json(string typeName) => $"{{\"$type\":\"{typeName}\",\"$value\":5}}";

            foreach (var (typeName, expectedType) in new[]
            {
                ("System.Int32", typeof(int)),
                ("System.Int64", typeof(long)),
                ("System.Int32", typeof(int)),   // resolved from the proposed-type cache
                ("System.Int16", typeof(short)),
                ("System.Int64", typeof(long)),
                ("System.Int16", typeof(short)),
            })
            {
                Assert.True(deserializer.TryDeserialize(Json(typeName), out object value));
                Assert.IsType(expectedType, value);
            }
        }

        [Fact]
        public void ProposedType_ReusedDeserializer_SameLengthClassNames_AreResolvedIndividually()
        {
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { rethrowExceptions = true, logCatchedExceptions = false });
            string Json<T>() => $"{{\"$type\":\"{TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(T))}\"}}";

            Assert.True(deserializer.TryDeserialize(Json<DerivedA>(), out BaseType a1));
            Assert.True(deserializer.TryDeserialize(Json<DerivedB>(), out BaseType b1));
            Assert.True(deserializer.TryDeserialize(Json<DerivedA>(), out BaseType a2));
            Assert.True(deserializer.TryDeserialize(Json<DerivedB>(), out BaseType b2));

            Assert.IsType<DerivedA>(a1);
            Assert.IsType<DerivedB>(b1);
            Assert.IsType<DerivedA>(a2);
            Assert.IsType<DerivedB>(b2);
        }

        [Fact]
        public void ProposedType_ReusedDeserializer_SameLengthCustomTypeNames_AreResolvedIndividually()
        {
            var settings = new JsonDeserializer.Settings { rethrowExceptions = true, logCatchedExceptions = false };
            settings.AddCustomTypeName("typeA", typeof(DerivedA));
            settings.AddCustomTypeName("typeB", typeof(DerivedB));
            var deserializer = new JsonDeserializer(settings);

            Assert.True(deserializer.TryDeserialize("{\"$type\":\"typeA\"}", out BaseType a));
            Assert.True(deserializer.TryDeserialize("{\"$type\":\"typeB\"}", out BaseType b));

            Assert.IsType<DerivedA>(a);
            Assert.IsType<DerivedB>(b);
        }

        // The proposed-type cache is keyed by the type name only, so the first read must not decide for
        // later reads with other expected types (E164).
        static string CacheJson() => "{\"$type\":\"" + TypeNameHelper.Shared.GetSimplifiedTypeName(typeof(CacheDerived)) + "\",\"A\":1,\"B\":2}";
        static JsonDeserializer.Settings CacheSettings() => new() { logCatchedExceptions = false };

        [Fact]
        public void ProposedTypeCache_FirstReadAsSameType_KeepsTypeForLaterBaseTypeReads()
        {
            var deserializer = new JsonDeserializer(CacheSettings());
            Assert.True(deserializer.TryDeserialize(CacheJson(), out CacheDerived first));
            Assert.Equal(2, first.B);

            Assert.True(deserializer.TryDeserialize(CacheJson(), out CacheBase second));
            Assert.Equal(2, Assert.IsType<CacheDerived>(second).B);
            Assert.True(deserializer.TryDeserialize(CacheJson(), out ICacheMarker third));
            Assert.IsType<CacheDerived>(third);
        }

        [Fact]
        public void ProposedTypeCache_FirstReadAsUnrelatedType_KeepsTypeForLaterBaseTypeReads()
        {
            var deserializer = new JsonDeserializer(CacheSettings());
            Assert.True(deserializer.TryDeserialize(CacheJson(), out CacheUnrelated unrelated));
            Assert.Equal(1, unrelated.A);

            Assert.True(deserializer.TryDeserialize(CacheJson(), out CacheBase second));
            Assert.IsType<CacheDerived>(second);
            Assert.True(deserializer.TryDeserialize("[" + CacheJson() + "]", out CacheBase[] items));
            Assert.IsType<CacheDerived>(Assert.Single(items));
        }

        [Fact]
        public void ProposedTypeCache_NotWhitelisted_InterfaceExpected_FailsOnEveryRead()
        {
            var settings = CacheSettings();
            settings.typeWhitelistMode = JsonDeserializer.Settings.TypeWhitelistMode.ForProposedTypesOnly;
            var deserializer = new JsonDeserializer(settings);

            Assert.True(deserializer.TryDeserialize(CacheJson(), out CacheBase concrete));
            Assert.IsType<CacheBase>(concrete);
            Assert.False(deserializer.TryDeserialize(CacheJson(), out ICacheMarker _));
            Assert.False(deserializer.TryDeserialize(CacheJson(), out ICacheMarker _));
            Assert.True(deserializer.TryDeserialize(CacheJson(), out CacheBase againConcrete));
            Assert.IsType<CacheBase>(againConcrete);

            Assert.False(new JsonDeserializer(settings).TryDeserialize(CacheJson(), out ICacheMarker _));
        }

        public interface ICacheMarker { }
        public class CacheBase : ICacheMarker { public int A; }
        public class CacheDerived : CacheBase { public int B; }
        public class CacheUnrelated { public int A; }

        private class BaseType
        {
            public int BaseValue = 1;
        }

        private class DerivedA : BaseType { }
        private class DerivedB : BaseType { }

        private class DerivedType : BaseType
        {
            public int DerivedValue = 2;
        }
    }
}
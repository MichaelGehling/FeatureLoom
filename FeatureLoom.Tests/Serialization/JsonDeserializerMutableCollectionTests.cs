using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Xunit;

#pragma warning disable CS0649 // Fields are only assigned by the deserializer.

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Collection and dictionary targets that cannot use the default construction (no IEnumerable or public
    /// parameterless constructor) or cannot be instantiated (abstract types, interfaces), with and without
    /// reference resolution.
    /// </summary>
    public class JsonDeserializerMutableCollectionTests
    {
        public class DerivedIntList : List<int> { }
        public class DerivedItemList : List<Item> { }
        public abstract class AbstractIntList : List<int> { }
        public class ConcreteIntList : AbstractIntList { }
        public abstract class AbstractArrayList : ArrayList { }
        public class ConcreteArrayList : AbstractArrayList { }

        public class EnumerableCtorOnlyList : List<int>
        {
            public EnumerableCtorOnlyList(IEnumerable<int> items) : base(items) { }
        }

        public class ReadOnlyIntCollection : ICollection<int>
        {
            readonly List<int> items = new List<int>();
            public int Count => items.Count;
            public bool IsReadOnly => true;
            public void Add(int item) => items.Add(item);
            public void Clear() => items.Clear();
            public bool Contains(int item) => items.Contains(item);
            public void CopyTo(int[] array, int arrayIndex) => items.CopyTo(array, arrayIndex);
            public IEnumerator<int> GetEnumerator() => items.GetEnumerator();
            public bool Remove(int item) => items.Remove(item);
            IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();
        }

        public class Item
        {
            public int Id;
        }

        public class DerivedHolder
        {
            public DerivedIntList Ints;
            public DerivedItemList Items;
            public Collection<string> Strings;
        }

        public class AbstractHolder
        {
            public AbstractIntList L;
            public AbstractArrayList A;
            public ICollection<int> C;
            public IList<int> IL;
            public IList NL;
            public EnumerableCtorOnlyList E;
        }

        static JsonDeserializer CreateDeserializer(bool refs) => new JsonDeserializer(new JsonDeserializer.Settings
        {
            referenceResolutionMode = refs
                ? JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault
                : JsonDeserializer.Settings.ReferenceResolutionMode.DisabledByDefault,
        });

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_GenericCollectionWithoutEnumerableConstructor_AddsElements(bool refs)
        {
            string json = "{\"Ints\":[1,2,3],\"Items\":[{\"Id\":1},{\"Id\":2}],\"Strings\":[\"a\",\"b\"]}";

            Assert.True(CreateDeserializer(refs).TryDeserialize(json, out DerivedHolder result));

            Assert.Equal(new[] { 1, 2, 3 }, result.Ints);
            Assert.Equal(new[] { 1, 2 }, result.Items.Select(i => i.Id));
            Assert.Equal(new[] { "a", "b" }, result.Strings);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_GenericCollectionWithoutEnumerableConstructor_RootAndEmpty(bool refs)
        {
            var deserializer = CreateDeserializer(refs);

            Assert.True(deserializer.TryDeserialize("[4,5]", out DerivedIntList list));
            Assert.Equal(new[] { 4, 5 }, list);
            Assert.True(deserializer.TryDeserialize("[]", out list));
            Assert.Empty(list);
            Assert.True(deserializer.TryDeserialize("null", out list));
            Assert.Null(list);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_AbstractAndInterfaceCollections_WithTypeInfo_UseConcreteType(bool refs)
        {
            var holder = new AbstractHolder
            {
                L = new ConcreteIntList { 1, 2 },
                A = new ConcreteArrayList { 3 },
                C = new List<int> { 4 },
                IL = new List<int> { 5 },
                NL = new ArrayList { 6 },
                E = new EnumerableCtorOnlyList(new[] { 7, 8 }),
            };
            string json = new JsonSerializer().Serialize(holder);

            Assert.True(CreateDeserializer(refs).TryDeserialize(json, out AbstractHolder result));

            Assert.IsType<ConcreteIntList>(result.L);
            Assert.Equal(new[] { 1, 2 }, result.L);
            Assert.IsType<ConcreteArrayList>(result.A);
            Assert.Equal(new object[] { 3 }, result.A.Cast<object>());
            Assert.Equal(new[] { 4 }, result.C);
            Assert.Equal(new[] { 5 }, result.IL);
            Assert.Equal(new object[] { 6 }, result.NL.Cast<object>());
            Assert.Equal(new[] { 7, 8 }, result.E);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_AbstractCollectionWithoutTypeInfo_Fails(bool refs)
        {
            Assert.False(CreateDeserializer(refs).TryDeserialize("{\"L\":[1,2]}", out AbstractHolder _));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_ReadOnlyCollectionWithoutEnumerableConstructor_Fails(bool refs)
        {
            // Read-only collections cannot be filled element by element, so no constructor is available.
            Assert.False(CreateDeserializer(refs).TryDeserialize("[1,2]", out ReadOnlyIntCollection _));
        }

        public class SelfRefList : List<object> { }

        [Fact]
        public void Deserialize_DerivedListWithReferenceResolution_ResolvesSelfReference()
        {
            string json = "[1,{\"$ref\":\"$\"}]";

            Assert.True(CreateDeserializer(true).TryDeserialize(json, out SelfRefList result));

            Assert.Equal(2, result.Count);
            Assert.Same(result, result[1]);
        }

        public abstract class AbstractDict : Dictionary<string, int> { }
        public class ConcreteDict : AbstractDict { }

        public class PrivateCtorDict : Dictionary<string, int>
        {
            private PrivateCtorDict() { }
            public static PrivateCtorDict Create() => new PrivateCtorDict();
        }

        public class ArgCtorDict : Dictionary<string, int>
        {
            public ArgCtorDict(int capacity) : base(capacity) { }
        }

        public class DictHolder
        {
            public AbstractDict Abstract;
            public PrivateCtorDict Private;
        }

        // Separate holder: member readers are created eagerly, so a member type without a usable constructor
        // fails the whole holder.
        public class ArgDictHolder
        {
            public ArgCtorDict Arg;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_AbstractDictionaryWithTypeInfo_UsesConcreteType(bool refs)
        {
            string json = new JsonSerializer().Serialize(new DictHolder { Abstract = new ConcreteDict { ["a"] = 1 } });

            Assert.True(CreateDeserializer(refs).TryDeserialize(json, out DictHolder result));

            Assert.IsType<ConcreteDict>(result.Abstract);
            Assert.Equal(1, result.Abstract["a"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Deserialize_AbstractDictionaryWithoutTypeInfo_Fails(bool refs)
        {
            Assert.False(CreateDeserializer(refs).TryDeserialize("{\"Abstract\":{\"a\":1}}", out DictHolder _));
        }

        [Fact]
        public void Deserialize_DictionaryWithNonPublicParameterlessConstructor_IsCreated()
        {
            Assert.True(CreateDeserializer(false).TryDeserialize("{\"Private\":{\"a\":1}}", out DictHolder result));

            Assert.Equal(1, result.Private["a"]);
        }

        [Fact]
        public void Deserialize_DictionaryWithoutParameterlessConstructor_UsesConfiguredConstructor()
        {
            Assert.False(CreateDeserializer(false).TryDeserialize("{\"Arg\":{\"a\":1}}", out ArgDictHolder _));

            var settings = new JsonDeserializer.Settings();
            settings.ConfigureType<ArgCtorDict>(t => t.AddConstructor(() => new ArgCtorDict(4)));

            Assert.True(new JsonDeserializer(settings).TryDeserialize("{\"Arg\":{\"a\":1}}", out ArgDictHolder result));
            Assert.Equal(1, result.Arg["a"]);
        }
    }
}

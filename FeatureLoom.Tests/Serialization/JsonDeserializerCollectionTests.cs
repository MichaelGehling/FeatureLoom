using FeatureLoom.Serialization;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FeatureLoom.Serialization
{
    public class JsonDeserializerCollectionTests
    {
        private static T Deserialize<T>(string json)
        {
            var deserializer = new JsonDeserializer();
            Assert.True(deserializer.TryDeserialize(json, out T value));
            return value;
        }

        private static T Deserialize<T>(string json, JsonDeserializer.Settings settings)
        {
            var deserializer = new JsonDeserializer(settings);
            Assert.True(deserializer.TryDeserialize(json, out T value));
            return value;
        }

        [Fact]
        public void Deserialize_IntArray()
        {
            var value = Deserialize<int[]>("[1,-2,3]");
            Assert.Equal(new[] { 1, -2, 3 }, value);
        }

        [Fact]
        public void Deserialize_IntArray2D()
        {
            var value = Deserialize<int[,]>("[[1,2,3],[4,5,6]]");
            Assert.Equal(new int[,] { { 1, 2, 3 }, { 4, 5, 6 } }, value);
        }

        [Fact]
        public void Deserialize_StringArray3D()
        {
            var value = Deserialize<string[,,]>("[[[\"a\",null]],[[\"b\",\"c\"]]]");
            Assert.Equal(new string[2, 1, 2] { { { "a", null } }, { { "b", "c" } } }, value);
        }

        [Fact]
        public void Deserialize_IntArray2D_EmptyAndNull()
        {
            var empty = Deserialize<int[,]>("[]");
            Assert.Equal(0, empty.GetLength(0));
            Assert.Equal(0, empty.GetLength(1));
            var emptyRows = Deserialize<int[,]>("[[],[]]");
            Assert.Equal(2, emptyRows.GetLength(0));
            Assert.Equal(0, emptyRows.GetLength(1));
            Assert.Null(Deserialize<int[,]>("null"));
        }

        [Fact]
        public void Deserialize_IntArray2D_Jagged_Fails()
        {
            var deserializer = new JsonDeserializer();
            Assert.False(deserializer.TryDeserialize("[[1,2],[3]]", out int[,] _));
        }

        [Fact]
        public void Roundtrip_IntArray2D_AsField()
        {
            var original = new MultiDimHolder { grid = new int[,] { { 1, 2 }, { 3, 4 }, { 5, 6 } } };
            string json = new JsonSerializer().Serialize(original);
            var value = Deserialize<MultiDimHolder>(json);
            Assert.Equal(original.grid, value.grid);
        }

        public class MultiDimHolder
        {
            public int[,] grid;
        }

        public class GridCell
        {
            public string name;
            public int value;
        }

        public struct GridPoint
        {
            public int x;
            public int y;
        }

        [Fact]
        public void Deserialize_ClassArray2D_WithNull()
        {
            var value = Deserialize<GridCell[,]>("[[{\"name\":\"a\",\"value\":1},null],[{\"name\":\"b\",\"value\":2},{\"name\":\"c\",\"value\":3}]]");
            Assert.Equal(2, value.GetLength(0));
            Assert.Equal(2, value.GetLength(1));
            Assert.Equal("a", value[0, 0].name);
            Assert.Equal(1, value[0, 0].value);
            Assert.Null(value[0, 1]);
            Assert.Equal("b", value[1, 0].name);
            Assert.Equal(3, value[1, 1].value);
        }

        [Fact]
        public void Roundtrip_StructArray3D()
        {
            var original = new GridPoint[2, 2, 1];
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                    original[i, j, 0] = new GridPoint { x = i, y = j * 10 };
            string json = new JsonSerializer().Serialize(original);
            var value = Deserialize<GridPoint[,,]>(json);
            Assert.Equal(original, value);
        }

        [Fact]
        public void Roundtrip_ClassArray2D_AsObjectField_WithTypeInfo()
        {
            var original = new ObjectHolder { content = new GridCell[,] { { new GridCell { name = "x", value = 7 } } } };
            string json = new JsonSerializer().Serialize(original);
            var value = Deserialize<ObjectHolder>(json);
            var grid = Assert.IsType<GridCell[,]>(value.content);
            Assert.Equal("x", grid[0, 0].name);
            Assert.Equal(7, grid[0, 0].value);
        }

        public class ObjectHolder
        {
            public object content;
        }

        [Fact]
        public void Deserialize_StringArray_WithNull()
        {
            var value = Deserialize<string[]>("[\"a\",null,\"b\"]");
            Assert.Equal(new[] { "a", null, "b" }, value);
        }

        [Fact]
        public void Deserialize_ListOfInt()
        {
            var value = Deserialize<List<int>>("[1,2,3]");
            Assert.Equal(new[] { 1, 2, 3 }, value);
        }

        [Fact]
        public void Deserialize_ListOfNullableInt()
        {
            var value = Deserialize<List<int?>>("[1,null,2]");
            Assert.Equal(new int?[] { 1, null, 2 }, value);
        }

        [Fact]
        public void Deserialize_IReadOnlyList()
        {
            var value = Deserialize<IReadOnlyList<string>>("[\"a\",\"b\"]");
            Assert.Equal(new[] { "a", "b" }, value);
        }

        [Fact]
        public void Deserialize_IEnumerableOfInt()
        {
            var value = Deserialize<IEnumerable<int>>("[1,2]");
            Assert.Equal(new[] { 1, 2 }, value);
        }

        [Fact]
        public void Deserialize_IEnumerable_NonGeneric()
        {
            var value = Deserialize<IEnumerable>("[1,\"a\",null]");
            var list = value.Cast<object>().ToList();
            Assert.Equal(new object[] { 1, "a", null }, list);
        }

        public class ArrayListHolder
        {
            public ArrayList Items;
        }

        public class EnumerableConstructedList : ArrayList
        {
            public bool CreatedFromEnumerable;
            public EnumerableConstructedList() { }
            public EnumerableConstructedList(IEnumerable items)
            {
                foreach (var item in items) Add(item);
                CreatedFromEnumerable = true;
            }
        }

        [Fact]
        public void Deserialize_ArrayList_WithoutReferenceResolution()
        {
            // ArrayList has no IEnumerable constructor, so it must be filled element by element.
            var settings = new JsonDeserializer.Settings(); // reference resolution is disabled by default
            var value = Deserialize<ArrayList>("[1,\"a\",null,[2]]", settings);
            Assert.Equal(4, value.Count);
            Assert.Equal(1, value[0]);
            Assert.Equal("a", value[1]);
            Assert.Null(value[2]);

            var holder = Deserialize<ArrayListHolder>("{\"Items\":[1,\"b\"]}", settings);
            Assert.Equal(new object[] { 1, "b" }, holder.Items.Cast<object>().ToArray());

            Assert.Empty(Deserialize<ArrayList>("[]", settings));
        }

        [Fact]
        public void Deserialize_NonGenericListWithEnumerableConstructor_UsesConstructor()
        {
            var settings = new JsonDeserializer.Settings(); // reference resolution is disabled by default
            var value = Deserialize<EnumerableConstructedList>("[1,\"a\"]", settings);
            Assert.True(value.CreatedFromEnumerable);
            Assert.Equal(new object[] { 1, "a" }, value.Cast<object>().ToArray());
        }

        [Fact]
        public void Deserialize_Dictionary_String_Int()
        {
            var value = Deserialize<Dictionary<string, int>>("{\"a\":1,\"b\":2}");
            Assert.Equal(1, value["a"]);
            Assert.Equal(2, value["b"]);
        }

        [Fact]
        public void Deserialize_Dictionary_Int_String()
        {
            var value = Deserialize<Dictionary<int, string>>("{\"2\":\"b\",\"1\":\"a\"}");
            Assert.Equal("a", value[1]);
            Assert.Equal("b", value[2]);
        }

        [Fact]
        public void Deserialize_IReadOnlyDictionary_String_Int()
        {
            var value = Deserialize<IReadOnlyDictionary<string, int>>("{\"a\":1,\"b\":2}");
            Assert.Equal(2, value["b"]);
        }

        [Fact]
        public void Deserialize_ISet_Int()
        {
            var value = Deserialize<ISet<int>>("[1,2,2]");
            Assert.Equal(2, value.Count);
            Assert.Contains(1, value);
            Assert.Contains(2, value);
        }

        [Fact]
        public void Deserialize_ByteArray_FromBase64()
        {
            var value = Deserialize<byte[]>("\"AQIDBA==\"");
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, value);
        }

        [Fact]
        public void Deserialize_ByteArray_FromArray()
        {
            var value = Deserialize<byte[]>("[1,2,3,4]");
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, value);
        }

        [Fact]
        public void Deserialize_IDictionary_String_Int()
        {
            var value = Deserialize<IDictionary<string, int>>("{\"a\":1,\"b\":2}");
            Assert.Equal(1, value["a"]);
            Assert.Equal(2, value["b"]);
        }

        [Fact]
        public void Deserialize_Dictionary_String_Int_FromArrayOfKeyValuePairs()
        {
            const string json = "[{\"key\":\"a\",\"value\":1},{\"key\":\"b\",\"value\":2}]";

            var value = Deserialize<Dictionary<string, int>>(json);

            Assert.Equal(2, value.Count);
            Assert.Equal(1, value["a"]);
            Assert.Equal(2, value["b"]);
        }

        [Fact]
        public void Deserialize_IReadOnlyDictionary_String_Int_FromArrayOfKeyValuePairs()
        {
            const string json = "[{\"key\":\"a\",\"value\":1},{\"key\":\"b\",\"value\":2}]";

            var value = Deserialize<IReadOnlyDictionary<string, int>>(json);

            Assert.Equal(2, value.Count);
            Assert.Equal(1, value["a"]);
            Assert.Equal(2, value["b"]);
        }

        [Fact]
        public void Deserialize_Dictionary_String_Int_FromArrayOfKeyValuePairs_PublicFieldsAndProperties_IsRead()
        {
            var settings = new JsonDeserializer.Settings
            {
                dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties,
                rethrowExceptions = false,
                logCatchedExceptions = false
            };
            var deserializer = new JsonDeserializer(settings);

            const string json = "[{\"Key\":\"a\",\"Value\":1},{\"Key\":\"b\",\"Value\":2}]";

            Assert.True(deserializer.TryDeserialize(json, out Dictionary<string, int> value));
            Assert.Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }, value);
        }

        [Fact]
        public void Deserialize_IReadOnlyDictionary_String_Int_FromArrayOfKeyValuePairs_PublicFieldsAndProperties_IsRead()
        {
            var settings = new JsonDeserializer.Settings
            {
                dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties,
                rethrowExceptions = false,
                logCatchedExceptions = false
            };
            var deserializer = new JsonDeserializer(settings);

            const string json = "[{\"Key\":\"a\",\"Value\":1},{\"Key\":\"b\",\"Value\":2}]";

            Assert.True(deserializer.TryDeserialize(json, out IReadOnlyDictionary<string, int> value));
            Assert.Equal(2, value.Count);
            Assert.Equal(1, value["a"]);
            Assert.Equal(2, value["b"]);
        }

        public interface ICustomStringIntDictionary : IDictionary<string, int> { }

        [Fact]
        public void Deserialize_IDictionary_WithoutTypeMapping_FallsBackToDictionary()
        {
            var settings = new JsonDeserializer.Settings();
            settings.ConfigureGenericType(typeof(IDictionary<,>), null);

            var value = Deserialize<IDictionary<string, int>>("{\"a\":1,\"b\":2}", settings);

            Assert.IsType<Dictionary<string, int>>(value);
            Assert.Equal(2, value["b"]);
        }

        [Fact]
        public void Deserialize_UnmappedCustomDictionaryInterface_FailsWithNotSupported()
        {
            var settings = new JsonDeserializer.Settings
            {
                rethrowExceptions = true,
                logCatchedExceptions = false
            };
            var deserializer = new JsonDeserializer(settings);

            var exception = Record.Exception(() => deserializer.TryDeserialize("{\"a\":1}", out ICustomStringIntDictionary _));

            Assert.NotNull(exception);
            Assert.Contains(typeof(ICustomStringIntDictionary).Name, exception.ToString());
            Assert.DoesNotContain(nameof(NotImplementedException), exception.ToString());
        }

        public class RefNode
        {
            public int Id;
            public Queue<RefNode> Children;
            public ObjectCollection Objects;
            public object Other;
            public RefNode Ref;
        }

        // Non-generic collection that can only be constructed from its elements (read by the non-generic enumerable reader).
        public class ObjectCollection : IEnumerable
        {
            readonly List<object> items = new List<object>();
            public ObjectCollection(IEnumerable items) { foreach (var item in items) this.items.Add(item); }
            public object this[int index] => items[index];
            public int Count => items.Count;
            public IEnumerator GetEnumerator() => items.GetEnumerator();
        }

        /// <summary>
        /// Collections constructed from their elements use pooled element readers (C71). Nested collections of the
        /// same type must not share a reader, and a reader reused after a successful or failed read must start at
        /// index 0 again, otherwise element ref paths would point to wrong elements.
        /// </summary>
        [Fact]
        public void Deserialize_ConstructedCollections_ReusedElementReaders_KeepElementRefPathsCorrect()
        {
            var shared = new RefNode { Id = 3 };
            var second = new RefNode { Id = 4, Ref = shared };
            var objectElement = new RefNode { Id = 5 };
            var root = new RefNode
            {
                Id = 1,
                Children = new Queue<RefNode>(new[]
                {
                    new RefNode { Id = 2, Children = new Queue<RefNode>(new[] { new RefNode { Id = 21 }, shared }) },
                    second
                }),
                Objects = new ObjectCollection(new object[] { "x", objectElement }),
                Other = objectElement,
                Ref = second
            };
            string json = new JsonSerializer(new JsonSerializer.Settings
            {
                referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef,
                referenceFormat = JsonSerializer.ReferenceFormat.JsonPath,
                typeInfoHandling = JsonSerializer.TypeInfoHandling.AddNoTypeInfo
            }).Serialize(root);
            Assert.Contains("\"$ref\":\"$.Children[0].Children[1]\"", json);
            Assert.Contains("\"$ref\":\"$.Children[1]\"", json);
            Assert.Contains("\"$ref\":\"$.Objects[1]\"", json);

            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings
            {
                referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault,
                rethrowExceptions = false,
                logCatchedExceptions = false
            });

            for (int round = 0; round < 4; round++)
            {
                Assert.True(deserializer.TryDeserialize(json, out RefNode restored), $"round {round}: {json}");
                var children = restored.Children.ToArray();
                var grandChildren = children[0].Children.ToArray();
                Assert.Equal(new[] { 21, 3 }, grandChildren.Select(n => n.Id));
                Assert.Equal(4, children[1].Id);
                Assert.Same(children[1], restored.Ref);
                Assert.Same(grandChildren[1], children[1].Ref);
                Assert.Equal(2, restored.Objects.Count);
                Assert.Equal("x", restored.Objects[0]);
                Assert.NotNull(restored.Objects[1]);
                Assert.Same(restored.Objects[1], restored.Other);

                // A failed read in the middle of nested collections leaves its readers unreturned.
                if (round == 1) Assert.False(deserializer.TryDeserialize(json.Substring(0, json.IndexOf("21", StringComparison.Ordinal) + 2) + ",]", out RefNode _));
            }
        }

    }
}
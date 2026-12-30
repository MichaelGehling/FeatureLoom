using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Dictionaries written as pair arrays ([{"key":..,"value":..}, ...]) are read by the same rule in all paths
    /// (reading, populating, with element settings): "key"/"Key" and "value"/"Value" in any order, other fields
    /// skipped, a missing key fails, a missing value becomes the default value (C70).
    /// </summary>
    public class JsonDeserializerPairArrayTests
    {
        public class Item { public int A; }

        public class Key
        {
            public int Id;
            public override bool Equals(object obj) => obj is Key other && other.Id == Id;
            public override int GetHashCode() => Id;
        }

        public class Holder
        {
            public Dictionary<Key, Item> Dict;
            public Item LooseItem;
            public Key LooseKey;
        }

        static JsonDeserializer CreateDeserializer(Action<JsonDeserializer.Settings> configure = null)
        {
            var settings = new JsonDeserializer.Settings { rethrowExceptions = false, logCatchedExceptions = false };
            configure?.Invoke(settings);
            return new JsonDeserializer(settings);
        }

        static void ConfigureItemElement(JsonDeserializer.Settings settings) =>
            settings.ConfigureType<Dictionary<string, Item>>(t => t.ConfigureElement<Item>(e =>
                e.ConfigureMember<int>(nameof(Item.A), member => member.OverrideName("x"))));

        // Each reading path of the dictionary reader: creating (with and without element settings),
        // populating with populatable values and populating with non-populatable values.
        public static readonly (string name, Func<string, string, Dictionary<string, int>> read)[] paths =
        {
            ("read int", (json, value) => Read<Dictionary<string, int>>(json.Replace("@V", value), null)),
            ("populate int", (json, value) => Populate(json.Replace("@V", value), new Dictionary<string, int> { ["old"] = 9 }, null)),
            ("read item", (json, value) => ToInts(Read<Dictionary<string, Item>>(json.Replace("@V", "{\"A\":" + value + "}"), null))),
            ("read item with element settings", (json, value) => ToInts(Read<Dictionary<string, Item>>(json.Replace("@V", "{\"x\":" + value + "}"), ConfigureItemElement))),
            ("populate item", (json, value) => ToInts(Populate(json.Replace("@V", "{\"A\":" + value + "}"), new Dictionary<string, Item> { ["old"] = new Item() }, null))),
        };

        static T Read<T>(string json, Action<JsonDeserializer.Settings> configure) =>
            CreateDeserializer(configure).TryDeserialize(json, out T result) ? result : default;

        static T Populate<T>(string json, T existing, Action<JsonDeserializer.Settings> configure) where T : class =>
            CreateDeserializer(configure).TryPopulate(json, existing) ? existing : null;

        static Dictionary<string, int> ToInts(Dictionary<string, Item> dict)
        {
            if (dict == null) return null;
            var result = new Dictionary<string, int>();
            foreach (var pair in dict) result[pair.Key] = pair.Value?.A ?? -1;
            return result;
        }

        public static IEnumerable<object[]> PathIndices()
        {
            for (int i = 0; i < paths.Length; i++) yield return new object[] { i };
        }

        [Theory]
        [MemberData(nameof(PathIndices))]
        public void PairArray_BothCasingsAnyOrderAndUnknownFields_AreAcceptedInAllPaths(int pathIndex)
        {
            var (name, read) = paths[pathIndex];
            string[] variants =
            {
                "[{\"key\":\"a\",\"value\":@V},{\"key\":\"b\",\"value\":@V}]",
                "[{\"Key\":\"a\",\"Value\":@V},{\"Key\":\"b\",\"Value\":@V}]",
                "[{\"value\":@V,\"key\":\"a\"},{\"Value\":@V,\"Key\":\"b\"}]",
                "[{\"Key\":\"a\",\"value\":@V},{\"key\":\"b\",\"Value\":@V}]",
                "[ { \"extra\" : [1,{\"x\":\"y\"}] , \"Value\" : @V , \"key\" : \"a\" , \"more\" : null } , {\"key\":\"b\",\"value\":@V,\"z\":{}} ]",
            };

            foreach (var json in variants)
            {
                var result = read(json, "3");
                Assert.True(result != null, $"{name}: {json}");
                Assert.Equal(new Dictionary<string, int> { ["a"] = 3, ["b"] = 3 }, result);
            }
        }

        [Theory]
        [MemberData(nameof(PathIndices))]
        public void PairArray_MissingKeyFails_MissingValueIsDefault_InAllPaths(int pathIndex)
        {
            var (name, read) = paths[pathIndex];

            Assert.True(read("[{\"value\":@V}]", "3") == null, name);
            Assert.True(read("[{\"key\":\"a\",\"value\":@V},{\"extra\":1}]", "3") == null, name);

            var result = read("[{\"key\":\"a\"},{\"key\":\"b\",\"value\":@V}]", "3");
            Assert.True(result != null, name);
            Assert.Equal(2, result.Count);
            Assert.Equal(3, result["b"]);
            // default(int) for int values, null (mapped to -1) for item values
            Assert.True(result["a"] == 0 || result["a"] == -1, name);
        }

        [Fact]
        public void PairArray_PublicFieldsAndPropertiesSerializer_RoundTrips()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings
            {
                dataSelection = JsonSerializer.DataSelection.PublicFieldsAndProperties
            });
            var dict = new Dictionary<Key, Item> { [new Key { Id = 1 }] = new Item { A = 5 }, [new Key { Id = 2 }] = new Item { A = 6 } };
            string json = serializer.Serialize(dict);
            Assert.Contains("\"Key\":", json);
            Assert.Contains("\"Value\":", json);

            Assert.True(new JsonDeserializer().TryDeserialize(json, out Dictionary<Key, Item> restored));
            Assert.Equal(5, restored[new Key { Id = 1 }].A);
            Assert.Equal(6, restored[new Key { Id = 2 }].A);

            var readWithPublicAccess = new JsonDeserializer(new JsonDeserializer.Settings { dataAccess = JsonDeserializer.DataAccess.PublicFieldsAndProperties });
            Assert.True(readWithPublicAccess.TryDeserialize(json, out restored));
            Assert.Equal(6, restored[new Key { Id = 2 }].A);
        }

        [Fact]
        public void PairArray_Populate_ComplexKeys_PopulatesExistingValueWhenKeyPrecedesValue()
        {
            var existingItem = new Item { A = 1 };
            var otherItem = new Item { A = 2 };
            var dict = new Dictionary<Key, Item> { [new Key { Id = 1 }] = existingItem, [new Key { Id = 2 }] = otherItem };

            // key before value: the existing value is populated; value before key: a new value is read
            const string json = "[{\"key\":{\"Id\":1},\"value\":{\"A\":10}},{\"value\":{\"A\":20},\"key\":{\"Id\":2}},{\"key\":{\"Id\":3},\"value\":{\"A\":30}}]";
            Assert.True(CreateDeserializer().TryPopulate(json, dict));

            Assert.Equal(3, dict.Count);
            Assert.Same(existingItem, dict[new Key { Id = 1 }]);
            Assert.Equal(10, existingItem.A);
            Assert.NotSame(otherItem, dict[new Key { Id = 2 }]);
            Assert.Equal(20, dict[new Key { Id = 2 }].A);
            Assert.Equal(30, dict[new Key { Id = 3 }].A);
        }

        [Fact]
        public void PairArray_Populate_NonPopulatableValues_ReplacesContent()
        {
            var dict = new Dictionary<Key, int> { [new Key { Id = 1 }] = 1, [new Key { Id = 9 }] = 9 };
            Assert.True(CreateDeserializer().TryPopulate("[{\"value\":10,\"Key\":{\"Id\":1}},{\"key\":{\"Id\":2},\"value\":20}]", dict));
            Assert.Equal(new Dictionary<Key, int> { [new Key { Id = 1 }] = 10, [new Key { Id = 2 }] = 20 }, dict);
        }

        [Fact]
        public void PairArray_SerializerElementSettings_TargetThePairOrTheValue()
        {
            var settings = new JsonSerializer.Settings();
            settings.ConfigureType<Dictionary<string, int>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                t.ConfigureElement<KeyValuePair<string, int>>(e => e.ConfigureMember<int>("value", m => m.OverrideName("v")));
            });
            Assert.Equal("[{\"key\":\"a\",\"v\":1}]", new JsonSerializer(settings).Serialize(new Dictionary<string, int> { ["a"] = 1 }));

            // C72: like the deserializer, the serializer also accepts the value type in pair-array shape.
            var valueSettings = new JsonSerializer.Settings();
            valueSettings.ConfigureType<Dictionary<string, int>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                t.ConfigureElement<int>(e => { });
            });
            Assert.Equal("[{\"key\":\"a\",\"value\":1}]", new JsonSerializer(valueSettings).Serialize(new Dictionary<string, int> { ["a"] = 1 }));

            var invalid = new JsonSerializer.Settings();
            Assert.ThrowsAny<Exception>(() => invalid.ConfigureType<Dictionary<string, int>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                t.ConfigureElement<string>(e => { });
            }));
        }

        static JsonSerializer RefSerializer(JsonSerializer.DataSelection dataSelection) => new JsonSerializer(new JsonSerializer.Settings
        {
            referenceCheck = JsonSerializer.ReferenceCheck.AlwaysReplaceByRef,
            referenceFormat = JsonSerializer.ReferenceFormat.JsonPath,
            dataSelection = dataSelection
        });

        static JsonDeserializer RefDeserializer() => CreateDeserializer(s =>
            s.referenceResolutionMode = JsonDeserializer.Settings.ReferenceResolutionMode.EnabledByDefault);

        [Theory]
        [InlineData(JsonSerializer.DataSelection.PublicAndPrivateFields_CleanBackingFields, false)]
        [InlineData(JsonSerializer.DataSelection.PublicAndPrivateFields_CleanBackingFields, true)]
        [InlineData(JsonSerializer.DataSelection.PublicFieldsAndProperties, false)]
        [InlineData(JsonSerializer.DataSelection.PublicFieldsAndProperties, true)]
        public void PairArray_RefPathsToKeysAndValues_AreResolved(JsonSerializer.DataSelection dataSelection, bool populate)
        {
            var sharedKey = new Key { Id = 1 };
            var sharedItem = new Item { A = 5 };
            var holder = new Holder
            {
                Dict = new Dictionary<Key, Item> { [sharedKey] = sharedItem, [new Key { Id = 2 }] = new Item { A = 6 } },
                LooseItem = sharedItem,
                LooseKey = sharedKey
            };
            string json = RefSerializer(dataSelection).Serialize(holder);
            Assert.Contains("\"$ref\":\"$.Dict[0]." + (dataSelection == JsonSerializer.DataSelection.PublicFieldsAndProperties ? "Value" : "value") + "\"", json);
            Assert.Contains("\"$ref\":\"$.Dict[0]." + (dataSelection == JsonSerializer.DataSelection.PublicFieldsAndProperties ? "Key" : "key") + "\"", json);

            Holder restored;
            if (populate)
            {
                restored = new Holder { Dict = new Dictionary<Key, Item> { [new Key { Id = 1 }] = new Item() } };
                Assert.True(RefDeserializer().TryPopulate(json, restored), json);
            }
            else Assert.True(RefDeserializer().TryDeserialize(json, out restored), json);

            Assert.Equal(2, restored.Dict.Count);
            Assert.Same(restored.Dict[new Key { Id = 1 }], restored.LooseItem);
            Assert.Equal(5, restored.LooseItem.A);
            Assert.Contains(restored.LooseKey, restored.Dict.Keys);
            foreach (var key in restored.Dict.Keys) if (key.Id == 1) Assert.Same(key, restored.LooseKey);
        }
    }
}

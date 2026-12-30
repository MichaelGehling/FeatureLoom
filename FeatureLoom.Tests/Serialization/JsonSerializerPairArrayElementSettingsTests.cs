using System;
using System.Collections;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// C72: element settings configured for the value type of a dictionary apply to the values in both dictionary shapes,
    /// also when the dictionary is written as an array of pairs (explicitly or because the key type requires it).
    /// </summary>
    public class JsonSerializerPairArrayElementSettingsTests
    {
        public enum Color { Red, Green }

        public class Item { public int A; }

        public class DerivedItem : Item { public int B; }

        public class Key
        {
            public int Id;
            public override bool Equals(object obj) => obj is Key other && other.Id == Id;
            public override int GetHashCode() => Id;
        }

        public class Holder { public Dictionary<Key, Color> Dict; }

        public class ReadOnlyOnlyDictionary : IReadOnlyDictionary<string, Color>
        {
            readonly Dictionary<string, Color> inner = new Dictionary<string, Color>();
            public ReadOnlyOnlyDictionary(string key, Color value) => inner[key] = value;
            public Color this[string key] => inner[key];
            public IEnumerable<string> Keys => inner.Keys;
            public IEnumerable<Color> Values => inner.Values;
            public int Count => inner.Count;
            public bool ContainsKey(string key) => inner.ContainsKey(key);
            public bool TryGetValue(string key, out Color value) => inner.TryGetValue(key, out value);
            public IEnumerator<KeyValuePair<string, Color>> GetEnumerator() => inner.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
        }

        static string Serialize<T>(T value, Action<JsonSerializer.Settings> configure)
        {
            var settings = new JsonSerializer.Settings();
            configure(settings);
            return new JsonSerializer(settings).Serialize(value);
        }

        static void EnumAsStringValues<T>(JsonSerializer.TypeWriteSettings<T> t) => t.ConfigureElement<Color>(e => e.SetEnumAsString(true));

        static void RenameItemA<T>(JsonSerializer.TypeWriteSettings<T> t) =>
            t.ConfigureElement<Item>(e => e.ConfigureMember<int>(nameof(Item.A), m => m.OverrideName("x")));

        [Fact]
        public void ValueSettings_ApplyToValues_InPairArrayShape()
        {
            string json = Serialize(new Dictionary<string, Color> { ["a"] = Color.Green }, s => s.ConfigureType<Dictionary<string, Color>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                EnumAsStringValues(t);
            }));
            Assert.Equal("[{\"key\":\"a\",\"value\":\"Green\"}]", json);
        }

        [Fact]
        public void ValueSettings_ApplyToValues_InObjectShape_Unchanged()
        {
            string json = Serialize(new Dictionary<string, Color> { ["a"] = Color.Green }, s => s.ConfigureType<Dictionary<string, Color>>(EnumAsStringValues));
            Assert.Equal("{\"a\":\"Green\"}", json);
        }

        [Fact]
        public void ValueMemberSettings_ApplyToValues_InPairArrayShape()
        {
            string json = Serialize(new Dictionary<string, Item> { ["a"] = new Item { A = 1 } }, s => s.ConfigureType<Dictionary<string, Item>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                RenameItemA(t);
            }));
            Assert.Equal("[{\"key\":\"a\",\"value\":{\"x\":1}}]", json);
        }

        [Fact]
        public void ValueSettings_ApplyToValues_WithPropertyDataSelection()
        {
            var dict = new Dictionary<string, Item> { ["a"] = new Item { A = 1 } };
            void Shape(JsonSerializer.Settings s)
            {
                s.dataSelection = JsonSerializer.DataSelection.PublicFieldsAndProperties;
                s.ConfigureType<Dictionary<string, Item>>(t => t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray));
            }
            string baseline = Serialize(dict, Shape);
            Assert.Contains("\"A\":1", baseline);

            string json = Serialize(dict, s =>
            {
                Shape(s);
                s.ConfigureType<Dictionary<string, Item>>(RenameItemA);
            });
            Assert.Equal(baseline.Replace("\"A\":", "\"x\":"), json);
        }

        [Fact]
        public void ValueSettings_ApplyToValues_WhenKeyTypeForcesPairArray()
        {
            var dict = new Dictionary<Key, Color> { [new Key { Id = 1 }] = Color.Green };
            string baseline = Serialize(dict, s => { });
            Assert.StartsWith("[", baseline);
            Assert.Contains("\"value\":1", baseline);

            string json = Serialize(dict, s => s.ConfigureType<Dictionary<Key, Color>>(EnumAsStringValues));
            Assert.Equal(baseline.Replace("\"value\":1", "\"value\":\"Green\""), json);
        }

        [Fact]
        public void ValueSettings_ApplyToValues_ForMemberScopedDictionary()
        {
            var holder = new Holder { Dict = new Dictionary<Key, Color> { [new Key { Id = 1 }] = Color.Green } };
            string json = Serialize(holder, s => s.ConfigureType<Holder>(t =>
                t.ConfigureMember<Dictionary<Key, Color>>(nameof(Holder.Dict), EnumAsStringValues)));
            Assert.Contains("\"value\":\"Green\"", json);
        }

        [Fact]
        public void ValueSettings_ApplyToValues_ForReadOnlyDictionary()
        {
            string json = Serialize(new ReadOnlyOnlyDictionary("a", Color.Green), s => s.ConfigureType<ReadOnlyOnlyDictionary>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                EnumAsStringValues(t);
            }));
            Assert.Equal("[{\"key\":\"a\",\"value\":\"Green\"}]", json);
        }

        [Fact]
        public void ValueSettings_ApplyToValues_ForGenericTypeDefinition()
        {
            void Configure(JsonSerializer.Settings s) => s.ConfigureGenericType(typeof(Dictionary<,>), t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                t.ConfigureElement<Color>(e => e.SetEnumAsString(true));
            });

            Assert.Equal("[{\"key\":\"a\",\"value\":\"Green\"}]", Serialize(new Dictionary<string, Color> { ["a"] = Color.Green }, Configure));
            // Dictionaries with another value type are not affected by the element settings.
            Assert.Equal("[{\"key\":\"a\",\"value\":1}]", Serialize(new Dictionary<string, int> { ["a"] = 1 }, Configure));
        }

        [Fact]
        public void ValueSettings_ForDeviatingValues_MatchObjectShape()
        {
            var dict = new Dictionary<string, Item> { ["a"] = new DerivedItem { A = 1, B = 2 } };
            string objectJson = Serialize(dict, s => s.ConfigureType<Dictionary<string, Item>>(RenameItemA));
            string pairJson = Serialize(dict, s => s.ConfigureType<Dictionary<string, Item>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                RenameItemA(t);
            }));

            string objectValue = objectJson.Substring("{\"a\":".Length, objectJson.Length - "{\"a\":".Length - 1);
            Assert.Equal("[{\"key\":\"a\",\"value\":" + objectValue + "}]", pairJson);
        }

        [Fact]
        public void ValueSettings_KeepMemberConfigurationOfThePairType()
        {
            void Configure(JsonSerializer.Settings s, Action<JsonSerializer.MemberWriteSettings<Color>> configureValueMember)
            {
                s.ConfigureType<KeyValuePair<string, Color>>(t => t.ConfigureMember("value", configureValueMember));
                s.ConfigureType<Dictionary<string, Color>>(t =>
                {
                    t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                    EnumAsStringValues(t);
                });
            }
            var dict = new Dictionary<string, Color> { ["a"] = Color.Green };

            Assert.Equal("[{\"key\":\"a\",\"v\":\"Green\"}]", Serialize(dict, s => Configure(s, m => m.OverrideName("v"))));
            Assert.Equal("[{\"key\":\"a\"}]", Serialize(dict, s => Configure(s, m => m.SetIgnore())));
            // Value-shaping settings of the pair member are overridden by the more local element settings.
            Assert.Equal("[{\"key\":\"a\",\"v\":\"Green\"}]", Serialize(dict, s => Configure(s, m => { m.OverrideName("v"); m.SetEnumAsString(false); })));
        }

        [Fact]
        public void PairSettings_StillApplyToPairs()
        {
            string json = Serialize(new Dictionary<string, Color> { ["a"] = Color.Green }, s => s.ConfigureType<Dictionary<string, Color>>(t =>
            {
                t.SetDictionaryShape(JsonSerializer.DictionaryShape.KeyValuePairArray);
                t.ConfigureElement<KeyValuePair<string, Color>>(e => e.ConfigureMember<Color>("value", m => m.SetEnumAsString(true)));
            }));
            Assert.Equal("[{\"key\":\"a\",\"value\":\"Green\"}]", json);
        }
    }
}

using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Members whose type cannot be represented in JSON (pointers) must be skipped instead of failing.
    /// </summary>
    public unsafe class JsonUnsupportedMemberTypeTests
    {
        public class WithPointers
        {
            public int A = 1;
            public void* VoidPtr;
            public int* IntPtrField;
            private void* privatePtr;
            public int B = 2;

            public void SetPointers(void* p)
            {
                VoidPtr = p;
                IntPtrField = (int*)p;
                privatePtr = p;
            }

            public bool PrivatePtrIsNull() => privatePtr == null;
        }

        public struct StructWithPointer
        {
            public int A;
            public void* Ptr;
        }

        public class Holder
        {
            public StructWithPointer? Nullable;
            public StructWithPointer Plain;
        }

        [Theory]
        [InlineData(JsonSerializer.DataSelection.PublicAndPrivateFields)]
        [InlineData(JsonSerializer.DataSelection.PublicAndPrivateFields_RemoveBackingFields)]
        [InlineData(JsonSerializer.DataSelection.PublicFieldsAndProperties)]
        public void Serialize_SkipsPointerMembers(JsonSerializer.DataSelection dataSelection)
        {
            int x = 42;
            var item = new WithPointers();
            item.SetPointers(&x);
            var serializer = new JsonSerializer(new JsonSerializer.Settings { dataSelection = dataSelection });
            Assert.Equal("{\"A\":1,\"B\":2}", serializer.Serialize(item));
        }

        [Fact]
        public void Serialize_SkipsPointerMembersInStructsAndNullableStructs()
        {
            var holder = new Holder { Nullable = new StructWithPointer { A = 3 }, Plain = new StructWithPointer { A = 4 } };
            Assert.Equal("{\"Nullable\":{\"A\":3},\"Plain\":{\"A\":4}}", new JsonSerializer().Serialize(holder));
        }

        [Fact]
        public void Deserialize_IgnoresPointerMembers()
        {
            var deserializer = new JsonDeserializer();
            Assert.True(deserializer.TryDeserialize("{\"A\":5,\"VoidPtr\":123,\"IntPtrField\":null,\"B\":6}", out WithPointers result));
            Assert.Equal(5, result.A);
            Assert.Equal(6, result.B);
            Assert.True(result.VoidPtr == null);
            Assert.True(result.IntPtrField == null);
            Assert.True(result.PrivatePtrIsNull());
        }

        [Fact]
        public void Deserialize_StructWithPointer()
        {
            var deserializer = new JsonDeserializer();
            Assert.True(deserializer.TryDeserialize("{\"Nullable\":{\"A\":3},\"Plain\":{\"A\":4}}", out Holder result));
            Assert.Equal(3, result.Nullable.Value.A);
            Assert.Equal(4, result.Plain.A);
        }
    }
}

using System;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Deep or cyclic structures must fail with a catchable exception instead of overflowing the stack.
    /// </summary>
    public class JsonMaxDepthTests
    {
        public class Node
        {
            public Node Next;
            public int Value;
        }

        static Node CreateChain(int length)
        {
            Node root = new Node();
            Node current = root;
            for (int i = 1; i < length; i++)
            {
                current.Next = new Node { Value = i };
                current = current.Next;
            }
            return root;
        }

        static string NestedArrays(int depth) => new string('[', depth) + new string(']', depth);
        static string NestedArraysWithLeaf(int depth) => new string('[', depth) + "1" + new string(']', depth);

        static string NestedObjects(int depth)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < depth; i++) sb.Append("{\"Next\":");
            sb.Append("null");
            for (int i = 0; i < depth; i++) sb.Append('}');
            return sb.ToString();
        }

        [Fact]
        public void Serialize_CycleWithNoRefCheck_ThrowsInsteadOfStackOverflow()
        {
            var node = new Node();
            node.Next = node;
            var serializer = new JsonSerializer(new JsonSerializer.Settings { referenceCheck = JsonSerializer.ReferenceCheck.NoRefCheck });
            Assert.ThrowsAny<Exception>(() => serializer.Serialize(node));

            // Serializer is reusable after the failure.
            Assert.Equal("{\"Next\":null,\"Value\":5}", serializer.Serialize(new Node { Value = 5 }));
        }

        [Fact]
        public void Serialize_RespectsMaxDepth()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { maxDepth = 32 });
            serializer.Serialize(CreateChain(32));
            Assert.ThrowsAny<Exception>(() => serializer.Serialize(CreateChain(33)));
            serializer.Serialize(CreateChain(32));
        }

        [Fact]
        public void Serialize_MaxDepth_IsRoundedUpToMultipleOf32()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { maxDepth = 10 });
            serializer.Serialize(CreateChain(32));
            Assert.ThrowsAny<Exception>(() => serializer.Serialize(CreateChain(33)));
        }

        public class ArrNode
        {
            public ArrNode[] Items;
        }

        // Root array + n objects + (n-1) inner arrays = 2n nesting levels.
        static ArrNode[] NestedArrNodes(int n)
        {
            var current = new ArrNode();
            for (int i = 1; i < n; i++) current = new ArrNode { Items = new[] { current } };
            return new[] { current };
        }

        [Fact]
        public void Serialize_RespectsMaxDepth_Arrays()
        {
            var serializer = new JsonSerializer(new JsonSerializer.Settings { maxDepth = 32 });
            serializer.Serialize(NestedArrNodes(16));
            Assert.ThrowsAny<Exception>(() => serializer.Serialize(NestedArrNodes(17)));
        }

        [Fact]
        public void Serialize_DefaultMaxDepth_AllowsDeepGraphs()
        {
            var serializer = new JsonSerializer();
            serializer.Serialize(CreateChain(900));
        }

        [Fact]
        public void Serialize_SmallStack_ThrowsCatchable()
        {
            Exception caught = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var serializer = new JsonSerializer(new JsonSerializer.Settings { maxDepth = int.MaxValue, referenceCheck = JsonSerializer.ReferenceCheck.NoRefCheck });
                    var node = new Node();
                    node.Next = node;
                    serializer.Serialize(node);
                }
                catch (Exception e) { caught = e; }
            }, 256 * 1024);
            thread.Start();
            thread.Join();
            Assert.IsType<InsufficientExecutionStackException>(caught);
        }

        [Fact]
        public void Deserialize_RespectsMaxDepth_TypedObjects()
        {
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { maxDepth = 32 });
            Assert.True(deserializer.TryDeserialize(NestedObjects(32), out Node _));
            Assert.False(deserializer.TryDeserialize(NestedObjects(33), out Node _));
            Assert.True(deserializer.TryDeserialize(NestedObjects(32), out Node _));
        }

        [Fact]
        public void Deserialize_MaxDepth_IsRoundedUpToMultipleOf32()
        {
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { maxDepth = 10 });
            Assert.True(deserializer.TryDeserialize(NestedObjects(32), out Node _));
            Assert.False(deserializer.TryDeserialize(NestedObjects(33), out Node _));
        }

        [Fact]
        public void Deserialize_RespectsMaxDepth_UntypedArrays()
        {
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { maxDepth = 32 });
            Assert.True(deserializer.TryDeserialize(NestedArraysWithLeaf(32), out object _));
            Assert.False(deserializer.TryDeserialize(NestedArraysWithLeaf(33), out object _));
        }

        [Fact]
        public void Deserialize_RespectsMaxDepth_SkippedValues()
        {
            var deserializer = new JsonDeserializer(new JsonDeserializer.Settings { maxDepth = 32 });
            Assert.True(deserializer.TryDeserialize("{\"Unknown\":" + NestedArrays(31) + ",\"Value\":3}", out Node ok));
            Assert.Equal(3, ok.Value);
            // Skipped leaf values do not count a level, so the limit applies with a tolerance of one level.
            Assert.False(deserializer.TryDeserialize("{\"Unknown\":" + NestedArrays(33) + ",\"Value\":3}", out Node _));
            Assert.True(deserializer.TryDeserialize("{\"Unknown\":" + NestedArrays(31) + ",\"Value\":3}", out Node _));
        }

        [Fact]
        public void Deserialize_HugeNesting_FailsWithoutStackOverflow()
        {
            var deserializer = new JsonDeserializer();
            Assert.False(deserializer.TryDeserialize(NestedArrays(100_000), out object _));
            Assert.False(deserializer.TryDeserialize(NestedObjects(100_000), out Node _));
            Assert.True(deserializer.TryDeserialize(NestedObjects(500), out Node _));
        }

        [Fact]
        public void Deserialize_DefaultMaxDepth_AllowsDeepInput()
        {
            // The reachable depth also depends on the stack size, whose default differs between the runtimes (.NET Framework: 1 MB).
            RunWithStack(8 * 1024 * 1024, () =>
            {
                var deserializer = new JsonDeserializer();
                Assert.True(deserializer.TryDeserialize(NestedArrays(900), out object _));
                Assert.True(deserializer.TryDeserialize(NestedObjects(900), out Node _));
            });
        }

        [Fact]
        public void Deserialize_SmallStack_FailsWithoutStackOverflow()
        {
            RunWithStack(256 * 1024, () =>
            {
                var settings = new JsonDeserializer.Settings { maxDepth = int.MaxValue, rethrowExceptions = true, logCatchedExceptions = false };
                var deserializer = new JsonDeserializer(settings);
                Assert.Throws<InsufficientExecutionStackException>(() => deserializer.TryDeserialize(NestedArrays(100_000), out object _));
                Assert.Throws<InsufficientExecutionStackException>(() => deserializer.TryDeserialize(NestedObjects(100_000), out Node _));
                Assert.True(deserializer.TryDeserialize(NestedObjects(10), out Node _));
            });
        }

        static void RunWithStack(int stackSize, Action action)
        {
            Exception caught = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception e) { caught = e; }
            }, stackSize);
            thread.Start();
            thread.Join();
            if (caught != null) ExceptionDispatchInfo.Capture(caught).Throw();
        }
    }
}

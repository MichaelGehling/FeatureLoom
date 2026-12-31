using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using FeatureLoom.MessageFlow;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Helpers;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Helpers/README.md.</summary>
public class HelpersGuideTests
{
    class Purchase { public int Attempts; public bool Shipped; }

    [Fact]
    public async Task Statemachine_JobsAndSteps()
    {
        using var testContext = TestHelper.PrepareTestContext();
        CancellationToken cancellationToken = default;

        var orderProcess = new Statemachine<Purchase>(
          ("Paying", async (order, token) => { await Task.Delay(1, token); return ++order.Attempts < 2 ? "Paying" : "Shipping"; }),
          ("Shipping", async (order, token) => { await Task.Delay(1, token); order.Shipped = true; return ""; }));

        var job = orderProcess.CreateAndStartJob(new Purchase(), cancellationToken);
        await job;
        Assert.Equal(ExecutionState.Finished, job.ExecutionState);
        Assert.Null(job.Exception);
        Assert.True(job.Context.Shipped);
        Assert.Equal(2, job.Context.Attempts);

        job = orderProcess.CreateJob(new Purchase());
        var updates = new List<string>();
        job.UpdateSource.ProcessMessage<IStatemachineJob>(j => updates.Add($"{j.ExecutionState}: {j.CurrentStateName}"));

        orderProcess.ExecuteNextState(job);
        await job;
        Assert.Equal(ExecutionState.Paused, job.ExecutionState);
        Assert.Equal("Paying", job.CurrentStateName);
        orderProcess.ContinueJob(job);
        await job;
        Assert.Equal(ExecutionState.Finished, job.ExecutionState);
        Assert.Equal(new[] { "Executing: Paying", "Executing: Paying", "Paused: Paying", "Executing: Paying", "Executing: Shipping", "Finished: " }, updates);
    }

    [Fact]
    public void QuickTour()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var args = new ArgsHelper("-name=Teddy -retries=3 verbose");
        Assert.True(args.TryGetFirstByKey<int>("retries", out var retries));
        Assert.Equal(3, retries);

        var pool = new Pool<StringBuilder>(() => new StringBuilder(), sb => sb.Clear());
        var sb = pool.Take();
        sb.Append("x");
        pool.Return(sb);
        Assert.Same(sb, pool.Take());
        Assert.Equal(0, sb.Length);

        int counter = 0;
        var undoRedo = new UndoRedo();
        undoRedo.DoWithUndo(() => counter++, () => counter--, "Increment counter");
        Assert.Equal(1, counter);
        undoRedo.PerformUndo();
        Assert.Equal(0, counter);
    }

    [Fact]
    public void ArgsHelper_BulletAndAssignment()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var args = new ArgsHelper("/mode:fast /retry:3 input.txt", bullet: '/', assignment: ':');
        Assert.True(args.TryGetFirstByKey<int>("retry", out var retryCount));
        Assert.Equal(3, retryCount);
        Assert.Equal("fast", args.GetFirstByKey("mode"));
        Assert.True(args.HasKey("mode"));

        var args2 = new ArgsHelper(new[] { "-name=Teddy", "-tags", "blue", "green" });
        IEnumerable<string> tags = args2.GetAllAfterKey("tags");
        Assert.Equal(new[] { "blue", "green" }, tags);

        var quoted = new ArgsHelper("-path=\"C:\\My Files\"\\sub");
        Assert.Equal("C:\\My Files\\sub", quoted.GetFirstByKey("path"));

        var bulletValue = new ArgsHelper("-offset -5");
        Assert.True(bulletValue.HasKey("offset"));
        Assert.True(bulletValue.HasKey("5"));
        var assigned = new ArgsHelper("-offset=-5");
        Assert.True(assigned.TryGetFirstByKey<int>("offset", out int offset));
        Assert.Equal(-5, offset);
    }

    [Fact]
    public void AtomicFile_Write()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string dir = Path.Combine(Path.GetTempPath(), "HelpersGuideTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            byte[] data = { 1, 2, 3 };
            static void WriteRows(Stream stream)
            {
                byte[] rows = Encoding.UTF8.GetBytes("a;b\n1;2\n");
                stream.Write(rows, 0, rows.Length);
            }

            AtomicFile.Write(Path.Combine(dir, "settings.bin"), data);
            AtomicFile.Write(Path.Combine(dir, "export.csv"), stream => WriteRows(stream), flushToDisk: false);

            Assert.Equal(data, File.ReadAllBytes(Path.Combine(dir, "settings.bin")));
            Assert.Equal("a;b\n1;2\n", File.ReadAllText(Path.Combine(dir, "export.csv")));
            // No temp files are left behind.
            Assert.Equal(2, Directory.GetFiles(dir).Length);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void FileRetry_Run()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string dir = Path.Combine(Path.GetTempPath(), "HelpersGuideTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "data.bin");
            File.WriteAllBytes(path, new byte[] { 42 });

            using (var stream = FileRetry.Run(() => new FileStream(path, FileMode.Open, FileAccess.ReadWrite)))
            {
                Assert.Equal(42, stream.ReadByte());
            }

            Assert.False(FileRetry.IsTransient(new FileNotFoundException()));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DiskSpace_TryGetAvailableFreeSpace()
    {
        using var testContext = TestHelper.PrepareTestContext();

        bool lowSpace = false;
        if (DiskSpace.TryGetAvailableFreeSpace("logs/archive", out long freeBytes) && freeBytes < 100 * 1024 * 1024)
        {
            // less than 100 MB left: clean up before writing
            lowSpace = true;
        }

        // The path does not exist, so it is resolved to its nearest existing parent folder.
        Assert.True(DiskSpace.TryGetAvailableFreeSpace("logs/archive", out long bytes));
        Assert.True(bytes > 0);
        Assert.Equal(freeBytes < 100 * 1024 * 1024, lowSpace);
    }

    [Fact]
    public void Box_AndIBox()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Box<string> box = "hello";
        bool isHello = box == "hello";
        Assert.True(isHello);
        box.Clear();
        Assert.Null(box.value);

        IBox untyped = new Box<int>(42);
        int value = untyped.GetValue<int>();
        Assert.Equal(42, value);
        untyped.SetValue(7);
        Assert.Equal(7, untyped.GetValue<int>());

        // Reuse one instance across iterations to reduce allocations.
        var reusable = new Box<byte[]>();
        for (int i = 0; i < 1000; i++)
        {
            reusable.value = new byte[256];
            reusable.Clear();
        }
        Assert.Null(reusable.value);

        // Optional: pool Box<T> objects if many holders are needed concurrently.
        var boxPool = new Pool<Box<byte[]>>(() => new Box<byte[]>(), b => b.Clear(), maxSize: 256);
        var pooled = boxPool.Take();
        pooled.value = new byte[512];
        boxPool.Return(pooled);
        Assert.Null(pooled.value);
        Assert.Same(pooled, boxPool.Take());
    }

    [Fact]
    public void CollectionCaster_AndExtension()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            var caster = new CollectionCaster();
            object[] values = { 1, 2, 3 };
            Assert.True(caster.TryCastAllElementsToArray(values, typeof(int), out var typedArray));
            Assert.Equal(new[] { 1, 2, 3 }, Assert.IsType<int[]>(typedArray));
        }
        {
            var caster = new CollectionCaster();
            IEnumerable values = new object[] { 1, 2, 3 };
            Assert.True(caster.TryCastAllElementsToList<int>(values, out var list, skipCheck: true));
            Assert.Equal(new List<int> { 1, 2, 3 }, list);
        }
        {
            IEnumerable values = new object[] { "a", "b" };
            Assert.True(values.TryCastAllElementsToList<string>(out var list));
            Assert.Equal(new List<string> { "a", "b" }, list);
        }
    }

    [Fact]
    public void CommonTypeFinder_GetCommonType()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            IEnumerable values = new object[] { "x", "y" };
            Type common = CommonTypeFinder.GetCommonType(values);
            Assert.Equal(typeof(string), common);
        }
        {
            IEnumerable values = new object[] { new ArgumentException(), new InvalidOperationException() };
            Type common = CommonTypeFinder.GetCommonType(values);
            Assert.Equal(typeof(SystemException), common);
        }
        {
            IEnumerable values = new object[] { new List<int>(), new HashSet<int>() };
            Type common = CommonTypeFinder.GetCommonType(values);
            Assert.True(common.IsInterface);
            Assert.True(common.IsAssignableFrom(typeof(List<int>)) && common.IsAssignableFrom(typeof(HashSet<int>)));
        }
        {
            Type common = CommonTypeFinder.GetCommonBaseType(typeof(List<int>), typeof(HashSet<int>));
            Assert.True(common.IsInterface);
            Assert.True(common.IsAssignableFrom(typeof(List<int>)) && common.IsAssignableFrom(typeof(HashSet<int>)));
        }
        {
            IEnumerable values = new object[] { 1, "two", new List<int>() };
            Type common = CommonTypeFinder.GetCommonType(values);
            Assert.Equal(typeof(object), common);
        }
        {
            Type common = CommonTypeFinder.GetCommonBaseType(typeof(int), typeof(long));
            Assert.True(common.IsInterface);
            Assert.True(common.IsAssignableFrom(typeof(int)) && common.IsAssignableFrom(typeof(long)));
        }
    }

    [Fact]
    public void Crc32_AndCrc32C()
    {
        using var testContext = TestHelper.PrepareTestContext();

        byte[] data = Encoding.ASCII.GetBytes("123456789");
        uint crc = Crc32.Compute(data);
        Assert.Equal(0xCBF43926u, crc);
        uint crcC = Crc32C.Compute(data);
        Assert.Equal(0xE3069283u, crcC);

        // Incremental: the same result over two parts.
        uint part = Crc32C.Compute(data, 0, 4);
        uint whole = Crc32C.Compute(data, 4, 5, part);
        Assert.Equal(crcC, whole);
    }

    // Deeply nested graph with collections + shared references.
    sealed class Address
    {
        public string City { get; set; }
    }

    sealed class OrderLine
    {
        public string Sku { get; set; }
        public int Quantity { get; set; }
    }

    sealed class Order
    {
        public List<OrderLine> Lines { get; set; } = new();
        public Address ShippingAddress { get; set; }
    }

    sealed class Customer
    {
        public string Name { get; set; }
        public Address PrimaryAddress { get; set; }
        public List<Order> Orders { get; set; } = new();
    }

    [Fact]
    public void DeepCloner_GraphAndSettings()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var sharedAddress = new Address { City = "Berlin" };
        var source = new Customer
        {
            Name = "Teddy",
            PrimaryAddress = sharedAddress,
            Orders =
            {
                new Order
                {
                    ShippingAddress = sharedAddress,
                    Lines = { new OrderLine { Sku = "ABC-1", Quantity = 2 } }
                }
            }
        };

        {
            bool ok = DeepCloner.TryClone(source, out Customer clone);
            Assert.True(ok);

            // New root and nested objects are cloned...
            bool deepCloned = !ReferenceEquals(source, clone)
                && !ReferenceEquals(source.Orders[0], clone.Orders[0]);
            Assert.True(deepCloned);

            // ...and shared references inside the graph are preserved in the clone.
            bool sharedReferencePreserved = ReferenceEquals(
                clone.PrimaryAddress,
                clone.Orders[0].ShippingAddress);
            Assert.True(sharedReferencePreserved);

            Assert.NotSame(sharedAddress, clone.PrimaryAddress);
            Assert.Equal("Berlin", clone.PrimaryAddress.City);
            Assert.Equal("ABC-1", clone.Orders[0].Lines[0].Sku);
            Assert.Equal(2, clone.Orders[0].Lines[0].Quantity);
        }
        {
            // Meaningful non-default policy configuration.
            var settings = DeepCloner.Settings.Default
              .WithDelegateHandling(DeepCloner.DelegateCloneHandling.CopyReference)
              .WithTaskHandling(DeepCloner.TaskCloneHandling.CloneCompletedResult);

            bool ok = DeepCloner.TryClone(source, out Customer clone, in settings);
            Assert.True(ok);
            Assert.NotSame(source, clone);
            Assert.Equal("Teddy", clone.Name);
        }
        {
            // Direct overload for explicit policy selection.
            bool ok = DeepCloner.TryClone(
              source,
              out Customer clone,
              delegateHandling: DeepCloner.DelegateCloneHandling.RebindKnownTargetsAfterClone,
              taskHandling: DeepCloner.TaskCloneHandling.CopyReference);
            Assert.True(ok);
            Assert.NotSame(source, clone);
            Assert.Equal("Teddy", clone.Name);
        }
    }

    sealed class PersonAddress
    {
        public string City { get; set; }
    }

    sealed class Person
    {
        public string Name { get; set; }
        public PersonAddress Address { get; set; }
    }

    [Fact]
    public void DeepComparer_AreEqual()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            bool same = DeepComparer.AreEqual(new[] { 1, 2 }, new[] { 1, 2 });
            Assert.True(same);
        }
        {
            var left = new Person
            {
                Name = "Teddy",
                Address = new PersonAddress { City = "Berlin" }
            };

            var right = new Person
            {
                Name = "Teddy",
                Address = new PersonAddress { City = "Berlin" }
            };

            bool same = DeepComparer.AreEqual(left, right);
            Assert.True(same);

            right.Address.City = "Hamburg";
            Assert.False(DeepComparer.AreEqual(left, right));
            Assert.False(left.EqualsDeep(right));
        }
    }

    [Fact]
    public void DelegateEqualityComparer_FromDelegates()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var comparer = new DelegateEqualityComparer<string>((a, b) => a?.Length == b?.Length, s => s?.Length ?? 0);
        Assert.True(comparer.Equals("ab", "cd"));
        Assert.False(comparer.Equals("ab", "cde"));
        Assert.Equal(comparer.GetHashCode("ab"), comparer.GetHashCode("cd"));
    }

    [Fact]
    public void EncodableStringWriter_Encoding()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var writer = new EncodableStringWriter(Encoding.UTF8);
        writer.Write("payload");
        Assert.Equal("payload", writer.ToString());
        Assert.Same(Encoding.UTF8, writer.Encoding);
    }

    [Fact]
    public void EnumHelper_NameAndParse()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string name = EnumHelper<DayOfWeek>.ToName(DayOfWeek.Friday);
        Assert.Equal("Friday", name);

        bool ok = EnumHelper.TryFromString("Friday", out DayOfWeek value);
        Assert.True(ok);
        Assert.Equal(DayOfWeek.Friday, value);

        Assert.Equal("42", EnumHelper<DayOfWeek>.ToName((DayOfWeek)42));
        Assert.False(EnumHelper<DayOfWeek>.TryFromInt(42, out _));
    }

    [Fact]
    public void EnumHelper_Flags()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var access = FileAccess.Read.WithFlags(FileAccess.Write);
        bool canWrite = access.HasAllFlags(FileAccess.Write);
        string text = EnumHelper.ToName(FileShare.Read | FileShare.Delete);

        Assert.Equal(FileAccess.ReadWrite, access);
        Assert.True(canWrite);
        Assert.Equal("Read, Delete", text);
    }

    [Fact]
    public void LazyValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            var lazy = new LazyFactoryValue<StringBuilder>(() => new StringBuilder(), threadSafe: true);
            Assert.False(lazy.Exists);
            StringBuilder sb = lazy.Obj;
            Assert.NotNull(sb);
            Assert.True(lazy.Exists);
            Assert.Same(sb, lazy.Obj);
        }
        {
            var lazy = new LazyFactoryValue<StringBuilder>(
              () => new StringBuilder(),
              threadSafe: false,
              clearFactoryAfterConstruction: false);
            Assert.False(lazy.ThreadSafe);
            Assert.False(lazy.ClearFactoryAfterConstruction);
            Assert.NotNull(lazy.Obj);
        }
        {
            LazyUnsafeValue<List<int>> lazy = default;
            Assert.False(lazy.Exists);
            lazy.Obj.Add(1);
            Assert.Equal(new[] { 1 }, lazy.Obj);
        }
        {
            LazyValue<List<int>> lazy = default;
            int count = lazy.Obj.Count;
            Assert.Equal(0, count);
            Assert.True(lazy.Exists);
        }
    }

    [Fact]
    public void LittleEndian_ReadWrite()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new byte[8];
        LittleEndian.WriteUInt32(buffer, 0, 0x04030201);
        LittleEndian.Write(buffer, 4, 0x070605, size: 3);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 0 }, buffer);
        ulong value = LittleEndian.Read(buffer, 4, size: 3);
        Assert.Equal(0x070605ul, value);
    }

    [Fact]
    public void PatternExtractor_TryExtract()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // Both pattern and source are strings here; they are converted implicitly.
        var extractor = new PatternExtractor("id={0};name={1}");
        bool ok = extractor.TryExtract("id=7;name=Alex", out int id, out string name);
        Assert.True(ok);
        Assert.Equal(7, id);
        Assert.Equal("Alex", name);
    }

    [Fact]
    public void Pool_TakeAndReturn()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            var pool = new Pool<StringBuilder>(() => new StringBuilder(), sb => sb.Clear(), maxSize: 200);
            var sb = pool.Take();
            sb.Append("used");
            pool.Return(sb);
            Assert.Equal(1, pool.Count);
            Assert.Equal(0, sb.Length);
        }
        {
            var pool = new Pool<byte[]>(
              create: () => new byte[4096],
              reset: null,
              maxSize: 32,
              threadSafe: false);
            var bytes = pool.Take();
            Assert.Equal(4096, bytes.Length);
            pool.Return(bytes);
            Assert.Same(bytes, pool.Take());
        }
    }

    [Fact]
    public void RandomGenerator_Values()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            RandomGenerator.Reset(1234);
            int value = RandomGenerator.Int32(10, 20);
            Guid id = RandomGenerator.GUID(crypto: true);
            Assert.InRange(value, 10, 20);
            Assert.NotEqual(Guid.Empty, id);

            RandomGenerator.Reset(1234);
            Assert.Equal(value, RandomGenerator.Int32(10, 20));
        }
        {
            double sample = RandomGenerator.Double();
            byte[] bytes = RandomGenerator.Bytes(length: 32, crypto: true);
            string token = RandomGenerator.String(length: 12, crypto: false, allowedChars: "ABC123");
            Assert.InRange(sample, 0.0, 1.0);
            Assert.Equal(32, bytes.Length);
            Assert.Equal(12, token.Length);
            Assert.All(token, c => Assert.Contains(c, "ABC123"));
        }
    }

#if !CORE_NETSTANDARD2_0
    [Fact]
    public void ReadOnlyMemoryStream_Read()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var data = new byte[] { 1, 2, 3 };
        using var stream = new ReadOnlyMemoryStream(data);
        int first = stream.ReadByte();
        Assert.Equal(1, first);
        Assert.Equal(3, stream.Length);
        Assert.Equal(1, stream.Position);
        stream.Seek(0, SeekOrigin.Begin);
        Assert.Equal(1, stream.ReadByte());
    }
#endif

    [Fact]
    public void SharedPool_TakeAndReturn()
    {
        using var testContext = TestHelper.PrepareTestContext();

        SharedPool<StringBuilder>.TryInit(() => new StringBuilder(), sb => sb.Clear());
        var sb = SharedPool<StringBuilder>.Take();
        sb.Append("x");
        SharedPool<StringBuilder>.Return(sb);
        Assert.Equal(0, sb.Length);
        Assert.True(SharedPool<StringBuilder>.IsInitialized);

        // Already initialized: the first initialization wins.
        Assert.False(SharedPool<StringBuilder>.TryInit(
          onCreate: () => new StringBuilder(256),
          onReset: sb => sb.Clear(),
          onDiscard: null,
          globalCapacity: 5000,
          localCapacity: 100,
          fetchOnEmpty: 80,
          keepOnFull: 20));
    }

    [Fact]
    public void SlicedBuffer_GetResizeFree()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            var buffer = new SlicedBuffer<byte>(capacity: 128, threadSafe: true);
            var slice = buffer.GetSlice(16);
            Assert.Equal(16, slice.Count);
            buffer.FreeSlice(ref slice);
            Assert.Equal(0, slice.Count);
        }
        {
            var buffer = new SlicedBuffer<char>(
              capacity: 1024,
              maxCapacity: 8192,
              minSlicesPerBuffer: 8,
              growSliceLimit: true,
              threadSafe: false);

            var slice = buffer.GetSlice(64);
            buffer.ResizeSlice(ref slice, 96);
            Assert.Equal(96, slice.Count);
        }
    }

    [Fact]
    public void SwapHelper_Swap()
    {
        using var testContext = TestHelper.PrepareTestContext();

        int a = 1;
        int b = 2;
        SwapHelper.Swap(ref a, ref b);
        Assert.Equal(2, a);
        Assert.Equal(1, b);
    }

    [Fact]
    public void TestHelper_ContextAndPorts()
    {
        // PrepareTestContext(disconnectLoggers: false, useMemoryStorage: false) and PortPoolService.Initialize
        // are not run here: they would change global logging/storage state and the global port pool.
        {
            using var ctx = TestHelper.PrepareTestContext(disconnectLoggers: true, useMemoryStorage: true);
            bool hasError = TestHelper.HasAnyLogError(ctx);
            Assert.False(hasError);
        }
        {
            using var ctx = TestHelper.PrepareTestContext();
            int port = ctx.BorrowPort();
            Assert.Contains(port, ctx.borrowedPorts);
        }
    }

    [Fact]
    public void ThreadSafeHelper_ReplaceObject()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string state = "v1";
        ThreadSafeHelper.ReplaceObject(ref state, old => old + ".next");
        Assert.Equal("v1.next", state);
    }

    [Fact]
    public async Task TryHelper_TryAndTryAsync()
    {
        using var testContext = TestHelper.PrepareTestContext();

        bool ok = ((Func<int>)(() => int.Parse("42"))).Try(out int result);
        Assert.True(ok);
        Assert.Equal(42, result);

        Func<Task<int>> loadAsync = async () => await Task.FromResult(42);
        var (success, value, ex) = await loadAsync.TryAsyncWithException();
        Assert.True(success);
        Assert.Equal(42, value);
        Assert.Null(ex);
    }

    [Fact]
    public void TypeNameHelper_RoundTrip()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            var helper = TypeNameHelper.Shared;
            string name = helper.GetSimplifiedTypeName(typeof(Dictionary<string, int>));
            Type type = helper.GetTypeFromSimplifiedName(name);
            Assert.Equal(typeof(Dictionary<string, int>), type);
        }
        {
            var helper = new TypeNameHelper(threadSafe: false);
            helper.SupplementaryAssemblies.Add("plugins/MyPlugin.dll");
            Assert.Contains("plugins/MyPlugin.dll", helper.SupplementaryAssemblies);
        }
    }

    [Fact]
    public async Task UndoRedo_HistoryAndAsync()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            var undoRedo = new UndoRedo(historyLimit: 100);
            int counter = 0;
            undoRedo.DoWithUndo(() => counter++, () => counter--, "Increment");
            Assert.Equal(1, counter);
            Assert.Equal(1, undoRedo.NumUndos);
        }
        {
            var undoRedo = new UndoRedo();
            int counter = 0;

            undoRedo.DoWithUndo(() => counter += 1, () => counter -= 1, "Add one");
            undoRedo.DoWithUndo(() => counter += 10, () => counter -= 10, "Add ten");

            // Descriptions are ordered from newest to oldest.
            IEnumerable<string> undoSteps = undoRedo.UndoDescriptions;
            Assert.Equal(new[] { "Add ten", "Add one" }, undoSteps);
        }
        {
            var undoRedo = new UndoRedo(historyLimit: 0); // unlimited
            await undoRedo.DoWithUndoAsync(
              doAction: async () => await Task.Delay(1),
              undoAction: async () => await Task.Delay(1),
              description: "Async step");
            Assert.Equal(new[] { "Async step" }, undoRedo.UndoDescriptions);
        }
        {
            var undoRedo = new UndoRedo();
            int counter = 0;

            undoRedo.DoWithUndo(() => counter += 1, () => counter -= 1, "Add one");
            undoRedo.DoWithUndo(() => counter += 10, () => counter -= 10, "Add ten");
            Assert.Equal(11, counter);

            undoRedo.PerformUndo();
            Assert.Equal(1, counter);
            Assert.Contains("Add ten", undoRedo.RedoDescriptions);

            undoRedo.PerformRedo();
            Assert.Equal(11, counter);
        }
    }

    [Fact]
    public void Utf8Converter_EncodeDecode()
    {
        using var testContext = TestHelper.PrepareTestContext();

        {
            ByteSegment bytes = "hello".EncodeToUtf8();
            string text = bytes.DecodeUtf8ToString();
            Utf8Converter.ReturnBytesToPool(ref bytes);
            Assert.Equal("hello", text);
            Assert.True(bytes.IsEmptyOrInvalid);
        }
        {
            var charBuffer = new SlicedBuffer<char>(512, threadSafe: true);
            ByteSegment bytes = "world".EncodeToUtf8();
            ArraySegment<char> chars = bytes.DecodeUtf8ToChars(stringBuilder: null, slicedBuffer: charBuffer);
            Utf8Converter.ReturnBytesToPool(ref bytes);
            Assert.Equal("world", new string(chars.Array, chars.Offset, chars.Count));
        }
    }

    [Fact]
    public void Utf8Format_UtcTimestamp()
    {
        using var testContext = TestHelper.PrepareTestContext();

        DateTime before = DateTime.UtcNow;
        var buffer = new byte[Utf8Format.UtcTimestampSize];
        Utf8Format.WriteUtcTimestamp(buffer, 0, DateTime.UtcNow);
        bool valid = Utf8Format.TryReadUtcTimestamp(buffer, 0, out DateTime timestamp);
        Assert.True(valid);
        Assert.Equal(DateTimeKind.Utc, timestamp.Kind);
        Assert.InRange(timestamp, before, DateTime.UtcNow);
    }

    [Fact]
    public void ValueWrapper_NonGenericAccess()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var wrapped = ValueWrapper<int>.Wrap(7);
        try
        {
            IValueWrapper wrapper = wrapped;
            Type wrappedType = wrapper.WrappedType;
            Assert.Equal(typeof(int), wrappedType);
            Assert.True(wrapper.IsValid);
        }
        finally
        {
            wrapped.UnwrapAndDispose();
        }
    }

    [Fact]
    public void ValueWrapper_WrapAndUnwrap()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var wrapped = ValueWrapper<int>.Wrap(42);
        Assert.Equal(typeof(int), wrapped.WrappedType);
        Assert.True(wrapped.IsValid);
        int value = wrapped.UnwrapAndDispose();
        Assert.Equal(42, value);
        Assert.False(wrapped.IsValid);
    }

    [Fact]
    public void VarUInt_WriteAndRead()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var buffer = new byte[VarUInt.MaxSize];
        int written = VarUInt.Write(buffer, 0, 300);
        Assert.Equal(2, written);
        Assert.Equal(new byte[] { 0xAC, 0x02 }, buffer.Take(written));
        int read = VarUInt.TryRead(buffer, 0, written, out ulong value);
        Assert.Equal(2, read);
        Assert.Equal(300ul, value);
        int incomplete = VarUInt.TryRead(buffer, 0, 1, out _);
        Assert.Equal(0, incomplete);
    }
}

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Helpers/README.md that write to the console.</summary>
[Collection(ConsoleRedirectionCollection.Name)]
public class HelpersGuideConsoleTests
{
    static string CaptureOut(Action action)
    {
        var sw = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(sw);
        try
        {
            action();
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return sw.ToString();
    }

    static async Task<string> CaptureOutAsync(Func<Task> action)
    {
        var sw = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(sw);
        try
        {
            await action();
        }
        finally
        {
            Console.SetOut(originalOut);
        }
        return sw.ToString();
    }

    static string[] Lines(string output) => output.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task ConsoleHelper_WriteAndUseLocked()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            ConsoleHelper.WriteLine("Started", ConsoleColor.Green);
            bool hasConsole = ConsoleHelper.CheckHasConsole();
        });
        Assert.Equal(new[] { "Started" }, Lines(output));

        output = await CaptureOutAsync(async () =>
        {
            // Useful when multiple async tasks write to console: keeps this block atomic
            // and ensures temporary foreground/background colors are applied consistently.
            await ConsoleHelper.UseLockedAsync(
              async () =>
              {
                  await Console.Out.WriteLineAsync("Starting async step...");
                  await Console.Out.WriteLineAsync("Finished async step.");
              },
              foreGroundColor: ConsoleColor.Yellow,
              backGroundColor: ConsoleColor.DarkBlue);
        });
        Assert.Equal(new[] { "Starting async step...", "Finished async step." }, Lines(output));
    }

    [Fact]
    public void UndoRedo_Transaction()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var undoRedo = new UndoRedo();
        string output = CaptureOut(() =>
        {
            using (undoRedo.StartTransaction("Batch edit"))
            {
                undoRedo.AddUndo(() => Console.WriteLine("undo item 1"));
                undoRedo.AddUndo(() => Console.WriteLine("undo item 2"));
            }
        });
        Assert.Equal("", output);
        Assert.Equal(new[] { "Batch edit" }, undoRedo.UndoDescriptions);

        output = CaptureOut(() => undoRedo.PerformUndo());
        string[] lines = Lines(output);
        Assert.Equal(2, lines.Length);
        Assert.Contains("undo item 1", lines);
        Assert.Contains("undo item 2", lines);
        Assert.Equal(0, undoRedo.NumUndos);
    }

    [Fact]
    public void UsingHelper_BeforeAfter()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            using (UsingHelper.Do(before: () => Console.WriteLine("begin"), after: () => Console.WriteLine("end")))
            {
            }
        });
        Assert.Equal(new[] { "begin", "end" }, Lines(output));
    }

    [Fact]
    public void Pattern_PoolingWithPool()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            var pool = new Pool<StringBuilder>(
                create: () => new StringBuilder(256),
                reset: sb => sb.Clear(),
                maxSize: 100);

            var sb = pool.Take();
            sb.Append("FeatureLoom");
            Console.WriteLine(sb.ToString());

            pool.Return(sb);
        });
        Assert.Equal(new[] { "FeatureLoom" }, Lines(output));
    }

    [Fact]
    public void Pattern_SharedPool()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            SharedPool<StringBuilder>.TryInit(
                onCreate: () => new StringBuilder(128),
                onReset: sb => sb.Clear(),
                globalCapacity: 1000,
                localCapacity: 20,
                fetchOnEmpty: 10,
                keepOnFull: 5);

            var sb = SharedPool<StringBuilder>.Take();
            sb.Append("shared pooled instance");
            Console.WriteLine(sb.Length > 0);
            SharedPool<StringBuilder>.Return(sb);
        });
        Assert.Equal(new[] { "True" }, Lines(output));
    }

    [Fact]
    public void Pattern_LazyInitializationChoices()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            LazyValue<List<int>> threadSafeLazy = default;
            threadSafeLazy.Obj.Add(1);
            threadSafeLazy.Obj.Add(2);
            Console.WriteLine(threadSafeLazy.Obj.Count);

            var factoryLazy = new LazyFactoryValue<string>(() => DateTime.UtcNow.ToString("O"), threadSafe: true);
            Console.WriteLine(factoryLazy.Exists); // False before first access
            Console.WriteLine(factoryLazy.Obj.Length > 0);
            Console.WriteLine(factoryLazy.Exists); // True after first access
        });
        Assert.Equal(new[] { "2", "False", "True", "True" }, Lines(output));
    }

    [Fact]
    public void Pattern_UndoRedoWorkflow()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            var service = new UndoRedo();
            int counter = 0;

            service.DoWithUndo(
                doAction: () => counter += 5,
                undoAction: () => counter -= 5,
                description: "Add five");

            Console.WriteLine($"After do: {counter}");

            service.PerformUndo();
            Console.WriteLine($"After undo: {counter}");

            service.PerformRedo();
            Console.WriteLine($"After redo: {counter}");
        });
        Assert.Equal(new[] { "After do: 5", "After undo: 0", "After redo: 5" }, Lines(output));
    }

    [Fact]
    public void Pattern_TypeNameHelperRoundTrip()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            var helper = TypeNameHelper.Shared;

            Type original = typeof(Dictionary<string, int[]>);
            string simplified = helper.GetSimplifiedTypeName(original);
            Type resolved = helper.GetTypeFromSimplifiedName(simplified);

            Console.WriteLine(simplified);
            Console.WriteLine(resolved == original);
        });
        Assert.Equal(new[] { "System.Collections.Generic.Dictionary<System.String, System.Int32[]>", "True" }, Lines(output));
    }

    [Fact]
    public void Pattern_TryHelper()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            bool ok = ((Action)(() =>
            {
                // Work that might throw
            })).Try();

            var parseOk = ((Func<int>)(() => int.Parse("123"))).Try(out int value);

            Console.WriteLine($"Action={ok}, Parse={parseOk}, Value={value}");
        });
        Assert.Equal(new[] { "Action=True, Parse=True, Value=123" }, Lines(output));
    }

    [Fact]
    public void Pattern_Utf8EncodeDecode()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            ByteSegment bytes = "hello ünicode".EncodeToUtf8();
            string text = bytes.DecodeUtf8ToString();
            Utf8Converter.ReturnBytesToPool(ref bytes);

            Console.WriteLine(text);
        });
        Assert.Equal(new[] { "hello ünicode" }, Lines(output));
    }

    [Fact]
    public void Pattern_UsingHelperScope()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string output = CaptureOut(() =>
        {
            bool entered = false;
            bool left = false;

            using (UsingHelper.Do(
                before: () => entered = true,
                after: () => left = true))
            {
                Console.WriteLine($"Inside scope: {entered}");
            }

            Console.WriteLine($"After scope: {left}");
        });
        Assert.Equal(new[] { "Inside scope: True", "After scope: True" }, Lines(output));
    }
}

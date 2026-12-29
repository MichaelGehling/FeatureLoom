using FeatureLoom.DependencyInversion;
using FeatureLoom.Helpers;
using FeatureLoom.Scheduling;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Collections;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Collections/README.md.</summary>
public class CollectionsGuideTests
{
    [Fact]
    public void QuickStart_SegmentsAndLazyList()
    {
        using var testContext = TestHelper.PrepareTestContext();

        TextSegment line = "name=Alice; age=42";
        var parts = new List<string>();
        foreach (TextSegment part in line.Split(';'))
        {
            TextSegment trimmed = part.Trim();
            parts.Add(trimmed.ToString());
        }
        Assert.Equal(new[] { "name=Alice", "age=42" }, parts);

        Assert.False(line.TryExtract("age=", ";", out int age));
        Assert.True(line.TryExtract("name=", ";", out string name));
        Assert.Equal("Alice", name);

        LazyList<int> rarelyUsed = new LazyList<int>();
        Assert.Equal(0, rarelyUsed.Count);
        rarelyUsed.Add(1);
        Assert.Equal(1, rarelyUsed.Count);
    }

    [Fact]
    public void TextAndByteSegments()
    {
        using var testContext = TestHelper.PrepareTestContext();

        TextSegment header = "Content-Length: 1234\r\n";
        TextSegment? value = header.SubSegment(":", "\r\n");
        Assert.Equal(" 1234", value.Value.ToString());
        int length = int.Parse(value.Value.Trim());
        Assert.Equal(1234, length);
        Assert.True(value.Value.Trim().TryToType(out int converted));
        Assert.Equal(1234, converted);
        Assert.True(header.StartsWith("Content-"));

        var counts = new Dictionary<TextSegment, int>();
        foreach (TextSegment word in new TextSegment("a b a").Split(' ', skipEmpty: true))
        {
            counts[word] = counts.TryGetValue(word, out int c) ? c + 1 : 1;
        }
        Assert.Equal(2, counts["a"]);

        ByteSegment data = new ByteSegment(new byte[] { 1, 2, 0, 3, 4 });
        var chunkSizes = new List<int>();
        foreach (ByteSegment chunk in data.Split(0)) chunkSizes.Add(chunk.Count);
        Assert.Equal(new[] { 2, 2 }, chunkSizes);
        Assert.True(data.TryFindIndex(new ByteSegment(new byte[] { 3, 4 }), out int index));
        Assert.Equal(3, index);
        ByteSegment text = new ByteSegment("abc");
        Assert.Equal("abc", text.ToString());
        ByteSegment detached = data.SubSegment(1, 2).CropArray(forceCopy: false);
        Assert.Equal(new byte[] { 2, 0 }, detached.AsArraySegment.Array);
    }

    class Node
    {
        public LazyList<Node> children;
        public LazyDictionary<string, string> tags;
    }

    [Fact]
    public void LazyCollections()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var node = new Node();
        Assert.Equal(0, node.children.Count);
        node.tags["color"] = "red";
        Assert.Equal("red", node.tags["color"]);
        List<Node> list = node.children;
        Assert.Empty(list);

        var set = new LazyHashSet<int>();
        Assert.True(set.IsSubsetOf(new[] { 1 }));
        set.UnionWith(new[] { 1, 2 });
        Assert.Equal(2, set.Count);
    }

    [Fact]
    public void StringCaches()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var cache = new StringInternCache(hashSizeInBits: 10, maxStringLength: 64);
        string a = cache.Intern("status");
#if !CORE_NETSTANDARD2_0
        string b = cache.Intern("status".AsSpan());
#else
        string b = cache.Intern(new string("status".ToCharArray()));
#endif
        Assert.True(ReferenceEquals(a, b));
        string viaSegment = new TextSegment("x=status", 2).ToStringCached(cache);
        Assert.Same(a, viaSegment);

        var utf8Cache = new Utf8StringCache(hashSizeInBits: 8, maxStringLength: 32);
        string key = utf8Cache.GetOrCreate(new ByteSegment("propertyName"));
        Assert.Equal("propertyName", key);
        Assert.Same(key, utf8Cache.GetOrCreate(new ByteSegment("propertyName")));
    }

    [Fact]
    public void InMemoryCache_SizeLimitedWithScheduler()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var settings = new InMemoryCache<string, byte[]>.CacheSettings { targetCacheSizeInByte = 10_000_000 };
        var cache = new InMemoryCache<string, byte[]>(bytes => bytes.Length, settings);
        Service<SchedulerService>.Instance.AddSchedule(cache);

        cache.Add("logo", new byte[100], priorityFactor: 2);
        Assert.True(cache.TryGet("logo", out byte[] image));
        Assert.Equal(100, image.Length);
        cache.Remove("logo");
        Assert.False(cache.Contains("logo"));
    }

    [Fact]
    public async Task CircularLogBuffer_ReadFromIdAndWait()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var log = new CircularLogBuffer<string>(bufferSize: 1000);
        long id = log.Add("started");
        Assert.Equal(0, id);

        long nextId = 0;
        string[] newEntries = log.GetAllAvailable(nextId, out long firstId, out long endId);
        Assert.Equal(new[] { "started" }, newEntries);
        Assert.Equal(0, firstId);
        if (newEntries.Length > 0) nextId = endId;
        Assert.Equal(1, nextId);

        Task waitForNext = log.WaitForIdAsync(nextId);
        Assert.False(waitForNext.IsCompleted);
        log.Add("next");
        Assert.Same(waitForNext, await Task.WhenAny(waitForNext, Task.Delay(5000)));
        Assert.Equal("next", log.GetLatest());
    }

    class Job
    {
        public Job(string name, int priority) { Name = name; Priority = priority; }
        public string Name { get; }
        public int Priority { get; }
    }

    [Fact]
    public void PriorityQueue_HighestFirstAndFifoForEqualPriorities()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var jobs = new PriorityQueue<Job>(Comparer<Job>.Create((x, y) => x.Priority.CompareTo(y.Priority)));
        jobs.Enqueue(new Job("backup", 1));
        jobs.Enqueue(new Job("alert", 9));
        Job next = jobs.Dequeue(highest: true);
        Assert.Equal("alert", next.Name);
        Assert.True(jobs.TryDequeue(out Job remaining, highest: true));
        Assert.Equal("backup", remaining.Name);

        jobs.Enqueue(new Job("first", 5));
        jobs.Enqueue(new Job("second", 5));
        jobs.Enqueue(new Job("third", 5));
        Assert.Equal("first", jobs.Dequeue(highest: true).Name);
        Assert.Equal("third", jobs.Dequeue(highest: false).Name);
    }

    [Fact]
    public void BulkResults()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string[] files = { "a.txt", "broken.txt", "b.txt" };
        Func<string, bool> tryImport = f => !f.StartsWith("broken");

        var result = new BulkResult<string>();
        foreach (string file in files)
        {
            if (tryImport(file)) result.AddSuccess(file, "imported");
            else result.AddError(file, f => $"could not import {f}");
        }

        Assert.True(result.Failed());
        Assert.False(result.Succeeded());
        Assert.Equal(new[] { "broken.txt" }, result.GetResultValues(ignoreSuccesses: true, ignoreErrors: false));
        Assert.Equal("could not import broken.txt", string.Join(", ", result.ErrorDescriptions));
    }

    [Fact]
    public void OtherHelpers()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using (var builder = new ArraySegmentBuilder<byte>())
        {
            builder.Append(new ArraySegment<byte>(new byte[] { 1, 2 }));
            ArraySegment<byte> combined = builder.Append(new ArraySegment<byte>(new byte[] { 3 }));
            Assert.Equal(new byte[] { 1, 2, 3 }, combined.ToArray());
        }

        ICollection<int> numbers = new EnumerableAsCollection<int>(Enumerable.Range(1, 3));
        Assert.Equal(3, numbers.Count);
    }
}

using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Extensions;

/// <summary>Compiles and runs the snippets of FeatureLoom.Core/Extensions/README.md.</summary>
public class ExtensionsGuideTests
{
    [Fact]
    public void QuickStart()
    {
        using var testContext = TestHelper.PrepareTestContext();

        bool parsed = "x=12, y=34".TryExtract("x={x}, y={y}", out int x, out int y);
        string path = "logs".AddToPath("2024", '/');
        bool isReport = "report_2024.txt".MatchesWildcardPattern("report_*.txt");
        int[] values = new[] { 1, 2 }.AddToCopy(3);
        int percent = 150.Clamp(0, 100);

        Assert.True(parsed);
        Assert.Equal(12, x);
        Assert.Equal(34, y);
        Assert.Equal("logs/2024", path);
        Assert.True(isReport);
        Assert.Equal(new[] { 1, 2, 3 }, values);
        Assert.Equal(100, percent);
    }

    [Fact]
    public void Strings_ExtractReplaceInsert()
    {
        using var testContext = TestHelper.PrepareTestContext();

        "<b>bold</b>".TryExtract("<b>", "</b>", out string inner);
        string replaced = "a[b]c".ReplaceBetween("[", "]", "x");
        string inserted = "Hello World".InsertBefore("World", "dear ");
        string trimmed = "AbcAbcXyz".TrimStart("Abc");
        string fileName = "a/b".MakeValidFilename();
        string last = "logs/2024/app.log".GetLastPathElement('/');

        Assert.Equal("bold", inner);
        Assert.Equal("a[x]c", replaced);
        Assert.Equal("Hello dear World", inserted);
        Assert.Equal("Xyz", trimmed);
        Assert.Equal("a_b", fileName);
        Assert.Equal("app.log", last);
    }

    [Fact]
    public void Strings_Wildcards()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True("app.log".MatchesWildcardPattern("*.log"));
        Assert.True("v1.2".MatchesWildcardPattern("v?.?"));
        Assert.False("APP.LOG".MatchesWildcardPattern("*.log"));
        Assert.True("APP.LOG".MatchesWildcardPattern("*.log", ignoreCase: true));
    }

    [Fact]
    public void Strings_BuildWithStringBuilder()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string name = "Bob";
        int count = 3;

        string message = StringBuilder.BuildString($"Hello {name}, you have {count} messages");
        string status = StringBuilder.BuildCachedString($"state={count}");

        Assert.Equal("Hello Bob, you have 3 messages", message);
        Assert.Equal("state=3", status);
    }

    [Fact]
    public async Task Collections_NullHandlingAndCopies()
    {
        using var testContext = TestHelper.PrepareTestContext();

        string[] names = null;
        int count = 0;
        foreach (var n in names.EmptyIfNull()) count++;

        int[] subscribers = new[] { 1, 2, 3 };
        subscribers = subscribers.RemoveFromCopy(2);

        var items = new List<int> { 1, 5, 7 };
        bool found = items.TryFindFirst(i => i > 4, out int firstLarge);

        int sum = 0;
        await items.ForeachAsync<int, List<int>>(async i => { await Task.Yield(); sum += i; });

        Assert.Equal(0, count);
        Assert.Equal(new[] { 1, 3 }, subscribers);
        Assert.True(found);
        Assert.Equal(5, firstLarge);
        Assert.Equal(13, sum);
    }

    [Fact]
    public void Collections_Dictionaries()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var lengths = new Dictionary<string, int>();
        string word = "feature";
        int length = lengths.GetOrCreate(word, w => w.Length, word);
        int same = lengths.GetOrAdd(word, 0);

        Assert.Equal(7, length);
        Assert.Equal(7, same);
    }

    [Fact]
    public async Task BytesAndStreams()
    {
        using var testContext = TestHelper.PrepareTestContext();

        byte[] data = new byte[] { 1, 2, 3 }.Combine(new byte[] { 4, 5 });
        int pos = data.FindPatternPos(new byte[] { 3, 4 });
        var segment = new ArraySegment<byte>(data).Slice(1, 2);
        string text = Encoding.UTF8.GetBytes("hello").GetString();

        using Stream stream = "hello stream".ToStream();
        string read = stream.ReadToString();

        using Stream source = new MemoryStream(data);
        byte[] all = await source.ReadToByteArrayAsync(4096);

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, data);
        Assert.Equal(2, pos);
        Assert.Equal(new byte[] { 2, 3 }, segment.ToArray());
        Assert.Equal("hello", text);
        Assert.Equal("hello stream", read);
        Assert.Equal(data, all);
    }

    [Fact]
    public void NumbersEnumsTuples()
    {
        using var testContext = TestHelper.PrepareTestContext();

        byte[] bigEndian = 0x01020304.ToBytes(littleEndian: false);
        int truncated = 3.7.ToIntTruncated();
        string name = DayOfWeek.Monday.ToName();
        DayOfWeek day = "Friday".ToEnum<DayOfWeek>();
        bool hidden = (FileAttributes.ReadOnly | FileAttributes.Hidden).IsFlagSet(FileAttributes.Hidden);
        var readWrite = FileAccess.Read.WithFlags(FileAccess.Write);
        bool canWrite = readWrite.HasAllFlags(FileAccess.Write);
        bool parsed = TryParse("42").TryOut(out int value);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bigEndian);
        Assert.Equal(3, truncated);
        Assert.Equal("Monday", name);
        Assert.Equal(DayOfWeek.Friday, day);
        Assert.True(hidden);
        Assert.Equal(FileAccess.ReadWrite, readWrite);
        Assert.True(canWrite);
        Assert.True(parsed);
        Assert.Equal(42, value);
    }

    static (bool, int) TryParse(string s) => (int.TryParse(s, out int v), v);

    class Settings
    {
        public List<string> Tags = new List<string> { "a" };
        private int secret = 7;
        public int Secret => secret;
    }

    [Fact]
    public void TypesReflectionCloning()
    {
        using var testContext = TestHelper.PrepareTestContext();

        bool nullable = typeof(int?).IsNullable();
        bool isEnumerable = typeof(List<int>).ImplementsGenericInterface(typeof(IEnumerable<>));

        var original = new Settings();
        bool cloned = original.TryCloneDeep(out Settings copy);
        bool read = original.TryGetValueUsingReflection("secret", out int secret);
        bool written = copy.TrySetValueUsingReflection("secret", 8);

        Assert.True(nullable);
        Assert.True(isEnumerable);
        Assert.True(cloned);
        Assert.NotSame(original.Tags, copy.Tags);
        Assert.Equal(original.Tags, copy.Tags);
        Assert.True(read);
        Assert.Equal(7, secret);
        Assert.True(written);
        Assert.Equal(8, copy.Secret);
        Assert.Equal(7, original.Secret);
    }

    [Fact]
    public async Task Tasks_AwaitCancellation()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var cts = new CancellationTokenSource();

        Task stopped = cts.Token.AwaitCancellation();
        cts.Cancel();
        await stopped;

        Assert.True(stopped.IsCompleted);
    }

    class Connection { }

    [Fact]
    public void MetaDataAndHandles()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var connection = new Connection();
        connection.SetMetaData("owner", "alice");
        bool hasOwner = connection.TryGetMetaData("owner", out string owner);

        ObjectHandle handle = connection.GetHandle();
        bool alive = handle.TryGetObject(out Connection sameConnection);
        handle.TryGetMetaData("owner", out string ownerViaHandle);

        Assert.True(hasOwner);
        Assert.Equal("alice", owner);
        Assert.True(handle.IsValid);
        Assert.Equal(handle, connection.GetHandle());
        Assert.True(alive);
        Assert.Same(connection, sameConnection);
        Assert.Equal("alice", ownerViaHandle);
    }

    [Fact]
    public async Task FileSystemAndNetwork()
    {
        using var testContext = TestHelper.PrepareTestContext();
        string dir = Path.Combine(Path.GetTempPath(), "FeatureLoomGuide_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "app.log");
            File.WriteAllText(file, "start");

            FileInfo[] logs = await new DirectoryInfo(dir).GetFilesAsync("*.log", SearchOption.AllDirectories);
            var fileInfo = new FileInfo(file);
            FileInfoStatus status = fileInfo.GetFileInfoStatus();
            File.AppendAllText(file, " more");
            bool changed = fileInfo.ChangedSince(status);

            IPAddress ip = await "127.0.0.1".ResolveToIpAddressAsync();

            Assert.Single(logs);
            Assert.True(status.exists);
            Assert.True(changed);
            Assert.Equal(IPAddress.Loopback, ip);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

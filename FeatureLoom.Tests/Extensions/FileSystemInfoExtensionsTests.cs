using FeatureLoom.Helpers;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Extensions;

public class FileSystemInfoExtensionsTests
{
    private sealed class TestDirectory : IDisposable
    {
        public readonly string path = Path.Combine(AppContext.BaseDirectory, "FileSystemInfoExtensionsTests_" + Guid.NewGuid().ToString("N"));

        public TestDirectory() => Directory.CreateDirectory(path);

        public string Combine(params string[] parts)
        {
            string result = path;
            foreach (var part in parts) result = Path.Combine(result, part);
            return result;
        }

        public void Dispose()
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }

    [Fact]
    public void RefreshAnd_RefreshesAndReturnsSameInstance()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var dir = new TestDirectory();

        var fileInfo = new FileInfo(dir.Combine("file.txt"));
        Assert.False(fileInfo.Exists);
        File.WriteAllText(fileInfo.FullName, "abc");
        Assert.False(fileInfo.Exists); // cached

        FileSystemInfo refreshed = fileInfo.RefreshAnd();
        Assert.Same(fileInfo, refreshed);
        Assert.True(refreshed.Exists);
    }

    [Fact]
    public void GetFileInfoStatus_ReflectsFileState()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var dir = new TestDirectory();

        var fileInfo = new FileInfo(dir.Combine("file.txt"));
        FileInfoStatus missing = fileInfo.GetFileInfoStatus();
        Assert.False(missing.exists);
        Assert.Equal(0, missing.length);
        Assert.Equal(default, missing.creationTime);
        Assert.Equal(default, missing.lastWriteTime);

        File.WriteAllText(fileInfo.FullName, "abcd");
        var lastWrite = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Local);
        File.SetLastWriteTime(fileInfo.FullName, lastWrite);

        Assert.False(fileInfo.GetFileInfoStatus(false).exists); // uses cached state

        FileInfoStatus existing = fileInfo.GetFileInfoStatus();
        Assert.True(existing.exists);
        Assert.Equal(4, existing.length);
        Assert.Equal(lastWrite, existing.lastWriteTime);
        Assert.Equal(fileInfo.CreationTime, existing.creationTime);
    }

    [Fact]
    public void FileInfoStatus_ConstructorMarksAsExisting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var created = new DateTime(2021, 1, 1);
        var written = new DateTime(2022, 1, 1);
        var status = new FileInfoStatus(10, created, written);
        Assert.True(status.exists);
        Assert.Equal(10, status.length);
        Assert.Equal(created, status.creationTime);
        Assert.Equal(written, status.lastWriteTime);
        Assert.False(default(FileInfoStatus).exists);
    }

    [Fact]
    public void ChangedSince_DetectsChanges()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var dir = new TestDirectory();

        var fileInfo = new FileInfo(dir.Combine("file.txt"));
        FileInfoStatus status = fileInfo.GetFileInfoStatus();
        Assert.False(fileInfo.ChangedSince(status)); // missing vs. missing

        File.WriteAllText(fileInfo.FullName, "abc");
        Assert.False(fileInfo.ChangedSince(status, false)); // cached state is still "missing"
        Assert.True(fileInfo.ChangedSince(status)); // created

        status = fileInfo.GetFileInfoStatus();
        Assert.False(fileInfo.ChangedSince(status));

        File.SetLastWriteTime(fileInfo.FullName, status.lastWriteTime.AddMinutes(-5));
        Assert.True(fileInfo.ChangedSince(status)); // last write time changed

        status = fileInfo.GetFileInfoStatus();
        File.AppendAllText(fileInfo.FullName, "def");
        File.SetLastWriteTime(fileInfo.FullName, status.lastWriteTime);
        Assert.True(fileInfo.ChangedSince(status)); // length changed

        status = fileInfo.GetFileInfoStatus();
        File.Delete(fileInfo.FullName);
        Assert.True(fileInfo.ChangedSince(status)); // deleted
    }

    private static TestDirectory CreateTree()
    {
        var dir = new TestDirectory();
        Directory.CreateDirectory(dir.Combine("sub1", "nested"));
        Directory.CreateDirectory(dir.Combine("sub2"));
        File.WriteAllText(dir.Combine("a.txt"), "a");
        File.WriteAllText(dir.Combine("b.log"), "b");
        File.WriteAllText(dir.Combine("sub1", "c.txt"), "c");
        File.WriteAllText(dir.Combine("sub1", "nested", "d.txt"), "d");
        return dir;
    }

    [Fact]
    public async Task GetFilesAsync_ReturnsFiles()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var dir = CreateTree();
        var dirInfo = new DirectoryInfo(dir.path);

        var topLevel = await dirInfo.GetFilesAsync();
        Assert.Equal(new[] { "a.txt", "b.log" }, topLevel.Select(f => f.Name).OrderBy(n => n));

        var allTxt = await dirInfo.GetFilesAsync("*.txt", SearchOption.AllDirectories);
        Assert.Equal(new[] { "a.txt", "c.txt", "d.txt" }, allTxt.Select(f => f.Name).OrderBy(n => n));

        var topTxt = await dirInfo.GetFilesAsync("*.txt", SearchOption.TopDirectoryOnly);
        Assert.Equal(new[] { "a.txt" }, topTxt.Select(f => f.Name));
    }

    [Fact]
    public async Task GetDirectoriesAsync_ReturnsDirectories()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var dir = CreateTree();
        var dirInfo = new DirectoryInfo(dir.path);

        var topLevel = await dirInfo.GetDirectoriesAsync();
        Assert.Equal(new[] { "sub1", "sub2" }, topLevel.Select(d => d.Name).OrderBy(n => n));

        var all = await dirInfo.GetDirectoriesAsync("*", SearchOption.AllDirectories);
        Assert.Equal(new[] { "nested", "sub1", "sub2" }, all.Select(d => d.Name).OrderBy(n => n));

        var filtered = await dirInfo.GetDirectoriesAsync("sub*", SearchOption.TopDirectoryOnly);
        Assert.Equal(new[] { "sub1", "sub2" }, filtered.Select(d => d.Name).OrderBy(n => n));
    }

    [Fact]
    public async Task AsyncEnumeration_OfMissingDirectory_Throws()
    {
        using var testContext = TestHelper.PrepareTestContext();
        using var dir = new TestDirectory();
        var missing = new DirectoryInfo(dir.Combine("missing"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => missing.GetFilesAsync());
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => missing.GetFilesAsync("*", SearchOption.AllDirectories));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => missing.GetDirectoriesAsync());
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => missing.GetDirectoriesAsync("*", SearchOption.AllDirectories));
    }
}

using System;
using System.IO;
using System.Threading.Tasks;
using FeatureLoom.Extensions;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Storages
{
    public class TextFileStorageTests : IDisposable
    {
        private readonly string baseDirectory = Path.Combine(Path.GetTempPath(), "FeatureLoomTextFileStorageTests", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(baseDirectory)) Directory.Delete(baseDirectory, true); }
            catch { /* best effort cleanup */ }
        }

        private TextFileStorage CreateStorage(string category) => new TextFileStorage(category, new TextFileStorage.Config()
        {
            basePath = baseDirectory,
            updateCacheOnRead = false,
            updateCacheOnWrite = false,
            updateCacheForSubscription = false,
        });

        [Fact]
        public async Task WritesAndReadsInsideRootPath()
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var storage = CreateStorage("root");

            Assert.True(await storage.TryWriteAsync("sub/../file", "content"));
            Assert.True(File.Exists(Path.Combine(baseDirectory, "root", "file")));
            Assert.True((await storage.TryReadAsync<string>("file")).TryOut(out string content));
            Assert.Equal("content", content);
        }

        [Theory]
        [InlineData("../root2/escaped")] // sibling folder sharing the root's name as prefix
        [InlineData("../escaped")]
        public async Task PreventsEscapingRootPath(string uri)
        {
            using var testContext = TestHelper.PrepareTestContext();
            using var storage = CreateStorage("root");

            Assert.False(await storage.TryWriteAsync(uri, "content"));
            Assert.False(File.Exists(Path.GetFullPath(Path.Combine(baseDirectory, "root", uri))));
        }
    }
}

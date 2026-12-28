using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Tests.Helpers;

public class AtomicFileTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomAtomicFileTests", Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(directory, "data.bin");
    private string TempFile => Target + AtomicFile.TempExtension;

    public AtomicFileTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Write_CreatesAndReplacesTheFile(bool flushToDisk)
    {
        AtomicFile.Write(Target, new byte[] { 1, 2, 3 }, flushToDisk);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Target));
        AtomicFile.Write(Target, new byte[] { 4 }, flushToDisk);
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(TempFile));
    }

    [Fact]
    public void Write_OverwritesALeftoverTempFile()
    {
        File.WriteAllBytes(TempFile, new byte[100]);
        AtomicFile.Write(Target, new byte[] { 1 });
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(TempFile));
    }

    [Fact]
    public void Write_CallbackCanReadItsOutput()
    {
        AtomicFile.Write(Target, stream =>
        {
            stream.WriteByte(7);
            stream.Position = 0;
            Assert.Equal(7, stream.ReadByte());
            Assert.False(File.Exists(Target));
        });
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(Target));
    }

    [Fact]
    public void Write_FailingCallback_KeepsThePreviousFile()
    {
        AtomicFile.Write(Target, new byte[] { 1 });
        Assert.Throws<InvalidDataException>(() => AtomicFile.Write(Target, stream =>
        {
            stream.WriteByte(2);
            throw new InvalidDataException();
        }));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(TempFile));
    }

    [Fact]
    public void Write_WorksWhileAReaderHoldsTheFileOpen()
    {
        AtomicFile.Write(Target, new byte[] { 1 });
        using (var reader = new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            AtomicFile.Write(Target, new byte[] { 2 });
            Assert.Equal(1, reader.ReadByte());
        }
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Target));
    }

    [Fact]
    public void Replace_MovesOrReplaces()
    {
        string source = Path.Combine(directory, "source");
        File.WriteAllBytes(source, new byte[] { 1 });
        AtomicFile.Replace(source, Target);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Target));
        File.WriteAllBytes(source, new byte[] { 2 });
        AtomicFile.Replace(source, Target);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void ReplaceExisting_FailsWithoutTarget()
    {
        string source = Path.Combine(directory, "source");
        File.WriteAllBytes(source, new byte[] { 1 });
        Assert.Throws<FileNotFoundException>(() => AtomicFile.ReplaceExisting(source, Target));
        Assert.False(File.Exists(Target));
        Assert.True(File.Exists(source));

        File.WriteAllBytes(Target, new byte[] { 2 });
        AtomicFile.ReplaceExisting(source, Target);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(source));
    }

    // Like a virus scanner: opens the file without FileShare.Delete, which blocks replacing it on Windows (no effect on other platforms).
    private FileStream Block(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replace_WaitsForFilesInUse(bool blockTarget)
    {
        string source = Path.Combine(directory, "source");
        File.WriteAllBytes(source, new byte[] { 1 });
        File.WriteAllBytes(Target, new byte[] { 2 });
        var blocker = Block(blockTarget ? Target : source);
        var release = new Thread(() =>
        {
            Thread.Sleep(50);
            blocker.Dispose();
        });
        release.Start();
        AtomicFile.ReplaceExisting(source, Target);
        release.Join();
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void Write_TargetStaysInUse_KeepsThePreviousFile()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        AtomicFile.Write(Target, new byte[] { 1 });
        using (Block(Target)) Assert.ThrowsAny<IOException>(() => AtomicFile.Write(Target, new byte[] { 2 }));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Target));
        Assert.False(File.Exists(TempFile));
    }

    [Fact]
    public void Write_InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => AtomicFile.Write(null, new byte[1]));
        Assert.Throws<ArgumentNullException>(() => AtomicFile.Write(Target, (byte[])null));
        Assert.Throws<ArgumentNullException>(() => AtomicFile.Write(Target, (Action<FileStream>)null));
        Assert.Throws<DirectoryNotFoundException>(() => AtomicFile.Write(Path.Combine(directory, "missing", "file"), new byte[1]));
    }
}

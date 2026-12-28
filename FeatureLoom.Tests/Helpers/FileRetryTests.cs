using System;
using System.IO;
using System.Runtime.InteropServices;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Tests.Helpers;

public class FileRetryTests
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int UnableToRemoveReplaced = unchecked((int)0x80070497);
    private const int DiskFull = unchecked((int)0x80070070);

    private static readonly bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    [Theory]
    [InlineData(SharingViolation, true)]
    [InlineData(UnableToRemoveReplaced, true)]
    [InlineData(DiskFull, false)]
    [InlineData(32, false)]
    public void IsTransient_DependsOnTheErrorCode(int hResult, bool transientOnWindows)
    {
        Assert.Equal(transientOnWindows && isWindows, FileRetry.IsTransient(new IOException("test", hResult)));
    }

    [Fact]
    public void IsTransient_OtherExceptions()
    {
        Assert.Equal(isWindows, FileRetry.IsTransient(new UnauthorizedAccessException()));
        Assert.False(FileRetry.IsTransient(new FileNotFoundException()));
        Assert.False(FileRetry.IsTransient(new InvalidOperationException()));
        Assert.False(FileRetry.IsTransient(null));
    }

    [Fact]
    public void Run_RepeatsTransientErrors()
    {
        if (!isWindows) return;
        int calls = 0;
        int result = FileRetry.Run(() => ++calls < 3 ? throw new IOException("in use", UnableToRemoveReplaced) : 42);
        Assert.Equal(42, result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void Run_PassesOnTheExceptionWhenTheErrorStays()
    {
        int calls = 0;
        var error = new IOException("in use", SharingViolation);
        Assert.Same(error, Assert.Throws<IOException>(() => FileRetry.Run(() =>
        {
            calls++;
            throw error;
        })));
        Assert.Equal(isWindows ? 7 : 1, calls);
    }

    [Fact]
    public void Run_DoesNotRepeatOtherErrors()
    {
        int calls = 0;
        Assert.Throws<IOException>(() => FileRetry.Run(() =>
        {
            calls++;
            throw new IOException("disk full", DiskFull);
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Run_WithoutOperation_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => FileRetry.Run(null));
        Assert.Throws<ArgumentNullException>(() => FileRetry.Run<int>(null));
    }
}

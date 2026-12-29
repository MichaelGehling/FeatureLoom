using System;
using System.IO;
using System.Runtime.InteropServices;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Tests.Helpers;

public class DiskSpaceTests
{
    [Fact]
    public void TryGetAvailableFreeSpace_MatchesDriveInfoOfTheVolume()
    {
        string folder = Path.GetTempPath();
        Assert.True(DiskSpace.TryGetAvailableFreeSpace(folder, out long bytes));
        Assert.True(bytes > 0);
        // On Windows the temp folder is on a drive letter DriveInfo supports (on Unix '/' may be another file system than /tmp).
        // Other writers may change the free space meanwhile.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        long expected = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace;
        Assert.InRange(bytes, expected - (1L << 30), expected + (1L << 30));
    }

    [Fact]
    public void TryGetAvailableFreeSpace_UsesTheNearestExistingFolder()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "sub", "file.txt");
        Assert.True(DiskSpace.TryGetAvailableFreeSpace(missing, out long bytes));
        Assert.True(bytes > 0);
    }

    [Fact]
    public void TryGetAvailableFreeSpace_RejectsEmptyPaths()
    {
        Assert.False(DiskSpace.TryGetAvailableFreeSpace(null, out long bytes));
        Assert.Equal(0, bytes);
        Assert.False(DiskSpace.TryGetAvailableFreeSpace("", out bytes));
    }

    [Fact]
    public void TryGetAvailableFreeSpace_RejectsInvalidPaths()
    {
        Assert.False(DiskSpace.TryGetAvailableFreeSpace("in\0valid", out long bytes));
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void TryGetAvailableFreeSpace_ReturnsFalseForMissingDrive()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)) return;

        var usedLetters = new System.Collections.Generic.HashSet<char>();
        foreach (var drive in DriveInfo.GetDrives()) usedLetters.Add(char.ToUpperInvariant(drive.Name[0]));
        char? missing = null;
        for (char c = 'Z'; c >= 'D'; c--)
        {
            if (!usedLetters.Contains(c)) { missing = c; break; }
        }
        if (missing == null) return;

        // No existing parent folder is found up to the root.
        Assert.False(DiskSpace.TryGetAvailableFreeSpace($"{missing}:\\folder\\file.txt", out long bytes));
        Assert.Equal(0, bytes);
    }
}

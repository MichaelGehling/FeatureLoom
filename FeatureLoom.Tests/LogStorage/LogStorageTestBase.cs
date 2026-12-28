using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Base class of the log storage tests that work on files: a temp folder per test, which is deleted afterwards, and helpers to
/// inspect the files. Schemas, registries and writers stay in the test classes, because they differ from class to class.
/// </summary>
public abstract class LogStorageTestBase : IDisposable
{
    /// <summary> Temp folder of the test. Everything below it is deleted at the end of the test. </summary>
    protected readonly string root;

    /// <summary> Default log folder below <see cref="root"/>, not created yet. </summary>
    protected readonly string directory;

    protected LogStorageTestBase()
    {
        root = Path.Combine(Path.GetTempPath(), "FeatureLoom" + GetType().Name, Guid.NewGuid().ToString("N"));
        directory = Path.Combine(root, "log");
    }

    public virtual void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    /// <summary> The index file of a segment, compressed or not. </summary>
    protected string IndexFile(uint sequence) => IndexFile(directory, sequence);

    protected static string IndexFile(string folder, uint sequence) => Assert.Single(Directory.GetFiles(folder, LogSegmentFiles.GetIndexSearchPattern(sequence)));

    /// <summary> Path of the uncompressed segment file, which may not exist (anymore). </summary>
    protected string SegmentFile(uint sequence) => Path.ChangeExtension(IndexFile(sequence), LogSegmentFiles.SegmentExtension);

    /// <summary> All files of a segment with any extension. </summary>
    protected string[] SegmentFilesOf(uint sequence) => SegmentFilesOf(directory, sequence);

    protected static string[] SegmentFilesOf(string folder, uint sequence) => Directory.GetFiles(folder, LogSegmentFiles.Prefix + "." + sequence.ToString("D10") + ".*");

    /// <summary> Sequences of all segment files in the folder (any extension). </summary>
    protected uint[] FileSequences() => FileSequences(directory);

    protected static uint[] FileSequences(string folder) => Directory.GetFiles(folder, LogSegmentFiles.Prefix + ".*")
        .Select(f => uint.Parse(Path.GetFileName(f).Split('.')[1])).Distinct().OrderBy(s => s).ToArray();

    /// <summary> Reads a file that a writer may still keep open for writing. </summary>
    protected static byte[] ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary> Whether the data contains the UTF-8 bytes of the text. </summary>
    protected static bool Contains(byte[] data, string text)
    {
        var pattern = Encoding.UTF8.GetBytes(text);
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            int j = 0;
            while (j < pattern.Length && data[i + j] == pattern[j]) j++;
            if (j == pattern.Length) return true;
        }
        return false;
    }

    /// <summary> Changes the last byte of the (unique) text in a file, so the checksum of the record containing it fails. </summary>
    protected static void CorruptText(string file, string text)
    {
        var data = File.ReadAllBytes(file);
        var pattern = Encoding.UTF8.GetBytes(text);
        int found = -1;
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            int j = 0;
            while (j < pattern.Length && data[i + j] == pattern[j]) j++;
            if (j < pattern.Length) continue;
            Assert.Equal(-1, found);
            found = i;
        }
        Assert.NotEqual(-1, found);
        data[found + pattern.Length - 1] ^= 1;
        File.WriteAllBytes(file, data);
    }

    /// <summary> Waits until background work reached the condition; fails after 20 seconds. </summary>
    protected static async Task WaitUntil(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < timeout) await Task.Delay(10);
        Assert.True(condition(), "Condition not reached in time.");
    }
}

using System;
using System.IO;
using System.Threading.Tasks;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Helpers;

/// <summary>
/// Tests that redirect the global <see cref="Console"/> streams must run in this collection,
/// so no other test writes into or replaces the redirected streams meanwhile.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleRedirectionCollection
{
    public const string Name = "Console redirection";
}

[Collection(ConsoleRedirectionCollection.Name)]
public class ConsoleHelperTests
{
    [Fact]
    public void WriteLine_WritesToConsoleOut()
    {
        var sw = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(sw);

        try
        {
            ConsoleHelper.WriteLine("test output");
            Assert.Contains("test output", sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void WriteLineToError_WritesToConsoleError()
    {
        var sw = new StringWriter();
        var originalErr = Console.Error;
        Console.SetError(sw);

        try
        {
            ConsoleHelper.WriteLineToError("error output");
            Assert.Contains("error output", sw.ToString());
        }
        finally
        {
            Console.SetError(originalErr);
        }
    }

    [Fact]
    public async Task WriteLineAsync_WritesToConsoleOut()
    {
        var sw = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(sw);

        try
        {
            await ConsoleHelper.WriteLineAsync("async output");
            Assert.Contains("async output", sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public async Task WriteLineToErrorAsync_WritesToConsoleError()
    {
        var sw = new StringWriter();
        var originalErr = Console.Error;
        Console.SetError(sw);

        try
        {
            await ConsoleHelper.WriteLineToErrorAsync("async error");
            Assert.Contains("async error", sw.ToString());
        }
        finally
        {
            Console.SetError(originalErr);
        }
    }

    [Fact]
    public void UseLocked_ExecutesAction()
    {
        bool called = false;
        ConsoleHelper.UseLocked(() => called = true);
        Assert.True(called);
    }

    [Fact]
    public async Task UseLockedAsync_ExecutesAction()
    {
        bool called = false;
        await ConsoleHelper.UseLockedAsync(() => called = true);
        Assert.True(called);
    }

    [Fact]
    public async Task UseLockedAsync_ExecutesAsyncFunc()
    {
        bool called = false;
        await ConsoleHelper.UseLockedAsync(async () => { called = true; await Task.Yield(); });
        Assert.True(called);
    }

    [Fact]
    public void ReadLineLocked_ReadsInput()
    {
        var sr = new StringReader("input line");
        var originalIn = Console.In;
        Console.SetIn(sr);

        try
        {
            string result = ConsoleHelper.ReadLineLocked();
            Assert.Equal("input line", result);
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    [Fact]
    public async Task ReadLineLockedAsync_ReadsInput()
    {
        var sr = new StringReader("async input");
        var originalIn = Console.In;
        Console.SetIn(sr);

        try
        {
            string result = await ConsoleHelper.ReadLineLockedAsync();
            Assert.Equal("async input", result);
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    [Fact]
    public void CheckHasConsole_CachesResultUntilReset()
    {
        bool result = ConsoleHelper.CheckHasConsole(resetCachedResult: true);
        Assert.Equal(result, ConsoleHelper.CheckHasConsole());
        Assert.Equal(result, ConsoleHelper.CheckHasConsole(resetCachedResult: true));
    }

    [Fact]
    public async Task ColoredWriteLineOverloads_WriteToTheRightStream()
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        Console.SetOut(outWriter);
        Console.SetError(errWriter);

        try
        {
            ConsoleHelper.WriteLine("out sync", ConsoleColor.Yellow);
            await ConsoleHelper.WriteLineAsync("out async", ConsoleColor.Yellow, ConsoleColor.Black);
            ConsoleHelper.WriteLineToError("err sync", ConsoleColor.Red);
            await ConsoleHelper.WriteLineToErrorAsync("err async", null, ConsoleColor.Black);
            await ConsoleHelper.UseLockedAsync(() => Console.Out.WriteLine("out action"), ConsoleColor.Cyan);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }

        string expectedOut = "out sync" + Environment.NewLine + "out async" + Environment.NewLine + "out action" + Environment.NewLine;
        string expectedErr = "err sync" + Environment.NewLine + "err async" + Environment.NewLine;
        Assert.Equal(expectedOut, outWriter.ToString());
        Assert.Equal(expectedErr, errWriter.ToString());
    }

    [Fact]
    public async Task UseLocked_SerializesConcurrentActions()
    {
        int inside = 0;
        int maxInside = 0;
        var tasks = new Task[8];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(() => ConsoleHelper.UseLockedAsync(async () =>
            {
                int now = System.Threading.Interlocked.Increment(ref inside);
                if (now > maxInside) maxInside = now;
                await Task.Delay(1);
                System.Threading.Interlocked.Decrement(ref inside);
            }));
        }
        await Task.WhenAll(tasks);
        Assert.Equal(1, maxInside);
    }

    [Fact]
    public async Task ClearConsole_DoesNotFailOtherThanForMissingConsole()
    {
        // Test hosts usually have no console handle; then Console.Clear throws an IOException, which is passed through.
        try { ConsoleHelper.ClearConsole(); } catch (IOException) { }
        try { await ConsoleHelper.ClearConsoleAsync(); } catch (IOException) { }
    }

    [Fact]
    public void UseLocked_WithColors_RestoresColorsIfActionThrows()
    {
        var oldColor = Console.ForegroundColor;
        var newColor = oldColor == ConsoleColor.Red ? ConsoleColor.Green : ConsoleColor.Red;
        ConsoleColor colorInAction = oldColor;

        Assert.Throws<InvalidOperationException>(() => ConsoleHelper.UseLocked(() =>
        {
            colorInAction = Console.ForegroundColor;
            throw new InvalidOperationException();
        }, newColor));

        // Hosts without a console may ignore color changes; then there is nothing to restore.
        if (colorInAction == newColor) Assert.Equal(oldColor, Console.ForegroundColor);
    }

    [Fact]
    public async Task UseLockedAsync_WithColors_RestoresColorsIfActionThrows()
    {
        var oldColor = Console.ForegroundColor;
        var newColor = oldColor == ConsoleColor.Red ? ConsoleColor.Green : ConsoleColor.Red;
        ConsoleColor colorInAction = oldColor;

        await Assert.ThrowsAsync<InvalidOperationException>(() => ConsoleHelper.UseLockedAsync(async () =>
        {
            await Task.Yield();
            colorInAction = Console.ForegroundColor;
            throw new InvalidOperationException();
        }, newColor));

        if (colorInAction == newColor) Assert.Equal(oldColor, Console.ForegroundColor);
    }
}
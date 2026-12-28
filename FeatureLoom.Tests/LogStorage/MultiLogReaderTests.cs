using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

public class MultiLogReaderTests
{
    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>In-memory reader returning its entries in the given order and tracking how far it was enumerated.</summary>
    private sealed class FakeReader : ILogReader
    {
        private readonly LogEntry<int>[] entries;

        public FakeReader(int tag, params int[] seconds)
        {
            entries = seconds.Select((s, i) => new LogEntry<int>(new LogEntryInfo(new LogEntryId(1, (uint)i), T0.AddSeconds(s), 0), tag * 100 + i)).ToArray();
        }

        public int Started { get; private set; }
        public int Pulled { get; private set; }
        public bool Disposed { get; private set; }

        public LogIndexSchema Schema => throw new NotSupportedException();
        public LogPayloadTypeRegistry PayloadTypes => throw new NotSupportedException();

        public Task<(bool found, LogEntry<T> entry)> TryReadAsync<T>(LogEntryId id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<LogEntryInfo>> QueryInfoAsync(LogQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> CountAsync(LogQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LogBatch<T>> ReadBatchAsync<T>(LogQuery query, LogEntryId? continuation = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<LogEntry<T>>> QueryAsync<T>(LogQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LogEntry<T>>>(entries.Cast<object>().Cast<LogEntry<T>>().ToList());

#if !CORE_NETSTANDARD2_0
        public async IAsyncEnumerable<LogEntry<T>> QueryStreamAsync<T>(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Started++;
            try
            {
                foreach (var entry in entries)
                {
                    await Task.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    Pulled++;
                    yield return (LogEntry<T>)(object)entry;
                }
            }
            finally
            {
                Disposed = true;
            }
        }
#endif

        public void Dispose() { }
    }

    [Fact]
    public void Constructor_RejectsNullReaders()
    {
        Assert.Throws<ArgumentNullException>(() => new MultiLogReader(null));
        Assert.Throws<ArgumentException>(() => new MultiLogReader(new ILogReader[] { new FakeReader(1), null }));
    }

    [Fact]
    public async Task Query_EqualTimestamps_KeepReaderOrder()
    {
        var multi = new MultiLogReader(new ILogReader[] { new FakeReader(1, 0, 1), new FakeReader(2, 0, 1) });
        Assert.Equal(new[] { 100, 200, 101, 201 }, (await multi.QueryAsync<int>(new LogQuery())).Select(e => e.Payload));

        // Reverse input order is the reader's job; the merge only picks the newest head and also prefers the first reader on ties.
        multi = new MultiLogReader(new ILogReader[] { new FakeReader(1, 1, 0), new FakeReader(2, 1, 0) });
        Assert.Equal(new[] { 100, 200, 101, 201 }, (await multi.QueryAsync<int>(new LogQuery { Reverse = true })).Select(e => e.Payload));
    }

    [Fact]
    public async Task Query_NoReaders_ReturnsEmpty()
    {
        Assert.Empty(await new MultiLogReader(Array.Empty<ILogReader>()).QueryAsync<int>(new LogQuery()));
    }

#if !CORE_NETSTANDARD2_0
    [Fact]
    public async Task QueryStream_MergesForwardAndReverse()
    {
        var multi = new MultiLogReader(new ILogReader[] { new FakeReader(1, 0, 3, 4), new FakeReader(2, 1, 2, 5) });
        Assert.Equal(new[] { 100, 200, 201, 101, 102, 202 }, await ToListAsync(multi.QueryStreamAsync<int>(null)));

        multi = new MultiLogReader(new ILogReader[] { new FakeReader(1, 4, 3, 0), new FakeReader(2, 5, 2, 1) });
        Assert.Equal(new[] { 200, 100, 101, 201, 202, 102 }, await ToListAsync(multi.QueryStreamAsync<int>(new LogQuery { Reverse = true })));
    }

    [Fact]
    public async Task QueryStream_WithLimit_PullsOnlyOnePendingEntryPerLog()
    {
        var a = new FakeReader(1, Enumerable.Range(0, 100).Select(i => i * 2).ToArray());
        var b = new FakeReader(2, Enumerable.Range(0, 100).Select(i => i * 2 + 1).ToArray());
        var multi = new MultiLogReader(new ILogReader[] { a, b });

        Assert.Equal(new[] { 100, 200, 101 }, await ToListAsync(multi.QueryStreamAsync<int>(new LogQuery { Limit = 3 })));
        // A delivered 2 entries; B delivered 1 and holds 1 pending. Nothing is read ahead after the limit is reached.
        Assert.Equal(2, a.Pulled);
        Assert.Equal(2, b.Pulled);
        Assert.True(a.Disposed);
        Assert.True(b.Disposed);
    }

    [Fact]
    public async Task QueryStream_LimitZero_DoesNotStartReaders()
    {
        var a = new FakeReader(1, 0);
        var multi = new MultiLogReader(new ILogReader[] { a });
        Assert.Empty(await ToListAsync(multi.QueryStreamAsync<int>(new LogQuery { Limit = 0 })));
        Assert.Equal(0, a.Started);
    }

    [Fact]
    public async Task QueryStream_EarlyBreak_DisposesAllReaderStreams()
    {
        var a = new FakeReader(1, 0, 2, 4);
        var b = new FakeReader(2, 1, 3, 5);
        var multi = new MultiLogReader(new ILogReader[] { a, b });
        await foreach (var entry in multi.QueryStreamAsync<int>(new LogQuery()))
        {
            Assert.Equal(100, entry.Payload);
            break;
        }
        Assert.True(a.Disposed);
        Assert.True(b.Disposed);
    }

    [Fact]
    public async Task QueryStream_CancellationViaWithCancellation_IsForwardedToReaders()
    {
        var a = new FakeReader(1, 0, 2, 4);
        var b = new FakeReader(2, 1, 3, 5);
        var multi = new MultiLogReader(new ILogReader[] { a, b });
        using var cts = new CancellationTokenSource();
        var received = new List<int>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var entry in multi.QueryStreamAsync<int>(new LogQuery()).WithCancellation(cts.Token))
            {
                received.Add(entry.Payload);
                cts.Cancel();
            }
        });
        Assert.Equal(new[] { 100 }, received);
        Assert.True(a.Disposed);
        Assert.True(b.Disposed);
    }

    private static async Task<List<int>> ToListAsync(IAsyncEnumerable<LogEntry<int>> stream)
    {
        var list = new List<int>();
        await foreach (var entry in stream) list.Add(entry.Payload);
        return list;
    }
#endif
}

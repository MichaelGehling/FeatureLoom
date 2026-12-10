using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// Covers the payload read-ahead window of LogReader queries: results must equal a plain reference evaluation
// regardless of direction, filter density, limits, gaps between matches and records larger than the window.
public partial class LogReaderTests
{
    private const int ReadAheadTotal = 3000;

    // Large records exceed the 64 KB window. Full headers also store the source, so 65,000 chars (below the readable
    // header's 64 KB source limit) already yield records > 128 KB; minimal headers need a larger payload.
    private static string ReadAheadUser(int i, LogHeaderMode headerMode) =>
        i % 397 == 0 || i == ReadAheadTotal - 1 ? new string('x', (headerMode == LogHeaderMode.Minimal ? 70_000 : 65_000) + i % 500)
        : i % 50 == 0 ? new string('y', 9000)  // larger than the gap that is read along
        : "u" + (i % 7);

    private List<Msg> WriteReadAheadSample(LogIndexSchema schema)
    {
        var messages = Enumerable.Range(0, ReadAheadTotal).Select(i => new Msg { Time = T0.AddMilliseconds(i), Level = i % 10, User = ReadAheadUser(i, schema.HeaderMode) }).ToList();
        using var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema, Flush = new LogFlushPolicy { FlushToDisk = false } }, CreateRegistry(schema));
        writer.AppendMany(messages.Take(ReadAheadTotal / 2));
        writer.RolloverAsync().Wait();
        writer.AppendMany(messages.Skip(ReadAheadTotal / 2));
        return messages;
    }

    private static void AssertSameMessages(IEnumerable<Msg> expected, IReadOnlyList<LogEntry<Msg>> actual)
    {
        var expectedList = expected.ToList();
        Assert.Equal(expectedList.Count, actual.Count);
        for (int i = 0; i < expectedList.Count; i++)
        {
            Assert.Equal(expectedList[i].Time, actual[i].Info.Timestamp);
            Assert.Equal(expectedList[i].Time, actual[i].Payload.Time);
            Assert.Equal(expectedList[i].Level, actual[i].Payload.Level);
            Assert.Equal(expectedList[i].User, actual[i].Payload.User);
        }
    }

    [Theory]
    [InlineData(LogHeaderMode.Minimal)]
    [InlineData(LogHeaderMode.Full)]
    [InlineData(LogHeaderMode.FullReadable)]
    public async Task Query_ReadAhead_MatchesReferenceForAllFilterShapes(LogHeaderMode headerMode)
    {
        var schema = CreateSchema(headerMode);
        var messages = WriteReadAheadSample(schema);
        using var reader = CreateReader(schema);
        Assert.True(schema.TryGetFlagMask("error", out ulong errorFlag));

        foreach (bool reverse in new[] { false, true })
        {
            IEnumerable<Msg> Ordered(IEnumerable<Msg> source) => reverse ? source.Reverse() : source;

            AssertSameMessages(Ordered(messages), await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse }));
            AssertSameMessages(Ordered(messages.Where(m => m.Level == 3)),
                await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 3) } }));
            AssertSameMessages(Ordered(messages.Where(m => m.Level > 3)),
                await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, RequiredFlags = errorFlag }));
            AssertSameMessages(Ordered(messages.Where(m => m.Level <= 3)),
                await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, ExcludedFlags = errorFlag }));

            // Limits stop the read-ahead at the requested number of matches, also across segments.
            foreach (int limit in new[] { 1, 7, 100, ReadAheadTotal / 2 + 3 })
            {
                AssertSameMessages(Ordered(messages).Take(limit), await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, Limit = limit }));
                AssertSameMessages(Ordered(messages.Where(m => m.Level == 0)).Take(limit),
                    await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, Limit = limit, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 0) } }));
            }

            var from = T0.AddMilliseconds(1234);
            var to = T0.AddMilliseconds(2345);
            AssertSameMessages(Ordered(messages.Where(m => m.Time >= from && m.Time < to && m.Level == 5)),
                await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, From = from, To = to, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 5) } }));

            if (headerMode != LogHeaderMode.Minimal)
            {
                // Hash filter with source verification: reads each candidate twice (verification and payload).
                AssertSameMessages(Ordered(messages.Where(m => m.User == "u3")),
                    await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, FieldFilters = new[] { LogFieldFilter.SourceEquals(1, "u3") } }));
                AssertSameMessages(Ordered(messages.Where(m => m.User == ReadAheadUser(397, headerMode))),
                    await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, FieldFilters = new[] { LogFieldFilter.SourceEquals(1, ReadAheadUser(397, headerMode)) } }));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_ReadAhead_SmallSegmentsAtSameFileOffsets(bool reverse)
    {
        // All segments store their first record at the same file offset, so a window kept from a previous segment would
        // seemingly contain the records of the next one.
        var schema = CreateSchema(LogHeaderMode.Minimal);
        var messages = new List<Msg>();
        using (var writer = CreateWriter(schema))
        {
            for (int s = 0; s < 4; s++)
            {
                for (int i = 0; i < 3; i++)
                {
                    var msg = new Msg { Time = T0.AddSeconds(s * 10 + i), Level = i, User = $"s{s}e{i}" + new string('-', s * 3) };
                    messages.Add(msg);
                    writer.Append(msg);
                }
                await writer.RolloverAsync();
            }
        }
        using var reader = CreateReader(schema);

        IEnumerable<Msg> Ordered(IEnumerable<Msg> source) => reverse ? source.Reverse() : source;
        AssertSameMessages(Ordered(messages), await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse }));
        AssertSameMessages(Ordered(messages.Where(m => m.Level == 2)),
            await reader.QueryAsync<Msg>(new LogQuery { Reverse = reverse, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 2) } }));
    }

#if !CORE_NETSTANDARD2_0
    [Fact]
    public async Task Query_NestedAndAbandonedStreams_DoNotShareCursorState()
    {
        var schema = CreateSchema(LogHeaderMode.Minimal);
        var messages = WriteReadAheadSample(schema);
        using var reader = CreateReader(schema);

        // An abandoned stream must not leave state behind for the next query.
        await foreach (var entry in reader.QueryStreamAsync<Msg>(new LogQuery { Reverse = true }))
        {
            if (entry.Info.Timestamp < T0.AddMilliseconds(ReadAheadTotal - 10)) break;
        }

        int outer = 0;
        await foreach (var entry in reader.QueryStreamAsync<Msg>(new LogQuery { FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 1) } }))
        {
            Assert.Equal(messages[outer * 10 + 1].User, entry.Payload.User);
            if (outer % 50 == 0)
            {
                // A nested query while the outer one is suspended in the middle of its window.
                AssertSameMessages(messages.Where(m => m.Level == 2).Reverse().Take(5),
                    await reader.QueryAsync<Msg>(new LogQuery { Reverse = true, Limit = 5, FieldFilters = new[] { LogFieldFilter.ValueEquals(0, 2) } }));
            }
            outer++;
        }
        Assert.Equal(ReadAheadTotal / 10, outer);
    }
#endif

    [Fact]
    public async Task TryRead_LastEntryAndBeyondEnd()
    {
        var schema = CreateSchema();
        using var writer = CreateWriter(schema);
        writer.Append(new Msg { Time = T0, Level = 1, User = "a" });
        var last = await writer.AppendAsync(new Msg { Time = T0.AddSeconds(1), Level = 2, User = new string('z', 5000) });
        using var reader = CreateReader(schema);

        var (found, entry) = await reader.TryReadAsync<Msg>(last);
        Assert.True(found);
        Assert.Equal(5000, entry.Payload.User.Length);
        Assert.False((await reader.TryReadAsync<Msg>(new LogEntryId(last.SegmentSequence, last.EntryIndex + 1))).found);
        Assert.False((await reader.TryReadAsync<Msg>(new LogEntryId(last.SegmentSequence, uint.MaxValue))).found);

        var next = await writer.AppendAsync(new Msg { Time = T0.AddSeconds(2), Level = 3, User = "b" });
        Assert.Equal("b", (await reader.TryReadAsync<Msg>(next)).entry.Payload.User);
        Assert.Equal(5000, (await reader.TryReadAsync<Msg>(last)).entry.Payload.User.Length);
    }
}

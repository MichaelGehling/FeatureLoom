using FeatureLoom.Collections;
using FeatureLoom.Extensions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Serialization
{
    /// <summary>
    /// Reading from and writing to long living streams (e.g. network connections), where waiting for more data than needed
    /// would block the communication.
    /// </summary>
    public class JsonLiveStreamTests
    {
        public class Record
        {
            public int id;
            public string name;
            public List<int> values;
        }

        /// <summary>
        /// Delivers the written chunks one by one and never ends on its own. Synchronous reads fail, because they would block a thread.
        /// </summary>
        private sealed class LiveStream : Stream
        {
            private readonly ConcurrentQueue<object> chunks = new ConcurrentQueue<object>();
            private readonly SemaphoreSlim available = new SemaphoreSlim(0);
            private byte[] current;
            private int currentPos;
            public volatile int LastRequestedCount;
            public volatile int NumReads;

            public LiveStream Send(string text) => Send(Encoding.UTF8.GetBytes(text));
            public LiveStream Send(byte[] data) => Enqueue(data);
            public LiveStream End() => Enqueue(Array.Empty<byte>());
            public LiveStream Fail(Exception e) => Enqueue(e);

            private LiveStream Enqueue(object chunk)
            {
                chunks.Enqueue(chunk);
                available.Release();
                return this;
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                LastRequestedCount = count;
                NumReads++;
                if (current == null)
                {
                    await available.WaitAsync(cancellationToken).ConfigureAwait(false);
                    chunks.TryDequeue(out object chunk);
                    if (chunk is Exception e) throw e;
                    current = (byte[])chunk;
                    currentPos = 0;
                }
                int n = Math.Min(count, current.Length - currentPos);
                Array.Copy(current, currentPos, buffer, offset, n);
                currentPos += n;
                if (currentPos == current.Length) current = null;
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous read");
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private const int INITIAL_BUFFER_SIZE = 16 * 1024;

        private static JsonDeserializer CreateDeserializer(bool jsonLines = true, Action<JsonDeserializer.Settings> configure = null)
        {
            var settings = new JsonDeserializer.Settings
            {
                initialBufferSize = INITIAL_BUFFER_SIZE,
                logCatchedExceptions = false
            };
            if (jsonLines) settings.inputFormat = JsonDeserializer.Settings.InputFormat.JsonLines;
            configure?.Invoke(settings);
            return new JsonDeserializer(settings);
        }

        /// <summary>Fails instead of hanging, if the deserializer waits for data that never arrives.</summary>
        private static async Task<T> WithTimeout<T>(Func<Task<T>> action)
        {
            var task = Task.Run(action);
            Assert.True(await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) == task, "Waits for data that isn't needed");
            return await task;
        }

        private static Task<(bool success, Record record)> ReadNext(JsonDeserializer deserializer) => WithTimeout(async () =>
        {
            Assert.True(await deserializer.IsAnyDataLeftAsync(true));
            bool success = deserializer.TryDeserialize(out Record record);
            return (success, record);
        });

        private static string CreateRecord(int id, int nameLength) => $"{{\"id\":{id},\"name\":\"{new string('x', nameLength)}\"}}\n";

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CompleteRecordAtBufferEnd_DoesNotWaitForTheNextOne(bool jsonLines)
        {
            // The second record starts behind 80 % of the buffer, where the buffer is usually compacted.
            var stream = new LiveStream().Send(CreateRecord(1, 14000) + CreateRecord(2, 10));
            var deserializer = CreateDeserializer(jsonLines);
            deserializer.SetDataSource(stream);

            for (int i = 1; i <= 2; i++)
            {
                var (success, record) = await ReadNext(deserializer);
                Assert.True(success);
                Assert.Equal(i, record.id);
            }

            // The buffer must still be usable for records that don't fit into its remaining space.
            stream.Send(CreateRecord(3, 10000));
            var next = await ReadNext(deserializer);
            Assert.True(next.success);
            Assert.Equal(3, next.record.id);
            Assert.Equal(10000, next.record.name.Length);
        }

        [Fact]
        public async Task SettingTheSameLiveStreamAgain_DoesNotWaitForTheNextRecord()
        {
            var stream = new LiveStream().Send(CreateRecord(1, 10) + CreateRecord(2, 10));
            var deserializer = CreateDeserializer();

            for (int i = 1; i <= 2; i++)
            {
                var (success, record) = await WithTimeout(() => deserializer.TryDeserializeAsync<Record>(stream));
                Assert.True(success);
                Assert.Equal(i, record.id);
            }
        }

        [Theory]
        [InlineData("{\"id\":1,\"values\":[1,2\n")]
        [InlineData("{\"id\":1\n")]
        [InlineData("{\"id\":1,\"name\":\"abc\n")]
        [InlineData("{\"id\":broken}\n")]
        [InlineData("[\n")]
        public async Task BrokenLine_FailsWithoutWaitingForTheNextOne(string brokenLine)
        {
            var stream = new LiveStream().Send(brokenLine);
            var deserializer = CreateDeserializer();
            deserializer.SetDataSource(stream);

            var (success, _) = await ReadNext(deserializer);
            Assert.False(success);

            stream.Send(CreateRecord(2, 10));
            var next = await ReadNext(deserializer);
            Assert.True(next.success);
            Assert.Equal(2, next.record.id);
        }

        [Fact]
        public async Task LineBreaksWithinValue_AreOnlyWhitespaceWithoutJsonLines()
        {
            const string firstPart = "{\n\"id\":1,\n";
            const string secondPart = "\"values\":[1,\r\n2]\n}\n";

            // The value is awaited completely, although each part ends with a line feed.
            var stream = new LiveStream().Send(firstPart);
            var deserializer = CreateDeserializer(jsonLines: false);
            deserializer.SetDataSource(stream);
            var waiting = ReadNext(deserializer);
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);
            stream.Send(secondPart);
            var (success, record) = await waiting;
            Assert.True(success);
            Assert.Equal(1, record.id);
            Assert.Equal(new[] { 1, 2 }, record.values);

            // With JSON Lines, the first line feed ends the value.
            deserializer = CreateDeserializer(jsonLines: true);
            deserializer.SetDataSource(new LiveStream().Send(firstPart));
            Assert.False((await ReadNext(deserializer)).success);
        }

        [Theory]
        [InlineData(typeof(int), "12 ", false)]
        [InlineData(typeof(ulong), "12\n", true)]
        [InlineData(typeof(double), "-1.5e3\n", false)]
        [InlineData(typeof(decimal), "1.25\n", true)]
        [InlineData(typeof(Record), "{\"id\":1}\n", false)]
        [InlineData(typeof(Record), "{\"values\":[1,2]}\n", true)]
        [InlineData(typeof(Dictionary<string, double>), "{\"a\":1.5}\n", false)]
        [InlineData(typeof(object), "{\"a\":[1,2.5,true,null]}\n", true)]
        [InlineData(typeof(JsonFragment), "{\"a\":[1,2.5,true,null]}\n", false)]
        [InlineData(typeof(bool), "true\n", true)]
        public async Task CompleteValue_IsReadWithoutWaitingForMoreData(Type type, string json, bool useTryDeserializeAsync)
        {
            // Numbers look ahead, which must not wait for data behind the value.
            foreach (bool jsonLines in new[] { true, false })
            {
                if (jsonLines && !json.EndsWith("\n")) continue;
                var stream = new LiveStream();
                var deserializer = CreateDeserializer(jsonLines);
                deserializer.SetDataSource(stream);
                for (int i = 0; i < 3; i++)
                {
                    stream.Send(json);
                    bool success = await WithTimeout(async () =>
                    {
                        if (useTryDeserializeAsync && type == typeof(Record)) return (await deserializer.TryDeserializeAsync<Record>()).success;
                        return await deserializer.IsAnyDataLeftAsync(true) && deserializer.TryDeserialize(type, out object _);
                    });
                    Assert.True(success);
                }
            }
        }

        [Theory]
        [InlineData("{\"id\":broken}\n")]
        [InlineData("{\"values\":[1,2}]\n")]
        [InlineData("{\"id\":1]\n")]
        [InlineData("[1}\n")]
        public async Task BrokenValueWithoutJsonLines_FailsWithoutWaitingAndCanBeSkipped(string broken)
        {
            var stream = new LiveStream().Send(broken + CreateRecord(2, 10));
            var deserializer = CreateDeserializer(jsonLines: false);
            deserializer.SetDataSource(stream);
            Assert.False((await ReadNext(deserializer)).success);
            deserializer.SkipBufferUntil("\n", true, out bool found);
            Assert.True(found);
            Assert.Equal(2, (await ReadNext(deserializer)).record.id);
        }

        [Fact]
        public async Task BrokenLineAtBufferEnd_FailsWithoutWaitingForTheNextOne()
        {
            var stream = new LiveStream().Send(CreateRecord(1, 14000) + "{\"id\":2,\"values\":[1,2\n");
            var deserializer = CreateDeserializer();
            deserializer.SetDataSource(stream);

            Assert.True((await ReadNext(deserializer)).success);
            Assert.False((await ReadNext(deserializer)).success);

            stream.Send(CreateRecord(3, 10));
            Assert.Equal(3, (await ReadNext(deserializer)).record.id);
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ValueLargerThanMaxBufferSize_Fails(bool jsonLines, bool rethrow)
        {
            const int MAX = 40_000;
            // The too large value isn't complete yet, so the failure must be reported without waiting for its end.
            var stream = new LiveStream().Send(CreateRecord(1, MAX - 1000) + "{\"id\":2,\"name\":\"" + new string('x', MAX));
            var deserializer = CreateDeserializer(jsonLines, s =>
            {
                s.maxBufferSize = MAX;
                s.rethrowExceptions = rethrow;
            });
            deserializer.SetDataSource(stream);

            var (success, record) = await ReadNext(deserializer);
            Assert.True(success);
            Assert.Equal(MAX - 1000, record.name.Length);

            if (rethrow) await Assert.ThrowsAsync<InvalidDataException>(() => ReadNext(deserializer));
            else Assert.False((await ReadNext(deserializer)).success);

            // Reading continues within the value. JSON Lines finds the next line after some more failures.
            for (int i = 0; i < 5; i++) stream.Send(new string('x', MAX));
            stream.Send("\"}\n" + CreateRecord(3, 10));
            int failures = 0;
            while (jsonLines)
            {
                try
                {
                    (success, record) = await ReadNext(deserializer);
                    if (success) break;
                }
                catch (Exception) when (rethrow) { }
                Assert.True(++failures < 10);
            }
            if (jsonLines) Assert.Equal(3, record.id);
            else Assert.True(await WithTimeout(() => deserializer.IsAnyDataLeftAsync(true)));
            Assert.True(stream.LastRequestedCount <= MAX);
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void MaxBufferSize_AppliesToSynchronousReading(bool jsonLines, bool checkDataLeft)
        {
            const int MAX = 40_000;
            string blankLines = new string('\n', 2 * MAX);
            var bytes = Encoding.UTF8.GetBytes(CreateRecord(1, MAX - 1000) + blankLines + CreateRecord(2, 3 * MAX) + CreateRecord(3, 10));
            var deserializer = CreateDeserializer(jsonLines, s => s.maxBufferSize = MAX);
            deserializer.SetDataSource(new MemoryStream(bytes));

            Assert.True(deserializer.TryDeserialize(out Record record));
            Assert.Equal(1, record.id);
            if (checkDataLeft) Assert.True(deserializer.IsAnyDataLeft(true));
            Assert.False(deserializer.TryDeserialize(out record));

            // The rest of the value can be skipped explicitly in any format.
            deserializer.SkipBufferUntil("\n", true, out bool found);
            Assert.True(found);
            if (checkDataLeft) Assert.True(deserializer.IsAnyDataLeft(true));
            Assert.True(deserializer.TryDeserialize(out record));
            Assert.Equal(3, record.id);
            Assert.False(deserializer.IsAnyDataLeft());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BrokenLineLargerThanBuffer_IsSkippedAtOnce(bool skipExplicitly)
        {
            string brokenLine = "{\"id\":broken,\"name\":\"" + new string('x', 5 * INITIAL_BUFFER_SIZE) + "\"}";
            var bytes = Encoding.UTF8.GetBytes(brokenLine + "\n" + CreateRecord(2, 10) + brokenLine);
            var deserializer = CreateDeserializer();
            deserializer.SetDataSource(new MemoryStream(bytes));

            Assert.False(deserializer.TryDeserialize(out Record record));
            if (skipExplicitly)
            {
                // Only skips the line feed of the broken line, not the next line.
                deserializer.SkipBufferUntil("\n", true, out bool found);
                Assert.True(found);
            }
            Assert.True(deserializer.TryDeserialize(out record));
            Assert.Equal(2, record.id);

            // The last line has no line feed.
            Assert.False(deserializer.TryDeserialize(out record));
            Assert.False(deserializer.IsAnyDataLeft());
        }

        [Fact]
        public void MaxBufferSize_DoesNotApplyToStrings()
        {
            var deserializer = CreateDeserializer(true, s => s.maxBufferSize = INITIAL_BUFFER_SIZE);
            Assert.True(deserializer.TryDeserialize(CreateRecord(1, 50_000), out Record record));
            Assert.Equal(50_000, record.name.Length);
        }

        public class FailingItem
        {
            public string Fails => throw new InvalidOperationException("not serializable");
        }

        public class FailingRecord
        {
            // Large enough to be written in several chunks before the serialization fails.
            public object[] items = Enumerable.Repeat<object>(new string('x', 1000), 300).Append(new FailingItem()).ToArray();
        }

        private static JsonSerializer CreateJsonLinesSerializer() => new JsonSerializer(new JsonSerializer.Settings
        {
            formatting = JsonSerializer.JsonFormatting.JsonLines,
            dataSelection = JsonSerializer.DataSelection.PublicFieldsAndProperties
        });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FailedSerialization_OnlyBreaksItsOwnLine(bool async)
        {
            var serializer = CreateJsonLinesSerializer();
            var stream = new MemoryStream();
            foreach (object item in new object[] { new Record { id = 1 }, new FailingRecord(), new Record { id = 2 } })
            {
                if (item is FailingRecord)
                {
                    if (async) await Assert.ThrowsAnyAsync<Exception>(() => serializer.SerializeAsync(stream, item));
                    else Assert.ThrowsAny<Exception>(() => serializer.Serialize(stream, item));
                }
                else if (async) await serializer.SerializeAsync(stream, item);
                else serializer.Serialize(stream, item);
            }

            string[] lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n');
            Assert.Equal(4, lines.Length); // The third line ends with a line feed, so the last element is empty
            Assert.Contains("\"id\":1", lines[0]);
            Assert.StartsWith("{", lines[1]);
            Assert.Contains("\"id\":2", lines[2]);
            Assert.Equal("", lines[3]);

            stream.Position = 0;
            var deserializer = CreateDeserializer();
            deserializer.SetDataSource(stream);
            Assert.Equal(1, (await ReadNext(deserializer)).record.id);
            Assert.False((await ReadNext(deserializer)).success);
            Assert.Equal(2, (await ReadNext(deserializer)).record.id);
        }

        public class FragmentHolder
        {
            public JsonFragment fragment;
            public int id;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void FormattedJsonFragment_StaysInItsLine(bool utf8)
        {
            string json = "{\r\n  \"text\": \"a\\nb\",\r\n  \"x\": 1\n}\n";
            var fragment = utf8 ? new JsonFragment(Encoding.UTF8.GetBytes(json)) : new JsonFragment(json);
            var holder = new FragmentHolder { fragment = fragment, id = 7 };

            string line = CreateJsonLinesSerializer().Serialize(holder);
            Assert.Equal(line.Length - 1, line.IndexOf('\n'));
            Assert.DoesNotContain("\r", line);
            Assert.Contains("\"a\\nb\"", line);

            // The fragment itself isn't changed, and other formats keep its formatting.
            Assert.Contains("\"x\": 1\n}", new JsonSerializer().Serialize(holder));
        }

        [Theory]
        [InlineData(true, true, false)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(false, false, false)]
        [InlineData(true, true, true)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        public async Task JsonFragmentLargerThanWriteBuffer_IsWrittenCompletely(bool utf8, bool jsonLines, bool async)
        {
            // Also covers line breaks at any position relative to vectorized blocks, and multi-byte characters.
            var sb = new StringBuilder("[\r\n");
            for (int i = 0; i < 5000; i++) sb.Append(new string(' ', i % 70)).Append(i).Append(i % 3 == 0 ? ",\r\n" : ",\n\n").Append("\"ä€😀\\n\",");
            string json = sb.Append("0\n]").ToString();
            var fragment = utf8 ? new JsonFragment(Encoding.UTF8.GetBytes(json)) : new JsonFragment(json);
            var serializer = jsonLines ? CreateJsonLinesSerializer() : new JsonSerializer();

            var stream = new MemoryStream();
            for (int i = 0; i < 2; i++)
            {
                if (async) await serializer.SerializeAsync(stream, new FragmentHolder { fragment = fragment, id = 7 });
                else serializer.Serialize(stream, new FragmentHolder { fragment = fragment, id = 7 });
            }

            string expected = jsonLines ? json.Replace('\n', ' ').Replace('\r', ' ') : json;
            string written = Encoding.UTF8.GetString(stream.ToArray());
            Assert.Equal(2, written.Split(new[] { expected }, StringSplitOptions.None).Length - 1);
            if (jsonLines) Assert.Equal(2, written.Count(c => c == '\n'));
        }

        [Fact]
        public void FailingLargeJsonFragment_WritesNothingIfNoChunkWasWritten()
        {
            var serializer = CreateJsonLinesSerializer();
            var stream = new MemoryStream();
            var fragment = new JsonFragment("\"" + new string('a', 50_000) + "\uD83D\"");

            Assert.ThrowsAny<Exception>(() => serializer.Serialize(stream, fragment));
            Assert.Equal(0, stream.Length);

            serializer.Serialize(stream, 42);
            Assert.Equal("42\n", Encoding.UTF8.GetString(stream.ToArray()));
        }

        public sealed class RawJsonTarget
        {
            public string json;
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
#if !CORE_NETSTANDARD2_0
        [InlineData(3)]
#endif
        public void RawJsonOfCustomTypeWriter_StaysInItsLine(int variant)
        {
            var settings = new JsonSerializer.Settings { formatting = JsonSerializer.JsonFormatting.JsonLines };
            settings.ConfigureType<RawJsonTarget>(ts => ts.SetCustomTypeWriter(prep => prep.PrepareValueWriter<RawJsonTarget>((value, item) =>
            {
                switch (variant)
                {
                    case 0: value.WriteRawJson(item.json); break;
                    case 1: value.WriteRawJson(new JsonFragment(item.json)); break;
                    case 2: value.WriteRawJson(new TextSegment(item.json)); break;
#if !CORE_NETSTANDARD2_0
                    case 3: value.WriteRawJson(item.json.AsSpan()); break;
#endif
                }
            })));
            Assert.Equal("[1,  2]\n", new JsonSerializer(settings).Serialize(new RawJsonTarget { json = "[1,\n 2]" }));
        }
    }
}

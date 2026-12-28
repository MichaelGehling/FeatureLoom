using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureLoom.LogStorage;
using FeatureLoom.Serialization;
using Xunit;

namespace FeatureLoom.Tests.LogStorage;

// SelectiveLogEntryCodec, also together with other codecs in the same log.
public class LogSelectiveCodecTests : LogStorageTestBase
{
    public class Sample
    {
        public int SensorId { get; set; }
        public double Value { get; set; }
        public DateTime Time { get; set; }
        public List<string> Tags { get; set; }
        public string NotStored { get; set; }
    }

    public class Text
    {
        public string Value { get; set; }
    }

    public class Unregistered
    {
        public string Name { get; set; }
        public int Number { get; set; }
    }

    private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly LogIndexSchema schema = new LogIndexSchema(fields: new[] { new LogFieldDefinition("sensor", LogFieldKind.Raw, 1) }, typeIdSize: 1);

    private LogPayloadTypeRegistry CreateRegistry()
    {
        var codec = new SelectiveLogEntryCodec<Sample>(new SelectiveSerializer<Sample>(() => new Sample())
            .Member(1, s => s.SensorId, (s, v) => s.SensorId = v)
            .Member(2, s => s.Value, (s, v) => s.Value = v)
            .Member(3, s => s.Time, (s, v) => s.Time = v)
            .Member(4, s => s.Tags, (s, v) => s.Tags = v));
        var registry = new LogPayloadTypeRegistry(schema, LogPayloadTypeMap.Load(directory));
        registry.Register(new LogPayloadType<Sample>(codec, "sample").Timestamp(s => s.Time).Field("sensor", s => (ulong)s.SensorId));
        registry.Register(new LogPayloadType<Text>(
            (t, stream) => { var bytes = System.Text.Encoding.UTF8.GetBytes(t.Value); stream.Write(bytes, 0, bytes.Length); },
            bytes => new Text { Value = System.Text.Encoding.UTF8.GetString(bytes.ToArray()) },
            "text"));
        return registry;
    }

    [Fact]
    public async Task SelectiveDelegateAndDefaultCodec_WorkInTheSameLog()
    {
        const int Count = 30;
        using (var writer = new LogWriter(new LogStorageOptions { Directory = directory, Schema = schema, Maintenance = { AutoRun = false } }, CreateRegistry()))
        {
            for (int i = 0; i < Count; i++)
            {
                writer.Append(new Sample { SensorId = i % 3, Value = i / 10.0, Time = T0.AddSeconds(i), Tags = i % 2 == 0 ? new List<string> { "t" + i } : null, NotStored = "x" });
                writer.Append(new Text { Value = "text" + i });
                writer.Append(new Unregistered { Name = "name" + i, Number = i });
                if (i == Count / 2) await writer.RolloverAsync();
            }
        }

        using var reader = new LogReader(directory, CreateRegistry());
        var samples = await reader.QueryAsync<Sample>(new LogQuery());
        Assert.Equal(Count, samples.Count);
        for (int i = 0; i < Count; i++)
        {
            var sample = samples[i].Payload;
            Assert.Equal(i % 3, sample.SensorId);
            Assert.Equal(i / 10.0, sample.Value);
            Assert.Equal(T0.AddSeconds(i), sample.Time);
            Assert.Equal(DateTimeKind.Utc, sample.Time.Kind);
            Assert.Equal(i % 2 == 0 ? new[] { "t" + i } : null, sample.Tags);
            Assert.Null(sample.NotStored);
        }
        Assert.Equal(Enumerable.Range(0, Count).Select(i => "text" + i), (await reader.QueryAsync<Text>(new LogQuery())).Select(e => e.Payload.Value));
        Assert.Equal(Enumerable.Range(0, Count).Select(i => ("name" + i, i)), (await reader.QueryAsync<Unregistered>(new LogQuery())).Select(e => (e.Payload.Name, e.Payload.Number)));
    }

    [Fact]
    public void Constructor_RequiresSerializer() => Assert.Throws<ArgumentNullException>(() => new SelectiveLogEntryCodec<Sample>(null));
}

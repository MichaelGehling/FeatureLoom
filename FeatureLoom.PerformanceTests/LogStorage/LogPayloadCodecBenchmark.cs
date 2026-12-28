using BenchmarkDotNet.Attributes;
using FeatureLoom.Collections;
using FeatureLoom.LogStorage;
using FeatureLoom.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FeatureLoom.PerformanceTests.LogStorage;

/// <summary>
/// Size and speed of <see cref="SelectiveLogEntryCodec{T}"/> compared to <see cref="JsonLogEntryCodec{T}"/>, both storing all members.
/// Results are per payload. The payload sizes, also after block compression as in closed segments, are printed during setup.
/// </summary>
[MemoryDiagnoser]
public class LogPayloadCodecBenchmark
{
    /// <summary>Only small primitives.</summary>
    public class Sample
    {
        public DateTime Time { get; set; }
        public int SensorId { get; set; }
        public double Temperature { get; set; }
        public double Humidity { get; set; }
        public double Raw { get; set; }
        public bool IsValid { get; set; }
        public int ErrorCode { get; set; }
    }

    /// <summary>Mostly text.</summary>
    public class Message
    {
        public DateTime Time { get; set; }
        public int Level { get; set; }
        public string User { get; set; }
        public string Text { get; set; }
    }

    /// <summary>One member without a compact form, stored as JSON.</summary>
    public class Tagged
    {
        public int Id { get; set; }
        public double Value { get; set; }
        public List<string> Tags { get; set; }
    }

    private const int Count = 1000;
    private const int SizeCount = 20_000;
    private const int CompressionBlockSize = 64 * 1024;

    [Params("Sample", "Message", "Tagged")]
    public string Payload { get; set; }

    [Params("Json", "Selective")]
    public string Codec { get; set; }

    private Func<int> encodeAll;
    private Func<int> decodeAll;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(1);
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        switch (Payload)
        {
            case "Sample":
                Prepare(i => new Sample
                {
                    Time = t0.AddTicks(i * 1_234_567L),
                    SensorId = i % 50,
                    Temperature = Math.Round(20 + random.NextDouble() * 5, 2),
                    Humidity = Math.Round(40 + random.NextDouble() * 20, 1),
                    Raw = random.NextDouble(),
                    IsValid = i % 20 != 0,
                    ErrorCode = i % 20 == 0 ? 17 : 0
                }, new SelectiveSerializer<Sample>(() => new Sample())
                    .Member(1, s => s.Time, (s, v) => s.Time = v)
                    .Member(2, s => s.SensorId, (s, v) => s.SensorId = v)
                    .Member(3, s => s.Temperature, (s, v) => s.Temperature = v)
                    .Member(4, s => s.Humidity, (s, v) => s.Humidity = v)
                    .Member(5, s => s.Raw, (s, v) => s.Raw = v)
                    .Member(6, s => s.IsValid, (s, v) => s.IsValid = v)
                    .Member(7, s => s.ErrorCode, (s, v) => s.ErrorCode = v));
                break;
            case "Message":
                Prepare(i => new Message
                {
                    Time = t0.AddTicks(i * 1_234_567L),
                    Level = i % 5,
                    User = "user" + (i % 10),
                    Text = $"GET /api/items/{i % 1000} status {(i % 17 == 0 ? 500 : 200)} took {i * 7 % 250} ms trace {unchecked((uint)i * 2654435761u):x8}"
                }, new SelectiveSerializer<Message>(() => new Message())
                    .Member(1, m => m.Time, (m, v) => m.Time = v)
                    .Member(2, m => m.Level, (m, v) => m.Level = v)
                    .Member(3, m => m.User, (m, v) => m.User = v)
                    .Member(4, m => m.Text, (m, v) => m.Text = v));
                break;
            default:
                Prepare(i => new Tagged { Id = i, Value = i / 10.0, Tags = new List<string> { "tag" + (i % 7), "tag" + (i % 11) } },
                    new SelectiveSerializer<Tagged>(() => new Tagged())
                        .Member(1, t => t.Id, (t, v) => t.Id = v)
                        .Member(2, t => t.Value, (t, v) => t.Value = v)
                        .Member(3, t => t.Tags, (t, v) => t.Tags = v));
                break;
        }
    }

    private void Prepare<T>(Func<int, T> create, SelectiveSerializer<T> serializer)
    {
        ILogEntryCodec<T> codec = Codec == "Json" ? new JsonLogEntryCodec<T>() : new SelectiveLogEntryCodec<T>(serializer);
        var items = Enumerable.Range(0, SizeCount).Select(create).ToArray();
        PrintSizes(codec, items);

        var stream = new MemoryStream();
        var encoded = items.Take(Count).Select(item =>
        {
            stream.SetLength(0);
            codec.Encode(item, stream);
            return new ByteSegment(stream.ToArray());
        }).ToArray();

        encodeAll = () =>
        {
            int total = 0;
            for (int i = 0; i < Count; i++)
            {
                stream.SetLength(0);
                codec.Encode(items[i], stream);
                total += (int)stream.Length;
            }
            return total;
        };
        decodeAll = () =>
        {
            int count = 0;
            for (int i = 0; i < encoded.Length; i++)
            {
                if (codec.TryDecode(encoded[i], out _)) count++;
            }
            if (count != Count) throw new InvalidOperationException("Decoding failed.");
            return count;
        };
    }

    private void PrintSizes<T>(ILogEntryCodec<T> codec, T[] items)
    {
        var all = new MemoryStream();
        foreach (var item in items) codec.Encode(item, all);
        string sizes = $"plain {(double)all.Length / items.Length:F1}";
        foreach (var compression in new ILogSegmentCompression[] { LogSegmentCompressions.GZip, LogSegmentCompressions.Zstd })
        {
            var compressed = new MemoryStream();
            for (int offset = 0; offset < all.Length; offset += CompressionBlockSize)
            {
                compression.WriteBlock(all.GetBuffer(), offset, (int)Math.Min(CompressionBlockSize, all.Length - offset), compressed);
            }
            sizes += $", {compression.GetType().Name} {(double)compressed.Length / items.Length:F1}";
        }
        Console.WriteLine($"// Bytes per payload, {Payload} {Codec}: {sizes}");
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int Encode() => encodeAll();

    [Benchmark(OperationsPerInvoke = Count)]
    public int Decode() => decodeAll();
}

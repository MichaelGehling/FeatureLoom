using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using FeatureLoom.Serialization;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FeatureLoom.PerformanceTests.JsonSerializer;

/// <summary>
/// Compares the deserialization performance for double values of different magnitudes and
/// precisions, mirroring <see cref="SerializeDoubleValuesTest"/>.
/// </summary>
[MemoryDiagnoser]
[CsvMeasurementsExporter]
[HtmlExporter]
[MinIterationCount(25)]
[MaxIterationCount(100)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DeserializeDoubleValuesTest
{
    static Serialization.JsonSerializer featureJsonSerializer = SerializerConfigs.CreateFeatureSerializer();
    static JsonDeserializer featureJsonDeserializer = SerializerConfigs.CreateFeatureDeserializer();
    static JsonSerializerOptions systemTextJsonSerializerSettings = SerializerConfigs.CreateSystemTextOptions();

    public static IEnumerable<double> DoubleValues => new double[]
    {
        0.0,
        1.0,
        -1.0,
        123.456,
        3.33,
        0.1,
        1.0 / 3.0,
        1e-7,
        1e21,
        12345678.9,
        1234567890123456.0,
        double.Epsilon,
        double.MaxValue,
        double.MinValue,
    };

    [ParamsSource(nameof(DoubleValues))]
    public double value;

    private double[] array;

    MemoryStream featureStream_Single = new MemoryStream();
    MemoryStream featureStream_Array = new MemoryStream();
    MemoryStream featureStream_Members = new MemoryStream();

    [GlobalSetup]
    public void Setup()
    {
        array = new double[BenchmarkSettings.ArraySize];
        for (int i = 0; i < array.Length; i++) array[i] = value;

        var records = new DoubleRecord[BenchmarkSettings.ArraySize / 8];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new DoubleRecord { A = value, B = value, C = value, D = value, E = value, F = value, G = value, H = value };
        }

        featureJsonSerializer.Serialize(featureStream_Single, value);
        featureJsonSerializer.Serialize(featureStream_Array, array);
        featureJsonSerializer.Serialize(featureStream_Members, records);

        SampleOutput.Collect($"Double({value:R})", value, featureJsonSerializer, systemTextJsonSerializerSettings);
    }


    [BenchmarkCategory("Single")]
    [Benchmark(OperationsPerInvoke = BenchmarkSettings.Iterations)]
    public void DeserializeDouble_Single_Feature()
    {
        for (int i = 0; i < BenchmarkSettings.Iterations; i++)
        {
            featureStream_Single.Position = 0;
            featureJsonDeserializer.TryDeserialize(featureStream_Single, out double result);
        }
    }

    [BenchmarkCategory("Single")]
    [Benchmark(Baseline = true, OperationsPerInvoke = BenchmarkSettings.Iterations)]
    public void DeserializeDouble_Single_SystemText()
    {
        for (int i = 0; i < BenchmarkSettings.Iterations; i++)
        {
            featureStream_Single.Position = 0;
            double result = System.Text.Json.JsonSerializer.Deserialize<double>(featureStream_Single, systemTextJsonSerializerSettings);
        }
    }

#if NET6_0_OR_GREATER
    [BenchmarkCategory("Single")]
    [Benchmark(OperationsPerInvoke = BenchmarkSettings.Iterations)]
    public void DeserializeDouble_Single_SpanJson()
    {
        for (int i = 0; i < BenchmarkSettings.Iterations; i++)
        {
            featureStream_Single.Position = 0;
            double result = SerializerConfigs.DeserializeWithSpanJson<double>(featureStream_Single);
        }
    }
#endif

    [BenchmarkCategory("Array")]
    [Benchmark(OperationsPerInvoke = BenchmarkSettings.ArrayIterations)]
    public void DeserializeDouble_Array_Feature()
    {
        for (int i = 0; i < BenchmarkSettings.ArrayIterations; i++)
        {
            featureStream_Array.Position = 0;
            featureJsonDeserializer.TryDeserialize(featureStream_Array, out double[] result);
        }
    }

    [BenchmarkCategory("Array")]
    [Benchmark(Baseline = true, OperationsPerInvoke = BenchmarkSettings.ArrayIterations)]
    public void DeserializeDouble_Array_SystemText()
    {
        for (int i = 0; i < BenchmarkSettings.ArrayIterations; i++)
        {
            featureStream_Array.Position = 0;
            double[] result = System.Text.Json.JsonSerializer.Deserialize<double[]>(featureStream_Array, systemTextJsonSerializerSettings);
        }
    }

#if NET6_0_OR_GREATER
    [BenchmarkCategory("Array")]
    [Benchmark(OperationsPerInvoke = BenchmarkSettings.ArrayIterations)]
    public void DeserializeDouble_Array_SpanJson()
    {
        for (int i = 0; i < BenchmarkSettings.ArrayIterations; i++)
        {
            featureStream_Array.Position = 0;
            double[] result = SerializerConfigs.DeserializeWithSpanJson<double[]>(featureStream_Array);
        }
    }
#endif

    /// <summary>
    /// Object with several double members. Unlike the array case, which uses the bulk number
    /// reader, every member goes through the scalar double reader.
    /// </summary>
    public class DoubleRecord
    {
        public double A { get; set; }
        public double B { get; set; }
        public double C { get; set; }
        public double D { get; set; }
        public double E { get; set; }
        public double F { get; set; }
        public double G { get; set; }
        public double H { get; set; }
    }

    [BenchmarkCategory("Members")]
    [Benchmark(OperationsPerInvoke = BenchmarkSettings.ArrayIterations)]
    public void DeserializeDouble_Members_Feature()
    {
        for (int i = 0; i < BenchmarkSettings.ArrayIterations; i++)
        {
            featureStream_Members.Position = 0;
            featureJsonDeserializer.TryDeserialize(featureStream_Members, out DoubleRecord[] result);
        }
    }

    [BenchmarkCategory("Members")]
    [Benchmark(Baseline = true, OperationsPerInvoke = BenchmarkSettings.ArrayIterations)]
    public void DeserializeDouble_Members_SystemText()
    {
        for (int i = 0; i < BenchmarkSettings.ArrayIterations; i++)
        {
            featureStream_Members.Position = 0;
            DoubleRecord[] result = System.Text.Json.JsonSerializer.Deserialize<DoubleRecord[]>(featureStream_Members, systemTextJsonSerializerSettings);
        }
    }
}

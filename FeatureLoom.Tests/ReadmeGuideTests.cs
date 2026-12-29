using FeatureLoom.DependencyInversion;
using FeatureLoom.Helpers;
using FeatureLoom.LogStorage;
using FeatureLoom.MessageFlow;
using FeatureLoom.Serialization;
using FeatureLoom.Synchronization;
using FeatureLoom.Time;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom;

/// <summary>
/// Runs the examples of the "Five-minute tour" in the root README.md. Keep both in sync: the example code is copied
/// verbatim where possible (Console output is replaced by assertions).
/// </summary>
public class ReadmeGuideTests
{
    public class Order
    {
        public int Id { get; set; }
        public string Customer { get; set; }
    }

    public class MachineEvent
    {
        public string Machine { get; set; }
        public string Text { get; set; }
    }

    public class Settings
    {
        public TimeSpan Timeout { get; set; }
    }

    [Fact]
    public void Tour_MessageFlow()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var sender = new Sender<string>();
        var receiver = new QueueReceiver<string>();
        sender.ConnectTo(receiver);

        sender.Send("System started");
        Assert.True(receiver.TryReceive(out string message));
        Assert.Equal("System started", message);
    }

    [Fact]
    public void Tour_Json()
    {
        using var testContext = TestHelper.PrepareTestContext();
        var order = new Order { Id = 42, Customer = "ACME" };

        var serializer = new JsonSerializer();
        var deserializer = new JsonDeserializer();

        string json = serializer.Serialize(order);
        Assert.True(deserializer.TryDeserialize(json, out Order copy));
        Assert.Equal(42, copy.Id);
        Assert.Equal("ACME", copy.Customer);
    }

    [Fact]
    public async Task Tour_LogStorage()
    {
        using var testContext = TestHelper.PrepareTestContext();
        // The README uses the relative path "logs/machines".
        string directory = Path.Combine(Path.GetTempPath(), "FeatureLoomReadme", Guid.NewGuid().ToString("N"));
        try
        {
            var texts = new List<string>();
            using (var writer = new LogWriter(directory))
            {
                writer.Append(new MachineEvent { Machine = "press-1", Text = "started" });

                using var reader = new LogReader(directory);
                foreach (var entry in await reader.QueryAsync<MachineEvent>()) texts.Add(entry.Payload.Text);
            }
            Assert.Equal("started", Assert.Single(texts));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Tour_Synchronization()
    {
        using var testContext = TestHelper.PrepareTestContext();
        int counter = 0;

        var microLock = new MicroLock();
        using (microLock.Lock()) { counter++; }

        var featureLock = new FeatureLock();
        using (await featureLock.LockAsync()) { await Task.Yield(); counter++; }

        Assert.Equal(2, counter);
    }

    [Fact]
    public void Tour_Services()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Service<Settings>.Instance.Timeout = 5.Seconds();

        Assert.Equal(TimeSpan.FromSeconds(5), Service<Settings>.Instance.Timeout);
    }
}

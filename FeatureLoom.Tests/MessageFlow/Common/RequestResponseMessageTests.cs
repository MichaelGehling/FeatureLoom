using FeatureLoom.Helpers;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.MessageFlow;

public class RequestResponseMessageTests
{
    [Fact]
    public void RequestMessageCarriesContentAndId()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var request = new RequestMessage<string>("payload", 42);
        Assert.Equal("payload", request.Content);
        Assert.Equal(42, request.RequestId);
        string implicitContent = request;
        Assert.Equal("payload", implicitContent);

        request.Content = "changed";
        request.RequestId = 43;
        Assert.Equal("changed", request.Content);
        Assert.Equal(43, request.RequestId);
    }

    [Fact]
    public void RequestMessageGeneratesIdsAndSupportsSerializationConstructor()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var a = new RequestMessage<int>(1);
        var b = new RequestMessage<int>(1);
        Assert.NotEqual(a.RequestId, b.RequestId);

        var empty = new RequestMessage<int>();
        Assert.Equal(0, empty.Content);
        Assert.Equal(0, empty.RequestId);
    }

    [Fact]
    public void CreateResponseCopiesRequestId()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var request = new RequestMessage<int>(5, 1234);
        ResponseMessage<string> response = request.CreateResponse("five");

        Assert.Equal("five", response.Content);
        Assert.Equal(1234, response.RequestId);
    }

    [Fact]
    public void ResponseMessageCarriesContentAndId()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var response = new ResponseMessage<int>(7, 99);
        Assert.Equal(7, response.Content);
        Assert.Equal(99, response.RequestId);
        int implicitContent = response;
        Assert.Equal(7, implicitContent);

        var empty = new ResponseMessage<int>();
        Assert.Equal(0, empty.RequestId);
        empty.Content = 8;
        empty.RequestId = 100;
        Assert.Equal(8, empty.Content);
        Assert.Equal(100, empty.RequestId);
    }

    [Fact]
    public async Task SendResponseOverloadsWithWrappedResponseSendItUnchanged()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var untyped = new Sender();
        var untypedSink = new QueueReceiver<object>();
        untyped.ConnectTo(untypedSink);
        var typed = new Sender<IResponseMessage<int>>();
        var typedSink = new QueueReceiver<IResponseMessage<int>>();
        typed.ConnectTo(typedSink);

        IResponseMessage<int> r1 = new ResponseMessage<int>(1, 11);
        IResponseMessage<int> r2 = new ResponseMessage<int>(2, 22);
        IResponseMessage<int> r3 = new ResponseMessage<int>(3, 33);
        IResponseMessage<int> r4 = new ResponseMessage<int>(4, 44);

        untyped.SendResponse(r1);
        await untyped.SendResponseAsync(r2);
        typed.SendResponse(r3);
        await typed.SendResponseAsync(r4);
        typed.SendResponse(5, 55);

        Assert.Equal(new object[] { r1, r2 }, MessageFlowTestContracts.Drain(untypedSink));
        var typedReceived = MessageFlowTestContracts.Drain(typedSink);
        Assert.Equal(3, typedReceived.Length);
        Assert.Same(r3, typedReceived[0]);
        Assert.Same(r4, typedReceived[1]);
        Assert.Equal(5, typedReceived[2].Content);
        Assert.Equal(55, typedReceived[2].RequestId);
    }
}

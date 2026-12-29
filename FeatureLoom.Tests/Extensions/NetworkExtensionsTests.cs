using FeatureLoom.Helpers;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Extensions;

public class NetworkExtensionsTests
{
    [Fact]
    public async Task ResolveToIpAddressAsync_WithoutDns_ParsesIpAddresses()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(IPAddress.Loopback, await "127.0.0.1".ResolveToIpAddressAsync(false));
        Assert.Equal(IPAddress.Parse("192.168.1.20"), await "192.168.1.20".ResolveToIpAddressAsync(false));
        Assert.Equal(IPAddress.IPv6Loopback, await "::1".ResolveToIpAddressAsync(false));
    }

    [Fact]
    public async Task ResolveToIpAddressAsync_WithoutDns_ReturnsNullForHostNames()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Null(await "localhost".ResolveToIpAddressAsync(false));
        Assert.Null(await "not an address".ResolveToIpAddressAsync(false));
        Assert.Null(await "".ResolveToIpAddressAsync(false));
    }

    [Fact]
    public async Task ResolveToIpAddressAsync_WithDns_ResolvesLocalhost()
    {
        using var testContext = TestHelper.PrepareTestContext();

        IPAddress address = await "localhost".ResolveToIpAddressAsync();
        Assert.NotNull(address);
        Assert.True(IPAddress.IsLoopback(address));
    }

    [Fact]
    public async Task ResolveToIpAddressAsync_WithDns_ReturnsIpLiteralsUnchanged()
    {
        using var testContext = TestHelper.PrepareTestContext();

        // An IP literal must not be replaced by the first address of a reverse/forward lookup.
        Assert.Equal(IPAddress.Loopback, await "127.0.0.1".ResolveToIpAddressAsync(true));
        Assert.Equal(IPAddress.IPv6Loopback, await "::1".ResolveToIpAddressAsync(true));
        Assert.Equal(IPAddress.Parse("192.0.2.1"), await "192.0.2.1".ResolveToIpAddressAsync(true));
    }
}

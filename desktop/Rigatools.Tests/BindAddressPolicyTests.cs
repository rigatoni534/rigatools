using System.Net;
using Rigatools.Core.Server;

namespace Rigatools.Tests;

public sealed class BindAddressPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.53")]
    [InlineData("100.64.0.1")]
    [InlineData("100.101.102.103")]
    [InlineData("100.127.255.254")]
    public void LoopbackAndTailscaleAddresses_AreAllowed(string address)
    {
        var decision = BindAddressPolicy.Resolve(new ServerOptions { BindAddress = address, Port = 0 });

        Assert.True(decision.Kind is BindKind.Loopback or BindKind.Tailscale);
        Assert.Equal(IPAddress.Parse(address), decision.Address);
    }

    [Fact]
    public void LanAddress_IsRefused()
    {
        var error = Assert.Throws<BindRejectedException>(() =>
            BindAddressPolicy.Resolve(new ServerOptions { BindAddress = "192.168.1.50", Port = 6767 }));

        Assert.Contains("Refusing to bind", error.Message);
    }

    [Fact]
    public void LanAddress_IsAllowedWhenForced()
    {
        var decision = BindAddressPolicy.Resolve(new ServerOptions
        {
            BindAddress = "192.168.1.50",
            Port = 6767,
            ForceBind = true,
        });

        Assert.Equal(BindKind.Forced, decision.Kind);
        Assert.Contains("Forced bind", decision.Warning);
    }

    [Fact]
    public async Task ServerRefusesToStart_OnLanAddress()
    {
        await using var server = new RigatoolsServer(new ServerOptions
        {
            Port = 0,
            BindAddress = "192.168.1.50",
            Token = TokenStore.CreateToken(),
        });

        await Assert.ThrowsAsync<BindRejectedException>(() => server.StartAsync());
    }

    [Fact]
    public async Task ServerRefusesToStart_OnPublicAddress()
    {
        await using var server = new RigatoolsServer(new ServerOptions
        {
            Port = 0,
            BindAddress = "203.0.113.10",
            Token = TokenStore.CreateToken(),
        });

        await Assert.ThrowsAsync<BindRejectedException>(() => server.StartAsync());
    }

    [Fact]
    public void BadAddress_IsRefused()
    {
        Assert.Throws<BindRejectedException>(() =>
            BindAddressPolicy.Resolve(new ServerOptions { BindAddress = "not-an-ip" }));
    }

    [Fact]
    public void BadPort_IsRefused()
    {
        Assert.Throws<BindRejectedException>(() =>
            BindAddressPolicy.Resolve(new ServerOptions { BindAddress = "127.0.0.1", Port = 70000 }));
    }

    [Theory]
    [InlineData("100.64.0.0", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.0", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("fd7a:115c:a1e0::1", true)]
    [InlineData("fd7a:115c:a1e1::1", false)]
    public void TailscaleRanges_AreRecognised(string address, bool expected)
    {
        Assert.Equal(expected, BindAddressPolicy.IsTailscale(IPAddress.Parse(address)));
    }
}

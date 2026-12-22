using System.Net;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kale.Share;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Kale.Tests;

public class DoorwayForwardingTests
{
    private static readonly IPAddress Loopback = IPAddress.Loopback;
    private static DoorwayStatus Saved(IPAddress address) =>
        DoorwayStatus.Compute(true, true, false, 0, null, address);

    private static async Task<DefaultHttpContext> Request(DoorwayForwarding filter, IPAddress peer, params string[] addresses)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer;
        context.Request.Headers["X-Forwarded-For"] = addresses;
        context.Request.Headers["X-Forwarded-Host"] = "other.example";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("jellyfin.example");
        await filter.Invoke(context, c =>
        {
            c.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        Assert.Equal("http", context.Request.Scheme);
        Assert.Equal("jellyfin.example", context.Request.Host.Value);
        return context;
    }

    [Fact]
    public async Task InactiveFilterOrIncompatibleServerKeepsTheRestartPath()
    {
        var filter = new DoorwayForwarding(NullLoggerFactory.Instance);
        var status = Saved(Loopback);
        var native = new ForwardedHeadersOptions();
        Assert.False(filter.TryActivate(status, native));
        var before = await Request(filter, Loopback, "203.0.113.1");
        Assert.Equal(Loopback, before.Connection.RemoteIpAddress);
        Assert.False(filter.TryActivate(status with { Enabled = false }, native));
        Assert.False(filter.TryActivate(status with { KnownProxyConfigured = false }, native));
        Assert.False(filter.TryActivate(status with { LocalGuestAddresses = 1 }, native));
        Assert.False(filter.TryActivate(status with { GuestsAdmitted = false }, native));
        Assert.False(filter.TryActivate(status with { RestartNeeded = false }, native));
        Assert.False(filter.TryActivate(Saved(IPAddress.Parse("192.0.2.2")), native));
        native.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
        Assert.False(filter.TryActivate(status, native));
        Assert.False(filter.ActiveFor(Loopback));
        Assert.True(status.RestartNeeded);
        Assert.False(status.CanStart);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("127.0.0.1", "::ffff:127.0.0.1")]
    [InlineData("::1", "::1")]
    public async Task AllGuestAddressesRemainRemoteAndShutdownBlocksInFlightRequests(string upstream, string peer)
    {
        var source = IPAddress.Parse(upstream);
        var address = IPAddress.Parse(peer);
        var native = new ForwardedHeadersOptions();
        var filter = new DoorwayForwarding(NullLoggerFactory.Instance);
        await Request(filter, address);
        Assert.True(filter.TryActivate(Saved(source), native));
        foreach (var guest in DoorwayAddresses.GuestHosts())
        {
            var forwarded = await Request(filter, address, guest.ToString());
            Assert.Equal(204, forwarded.Response.StatusCode);
            Assert.Equal(guest, forwarded.Connection.RemoteIpAddress);
        }

        Assert.Equal(ForwardedHeaders.None, native.ForwardedHeaders);
        filter.Disable();
        Assert.False(filter.ActiveFor(source));
        Assert.Equal(503, (await Request(filter, address, "203.0.113.1")).Response.StatusCode);
        Assert.Equal(204, (await Request(filter, address)).Response.StatusCode);
        Assert.True(filter.TryActivate(Saved(source), native));
        Assert.True(filter.ActiveFor(source));
    }

    [Fact]
    public async Task OnlyAnExactLoopbackHopAndOneCanonicalGuestHeaderAreProcessed()
    {
        var filter = new DoorwayForwarding(NullLoggerFactory.Instance);
        await Request(filter, Loopback);
        Assert.True(filter.TryActivate(Saved(Loopback), new ForwardedHeadersOptions()));
        foreach (var peer in new[] { IPAddress.IPv6Loopback, IPAddress.Parse("127.0.0.2"), IPAddress.Parse("192.0.2.5") })
        {
            Assert.Equal(peer, (await Request(filter, peer, "203.0.113.1")).Connection.RemoteIpAddress);
        }

        foreach (var header in new[] { "203.0.113.0", "203.0.113.255", "192.0.2.15", "203.0.113.1, 203.0.113.2", "203.0.113.1:80" })
        {
            Assert.Equal(Loopback, (await Request(filter, Loopback, header)).Connection.RemoteIpAddress);
        }

        Assert.Equal(Loopback, (await Request(filter, Loopback, "203.0.113.1", "203.0.113.2")).Connection.RemoteIpAddress);
    }

    [Fact]
    public void TemporaryForwardingNeverOverridesServerPolicyOrReportsGlobalTrust()
    {
        var live = DoorwayStatus.Compute(true, true, false, 0, null, Loopback, true);
        Assert.True(live.TemporaryForwarding);
        Assert.True(live.CanStart);
        Assert.False(live.KnownProxyLive);
        Assert.False(live.RestartNeeded);
        Assert.False(DoorwayStatus.Compute(false, true, false, 0, null, Loopback, true).CanStart);
        Assert.False(DoorwayStatus.Compute(true, false, false, 0, null, Loopback, true).CanStart);
        Assert.False(DoorwayStatus.Compute(true, true, false, 1, null, Loopback, true).CanStart);
        Assert.False(DoorwayStatus.Compute(true, true, false, 0, "blocked", Loopback, true).CanStart);
        Assert.False(DoorwayStatus.Compute(true, true, true, 0, null, Loopback, true).TemporaryForwarding);
    }
}

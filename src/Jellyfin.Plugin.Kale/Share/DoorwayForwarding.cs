using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.Kale.Share;

/// <summary>
/// Between Enable and the next normal startup, apply only Kale's single guest address
/// on the exact loopback hop used by the verified helper. No change to Jellyfin's
/// global forwarding options. Leave native forwarding in charge after restart.
/// </summary>
public sealed class DoorwayForwarding : IStartupFilter
{
    private static readonly IReadOnlyDictionary<string, IPAddress> Guests =
        DoorwayAddresses.GuestHosts().ToDictionary(a => a.ToString(), StringComparer.Ordinal);

    private readonly ForwardedHeadersMiddleware _forwarder;
    private volatile bool _installed;
    private volatile Route? _route;

    private sealed record Route(IPAddress Source, bool Enabled);

    public DoorwayForwarding(ILoggerFactory logger)
    {
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1 };
        _forwarder = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, logger, Options.Create(options));
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(Invoke);
        next(app);
    };

    internal bool ActiveFor(IPAddress source) => _route is { Enabled: true } route && route.Source.Equals(source);

    internal bool TryActivate(DoorwayStatus status, ForwardedHeadersOptions native)
    {
        if (!_installed || !status.RestartNeeded || !status.GuestsAdmitted || !status.KnownProxyConfigured ||
            !status.Enabled || status.LocalGuestAddresses != 0 || native.ForwardedHeaders != ForwardedHeaders.None ||
            !IPAddress.TryParse(status.Upstream, out var source) ||
            !(source.Equals(IPAddress.Loopback) || source.Equals(IPAddress.IPv6Loopback)))
        {
            return false;
        }

        // Test the framework's actual address conversion before letting the helper
        // start. A dual-stack listener can see IPv4 as an IPv6-mapped address.
        if (!Check(source) || (source.Equals(IPAddress.Loopback) && !Check(source.MapToIPv6())))
        {
            return false;
        }

        _route = new Route(source, true);
        return true;
    }

    private bool Check(IPAddress source)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = source;
        var guest = Guests.First();
        context.Request.Headers["X-Forwarded-For"] = guest.Key;
        return Apply(context, guest.Value);
    }

    internal void Disable()
    {
        if (_route is { } route)
        {
            _route = route with { Enabled = false };
        }
    }

    private bool Apply(HttpContext context, IPAddress guest)
    {
        _forwarder.ApplyForwarders(context);
        return guest.Equals(context.Connection.RemoteIpAddress);
    }

    internal Task Invoke(HttpContext context, RequestDelegate next)
    {
        // A registered service alone doesn't prove the host installed its middleware.
        if (!_installed)
        {
            _installed = true;
        }

        var route = _route;
        if (route == null || context.Connection.RemoteIpAddress is not { } peer ||
            !route.Source.Equals(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer))
        {
            return next(context);
        }

        var values = context.Request.Headers["X-Forwarded-For"];
        if (values.Count != 1 || values[0] is not { } value || !Guests.TryGetValue(value, out var guest))
        {
            return next(context);
        }

        // Never pass a recognised guest request on as local, even during shutdown.
        if (!route.Enabled || !Apply(context, guest))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }

        return next(context);
    }
}

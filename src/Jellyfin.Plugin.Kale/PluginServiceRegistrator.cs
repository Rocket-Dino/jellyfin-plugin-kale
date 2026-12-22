using System;
using System.Net.Http;
using Jellyfin.Plugin.Kale.Repair;
using Jellyfin.Plugin.Kale.Requests;
using Jellyfin.Plugin.Kale.Share;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kale;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<DefaultAudioRepair>();
        serviceCollection.AddSingleton<MemberRulesSource>();
        // Remains inert unless the owner enables managed sharing and the
        // native proxy configuration needs a restart. Never enable on install.
        serviceCollection.AddSingleton<DoorwayForwarding>();
        serviceCollection.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(
            sp => sp.GetRequiredService<DoorwayForwarding>());
        serviceCollection.AddSingleton<Doorway>();
        serviceCollection.AddSingleton<GuestLocality>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<GuestLocality>());
        // Every change to the grants or the admitted devices changes the doorway's allow list: poke its supervisor.
        serviceCollection.AddSingleton(sp => new ShareGrants(
            () => Plugin.Instance?.Configuration.ShareGrants ?? new(),
            grants =>
            {
                if (Plugin.Instance is { } plugin)
                {
                    plugin.Configuration.ShareGrants = grants;
                    plugin.SaveConfiguration();
                }

                DoorwaySupervisor.Instance?.Runner.Poke();
            },
            () => DateTime.UtcNow));
        serviceCollection.AddSingleton(_ => new DoorwayDevices(
            () => Plugin.Instance?.Configuration.DoorwayDevices ?? new(),
            devices =>
            {
                if (Plugin.Instance is { } plugin)
                {
                    plugin.Configuration.DoorwayDevices = devices;
                    plugin.SaveConfiguration();
                }

                DoorwaySupervisor.Instance?.Runner.Poke();
            },
            () => DateTime.UtcNow));
        serviceCollection.AddSingleton<DoorwaySupervisor>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<DoorwaySupervisor>());
        // The broker's own connection pool: Seerr is one host on the LAN, and recycling connections
        // keeps a changed address (DNS) from pinning a dead one.
        serviceCollection.AddSingleton(sp => new SeerrBroker(
            new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
            () => Plugin.Instance?.Configuration.Seerr,
            sp.GetRequiredService<ILogger<SeerrBroker>>()));
    }
}

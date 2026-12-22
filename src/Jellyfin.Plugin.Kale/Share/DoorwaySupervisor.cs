using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kale.Share;

/// <summary>
/// The plugin's hosted service that runs the doorway (kale#372, kale#373): a <see cref="DoorwayRunner"/> wired to
/// Jellyfin. It runs the doorway only while sharing through it is on AND <see cref="Doorway.Status"/> says it may
/// run (Jellyfin trusts its loopback address and classes every guest address as remote), stops it when either
/// stops being true, and on Jellyfin's shutdown. The doorway's folder is <c>{data}/kale-doorway</c>: it outlives
/// plugin updates, so the doorway's key (and so its address in every invitation) survives them; uninstalling
/// deletes it.
/// </summary>
public sealed class DoorwaySupervisor : IHostedService, IDisposable
{
    /// <summary>
    /// Overrides where the binaries are downloaded from (<c>{url}/{version}/kale-doorway-{os}-{arch}</c>). Every
    /// download must match the SHA-256 compiled into this plugin, so the source only has to be available, not
    /// trusted.
    /// </summary>
    public const string DownloadUrlVariable = "KALE_DOORWAY_DOWNLOAD_URL";

    /// <summary>
    /// The versioned helper is fetched only after Enable. DoorwayPins verifies
    /// the platform-specific bytes before execution, including on cache hits.
    /// </summary>
    public const string DefaultDownloadBase = "https://getkale.app/jellyfin/doorway";

    private readonly ILogger<DoorwaySupervisor> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public DoorwaySupervisor(Doorway doorway, ShareGrants grants, DoorwayDevices devices, IServerConfigurationManager config,
        IApplicationPaths paths, IUserManager users, ILogger<DoorwaySupervisor> logger)
    {
        _logger = logger;
        Runner = new DoorwayRunner(new DoorwayRunnerOptions
        {
            Folder = Path.Combine(paths.DataPath, "kale-doorway"),
            Platform = DoorwayPlatform.Current(),
            Pins = DoorwayPins.Sha256,
            Version = DoorwayPins.Version,
            DownloadBase = () => Environment.GetEnvironmentVariable(DownloadUrlVariable) is { Length: > 0 } v ? v : DefaultDownloadBase,
            Enabled = () => Plugin.Instance?.Configuration.DoorwayEnabled == true,
            CanStart = () => doorway.Status().CanStart,
            Arguments = () => Arguments(config.GetNetworkConfiguration()),
            AllowList = () => DoorwayAllowList.Compute(
                grants.List(),
                devices.List().Where(d => users.GetUserById(d.UserId) is not null),
                DateTime.UtcNow),
        }, logger);
        Instance = this;
    }

    /// <summary>The running instance, for uninstalling (which Jellyfin does on the plugin object, not through DI).</summary>
    public static DoorwaySupervisor? Instance { get; private set; }

    public DoorwayRunner Runner { get; }

    /// <summary>What the doorway is told about Jellyfin: the loopback it reaches it on, and Jellyfin's base URL.</summary>
    public static IReadOnlyList<string> Arguments(NetworkConfiguration net)
    {
        var loopback = DoorwayAddresses.Upstream(net);
        var host = loopback.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{loopback}]" : loopback.ToString();
        var args = new List<string> { "--upstream", $"http://{host}:{net.InternalHttpPort}" };
        var basePath = (net.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (basePath.Length > 0)
        {
            args.Add("--base-path");
            args.Add(basePath.StartsWith('/') ? basePath : "/" + basePath);
        }

        return args;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => Runner.Run(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null || _loop is null)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("Kale doorway: the supervisor did not stop in time");
        }
    }

    /// <summary>Uninstalling: stop the doorway and delete its folder (its key is a secret that must not outlive it).</summary>
    public void Uninstall()
    {
        _cts?.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }

        Runner.DeleteEverything();
    }

    public void Dispose()
    {
        _cts?.Dispose();
        Runner.Dispose();
    }
}

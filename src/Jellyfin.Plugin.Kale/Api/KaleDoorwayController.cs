using System;
using System.Linq;
using System.Net.Mime;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kale.Share;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Kale.Api;

/// <summary>The body of <c>POST /Kale/Share/GuestLocality/Exclude</c>: an address from a current sighting.</summary>
public sealed record ExcludeBody(string? Address);

/// <summary>
/// Kale Share's doorway (kale#373, ADR-020 §1c) and the guest locality check (§1c point 6). Admin only.
/// Answers carry codes, never sentences: the app owns the words. Nothing here restarts Jellyfin (the app
/// asks the admin); the one setting it writes beyond Known Proxies is a LAN-network exclusion, on an admin's
/// request, for an address a guest was seen at.
/// </summary>
[ApiController]
[Route("Kale/Share")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public class KaleDoorwayController : ControllerBase
{
    private readonly Doorway _doorway;
    private readonly GuestLocality _locality;
    private readonly DoorwaySupervisor _supervisor;
    private readonly DoorwayDevices _devices;

    public KaleDoorwayController(Doorway doorway, GuestLocality locality, DoorwaySupervisor supervisor, DoorwayDevices devices)
    {
        _doorway = doorway;
        _locality = locality;
        _supervisor = supervisor;
        _devices = devices;
    }

    private DoorwayStatus WithProcess(DoorwayStatus status) => status with { Process = _supervisor.Runner.Snapshot() };

    /// <summary>
    /// The doorway's state: off, guestsLookLocal, proxyMissing, restartNeeded or live; whether it may run; and
    /// <c>Process</c>, the doorway process itself (state, problem, restarts, relay, guest counts).
    /// </summary>
    [HttpGet("Doorway")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<DoorwayStatus>> Status()
    {
        await _supervisor.Runner.Refresh(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        return WithProcess(_doorway.Status());
    }

    /// <summary>
    /// The doorway's address for invitations, while it runs. A BEARER SECRET (it embeds the doorway's pre-shared
    /// key): admin only, never logged, and kept out of the status. 409 with the process state when it isn't running.
    /// </summary>
    [HttpGet("Doorway/Address")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<object> Address()
    {
        var address = _supervisor.Runner.Address();
        if (address is null)
        {
            var p = _supervisor.Runner.Snapshot();
            return Conflict(new { Outcome = p.State, p.Problem });
        }

        Response.Headers.CacheControl = "no-store";
        return new { Address = address };
    }

    /// <summary>The guest devices the doorway admits, with each one's address (Jellyfin sees it there) and whether it is connected.</summary>
    [HttpGet("Doorway/Devices")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> Devices()
    {
        await _supervisor.Runner.Refresh(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var peers = _supervisor.Runner.Peers().ToDictionary(p => p.Key, StringComparer.Ordinal);
        return _devices.List().Select(d =>
        {
            peers.TryGetValue(d.Key, out var p);
            return new
            {
                d.Id,
                d.UserId,
                d.GrantId,
                d.DeviceName,
                d.AddedUtc,
                d.Key,
                Address = p?.Address,
                Connected = p?.Connected ?? false,
                Path = p?.Path,
            };
        }).ToList();
    }

    /// <summary>
    /// Stop admitting one guest device: the doorway refuses its next request at once, resets its open
    /// connections and drops its tunnel, without restarting. Its Jellyfin session is not touched.
    /// </summary>
    [HttpDelete("Doorway/Devices/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RevokeDevice([FromRoute] Guid id)
    {
        if (_devices.Remove(d => d.Id == id) == 0)
        {
            return NotFound();
        }

        await _supervisor.Runner.SyncNow().ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Turn sharing through the doorway on: appends the doorway's upstream to Known Proxies (keeping
    /// every entry the owner has) and flags a pending restart if the running server doesn't trust it
    /// yet. 409 with the status, changing nothing, when Jellyfin would class guests as local.
    /// </summary>
    [HttpPost("Doorway/Enable")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<DoorwayStatus> Enable()
    {
        var (status, refused) = _doorway.Enable();
        _supervisor.Runner.Poke();
        return refused ? Conflict(WithProcess(status)) : WithProcess(status);
    }

    /// <summary>Turn it off: removes only the Known Proxies entries Kale added, and stops the doorway.</summary>
    [HttpPost("Doorway/Disable")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<DoorwayStatus> Disable()
    {
        var status = _doorway.Disable();
        _supervisor.Runner.Poke();
        return WithProcess(status);
    }

    /// <summary>Is any Kale Share guest being treated as local, and what fixes it.</summary>
    [HttpGet("GuestLocality")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<GuestLocalityReport> GuestLocality() => _locality.Report();

    /// <summary>
    /// Apply an <c>excludeAddress</c> fix server-side: append <c>!&lt;address&gt;</c> to Jellyfin's LAN networks.
    /// 409 with a code and the report, writing nothing, unless the address is an open sighting whose fix is
    /// <c>excludeAddress</c>. The answer carries the report made after the write.
    /// </summary>
    [HttpPost("GuestLocality/Exclude")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<GuestLocalityExclusion> Exclude([FromBody] ExcludeBody body)
    {
        var (result, refused) = _locality.Exclude(body.Address);
        return refused ? Conflict(result) : result;
    }
}

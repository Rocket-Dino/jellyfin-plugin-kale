using System;
using System.Linq;
using System.Net.Mime;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kale.Share;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kale.Api;

/// <summary>The body of <c>POST /Kale/Share/Grants</c>: the hash of a secret the owner's app made.</summary>
public sealed record CreateGrantBody(Guid UserId, string? SecretHash, string? Label, DateTime ExpiresUtc, string? EnrolmentKey = null);

/// <summary>The body of <c>PUT /Kale/Share/Grants/{id}/Spares</c>: the sealed keys, base64.</summary>
public sealed record SparesBody(string? Spares);

/// <summary>The body of <c>POST /Kale/Share/SelfGrants</c>: the hash of a secret the caller's own app made.</summary>
public sealed record SelfGrantBody(string? SecretHash, string? EnrolmentKey = null);

/// <summary>
/// The body of <c>POST /Kale/Share/Redeem</c>: the secret from the invitation, as hex; and, through the doorway,
/// the device's own Tailcat public key to admit from now on.
/// </summary>
public sealed record RedeemBody(string? Secret, string? DeviceKey = null);

public sealed record PairingBody(Guid GrantId, string? Operation, string? BodyHash);

/// <summary>
/// Kale Share invitations sign the guest in without a password or a code to approve (kale#331). The
/// owner (a Jellyfin admin) registers a grant; the guest's app redeems the secret once and gets its
/// own Jellyfin session as the account the owner chose. Without this plugin Kale falls back to Quick
/// Connect, approved by the owner (ADR-019: the plugin upgrades, it never gates).
/// </summary>
[ApiController]
[Route("Kale/Share")]
[Produces(MediaTypeNames.Application.Json)]
public class KaleShareController : ControllerBase
{
    private readonly ShareGrants _grants;
    private readonly IUserManager _users;
    private readonly ISessionManager _sessions;
    private readonly IAuthorizationContext _auth;
    private readonly IServerConfigurationManager _config;
    private readonly ILogger<KaleShareController> _logger;
    private readonly DoorwayDevices _devices;
    private readonly DoorwaySupervisor _supervisor;

    public KaleShareController(ShareGrants grants, IUserManager users, ISessionManager sessions, IAuthorizationContext auth,
        IServerConfigurationManager config, ILogger<KaleShareController> logger, DoorwayDevices devices, DoorwaySupervisor supervisor)
    {
        _devices = devices;
        _supervisor = supervisor;
        _grants = grants;
        _users = users;
        _sessions = sessions;
        _auth = auth;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Whether a signed-in person may make a sign-in for another of their own devices: exactly when
    /// Quick Connect is on, because that is the server's existing answer to the same question (any
    /// signed-in user may approve a Quick Connect code for their own account). An admin who turned
    /// Quick Connect off has said no to both.
    /// </summary>
    public static bool SelfGrantsAllowed(IServerConfigurationManager config) => config.Configuration.QuickConnectAvailable;

    /// <summary>Authorise one TV operation while the admin session and invitation are live.</summary>
    [HttpPost("Pairing/Authorize")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<object>> AuthorizePairing([FromBody] PairingBody body)
    {
        var info = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        var admin = info.User is null ? null : _users.GetUserById(info.User.Id);
        if (info.IsApiKey || admin is null || !admin.HasPermission(PermissionKind.IsAdministrator)
            || admin.HasPermission(PermissionKind.IsDisabled))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var grant = _grants.List().FirstOrDefault(g => g.Id == body.GrantId);
        var guest = grant is null ? null : _users.GetUserById(grant.UserId);
        if (grant is null || !PairingAuthorization.Pending(grant, DateTime.UtcNow) || guest is null
            || guest.HasPermission(PermissionKind.IsAdministrator) || guest.HasPermission(PermissionKind.IsDisabled)
            || !guest.HasPermission(PermissionKind.EnableRemoteAccess))
        {
            return Conflict();
        }

        var proof = PairingAuthorization.Issue(body.Operation, body.BodyHash, grant.ExpiresUtc);
        return proof is null ? BadRequest() : Ok(new { Proof = proof });
    }

    /// <summary>Register an invitation's sign-in for one account. Admin only.</summary>
    [HttpPost("Grants")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<object>> CreateGrant([FromBody] CreateGrantBody body)
    {
        if (_users.GetUserById(body.UserId) is null)
        {
            return BadRequest(new { Reason = "noSuchUser" });
        }

        var grant = _grants.Create(body.UserId, body.SecretHash ?? string.Empty, body.Label ?? string.Empty, body.ExpiresUtc.ToUniversalTime(),
            body.EnrolmentKey);
        if (grant is null)
        {
            return BadRequest(new { Reason = "invalidGrant" });
        }

        _logger.LogInformation("Kale Share: invitation {Grant} registered for user {User}, expires {Expires}", grant.Id, grant.UserId, grant.ExpiresUtc);
        await AdmitNow(grant).ConfigureAwait(false);
        return new { grant.Id, grant.ExpiresUtc };
    }

    /// <summary>Every invitation's sign-in the owner can still see, without hashes. Admin only.</summary>
    [HttpGet("Grants")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> ListGrants() =>
        _grants.List().Select(g => new
        {
            g.Id,
            g.UserId,
            g.Label,
            g.CreatedUtc,
            g.ExpiresUtc,
            g.RedeemedUtc,
            g.RedeemedDeviceName,
            g.FromDevice,
            g.EnrolmentKey,
        }).ToList();

    /// <summary>Attach the invitation's sealed keys for the guest's other devices. Admin only.</summary>
    [HttpPut("Grants/{id}/Spares")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult SetSpares([FromRoute] Guid id, [FromBody] SparesBody body) =>
        _grants.SetSpares(id, body.Spares ?? string.Empty) ? NoContent() : BadRequest(new { Reason = "invalidSpares" });

    /// <summary>
    /// Withdraw an invitation's sign-in, and stop admitting through the doorway every device that came in on it
    /// (its enrolment key goes with the grant). A Jellyfin session already made by it is not touched. Admin only.
    /// </summary>
    [HttpDelete("Grants/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> WithdrawGrant([FromRoute] Guid id)
    {
        var withdrawn = _grants.Withdraw(id);
        var devices = _devices.Remove(d => d.GrantId == id);
        if (!withdrawn && devices == 0)
        {
            return NotFound();
        }

        await _supervisor.Runner.SyncNow().ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// A one-time sign-in for another of the CALLER's own devices (Add Another Device). Any signed-in
    /// person, for their own account only: the account is the session's, never a body field. One day,
    /// single use, at most five open. No more than Quick Connect already lets them do, and only while
    /// it is on (<see cref="SelfGrantsAllowed"/>).
    /// </summary>
    [HttpPost("SelfGrants")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<object>> CreateSelfGrant([FromBody] SelfGrantBody body)
    {
        var info = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        if (info.IsApiKey || info.User is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = "noUser" });
        }

        if (info.User.HasPermission(PermissionKind.IsDisabled))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = "accountDisabled" });
        }

        if (!SelfGrantsAllowed(_config))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = "quickConnectOff" });
        }

        var (outcome, grant) = _grants.CreateSelf(info.User.Id, body.SecretHash ?? string.Empty, info.Device ?? string.Empty, info.User.Username,
            body.EnrolmentKey);
        switch (outcome)
        {
            case SelfGrantOutcome.TooMany:
                return Conflict(new { Reason = "tooMany" });
            case SelfGrantOutcome.Invalid:
                return BadRequest(new { Reason = "invalidGrant" });
        }

        _logger.LogInformation("Kale Share: user {User} made a sign-in {Grant} for another of their devices, from {Device}", grant!.UserId, grant.Id, grant.FromDevice);
        await AdmitNow(grant).ConfigureAwait(false);
        return new { grant.Id, grant.ExpiresUtc };
    }

    /// <summary>
    /// Tell the doorway about a new sign-in's key before answering. Otherwise it learns on its own 15-second
    /// tick, and a device that tries straight away (an Apple TV set up from a phone) is turned away until then.
    /// The sign-in stands whatever comes of it: the tick remains the fallback.
    /// </summary>
    private Task AdmitNow(ShareGrant grant) =>
        grant.EnrolmentKey is null ? Task.CompletedTask : _supervisor.Runner.SyncNow();

    /// <summary>The caller's own device sign-ins, without hashes.</summary>
    [HttpGet("SelfGrants")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> ListSelfGrants()
    {
        var info = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        if (info.IsApiKey || info.User is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = "noUser" });
        }

        return _grants.ListOwn(info.User.Id).Select(g => new
        {
            g.Id,
            g.CreatedUtc,
            g.ExpiresUtc,
            g.RedeemedUtc,
            g.RedeemedDeviceName,
            g.FromDevice,
        }).ToList();
    }

    /// <summary>Withdraw one of the caller's own device sign-ins. Anyone else's is not found.</summary>
    [HttpDelete("SelfGrants/{id}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> WithdrawSelfGrant([FromRoute] Guid id)
    {
        var info = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        if (info.IsApiKey || info.User is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = "noUser" });
        }

        if (!_grants.WithdrawOwn(info.User.Id, id))
        {
            return NotFound();
        }

        _devices.Remove(d => d.GrantId == id && d.UserId == info.User.Id);
        await _supervisor.Runner.SyncNow().ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Sign in with an invitation. Anonymous by necessity (the guest has no session yet): the secret is
    /// the credential, 16+ random bytes, checked against stored hashes in fixed time. The device is the
    /// one named in the request's Authorization header, as for any Jellyfin sign-in.
    /// </summary>
    [HttpPost("Redeem")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<ActionResult<object>> Redeem([FromBody] RedeemBody body)
    {
        var info = await _auth.GetAuthorizationInfo(Request).ConfigureAwait(false);
        if (string.IsNullOrEmpty(info.DeviceId) || string.IsNullOrEmpty(info.Device)
            || string.IsNullOrEmpty(info.Client) || string.IsNullOrEmpty(info.Version))
        {
            return BadRequest(new { Reason = "noDevice" });
        }

        string? deviceKey = null;
        if (!string.IsNullOrWhiteSpace(body.DeviceKey))
        {
            deviceKey = DoorwayDevices.NormalKey(body.DeviceKey);
            if (deviceKey is null)
            {
                return BadRequest(new { Reason = "badDeviceKey" });
            }
        }

        var (outcome, grant, fresh) = _grants.Redeem(body.Secret ?? string.Empty, info.DeviceId, info.Device);
        switch (outcome)
        {
            case RedeemOutcome.Unknown:
                return NotFound(new { Reason = "unknown" });
            case RedeemOutcome.Expired:
                return StatusCode(StatusCodes.Status410Gone, new { Reason = "expired" });
            case RedeemOutcome.Used:
                return StatusCode(StatusCodes.Status410Gone, new { Reason = "used" });
        }

        var user = _users.GetUserById(grant!.UserId);
        if (user is null || user.HasPermission(PermissionKind.IsDisabled))
        {
            // AuthenticateDirect does not check this itself. Leave the invitation usable for when the
            // owner restores the account.
            if (fresh)
            {
                _grants.Unredeem(grant.Id);
            }

            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = user is null ? "noSuchUser" : "accountDisabled" });
        }

        // A device key through the doorway (kale#372 §3): checked BEFORE the sign-in, so a refusal leaves the
        // invitation usable once the owner frees a device slot.
        if (deviceKey is not null && _devices.List().All(d => d.Key != deviceKey) && _devices.CountFor(user.Id) >= DoorwayDevices.MaxPerAccount)
        {
            if (fresh)
            {
                _grants.Unredeem(grant.Id);
            }

            return Conflict(new { Reason = "tooManyDevices" });
        }

        try
        {
            var result = await _sessions.AuthenticateDirect(new AuthenticationRequest
            {
                UserId = user.Id,
                DeviceId = info.DeviceId,
                DeviceName = info.Device,
                App = info.Client,
                AppVersion = info.Version,
                RemoteEndPoint = HttpContext.Connection.RemoteIpAddress?.ToString(),
            }).ConfigureAwait(false);
            _logger.LogInformation("Kale Share: invitation {Grant} signed in user {User} on device {Device}", grant.Id, user.Id, info.Device);
            string? doorwayDevice = null;
            if (deviceKey is not null)
            {
                // Admit the device's own key, and (the grant now being used) retire the enrolment key: one sync does
                // both, BEFORE this answer goes back, so the device can reconnect as itself at once. The enrolment
                // connection this answer travels on is left up for a few seconds (the doorway's grace).
                var (added, _) = _devices.Add(user.Id, grant.Id, deviceKey, info.Device);
                doorwayDevice = added switch
                {
                    AddDeviceOutcome.Added or AddDeviceOutcome.AlreadyAdmitted =>
                        await _supervisor.Runner.SyncNow().ConfigureAwait(false) ? "admitted" : "pending",
                    AddDeviceOutcome.TooMany => "tooManyDevices",
                    _ => "badDeviceKey",
                };
                _logger.LogInformation("Kale Share: invitation {Grant}: doorway device {Outcome}", grant.Id, doorwayDevice);
            }

            // Jellyfin's own AuthenticationResult fields, plus the sealed keys for the guest's other devices.
            return new
            {
                result.User,
                result.SessionInfo,
                result.AccessToken,
                result.ServerId,
                KaleSpares = grant.Spares,
                KaleDoorwayDevice = doorwayDevice,
            };
        }
        catch (Exception e) when (e is System.Security.SecurityException or System.Security.Authentication.AuthenticationException)
        {
            if (fresh)
            {
                _grants.Unredeem(grant.Id);
            }

            _logger.LogWarning("Kale Share: invitation {Grant} refused by Jellyfin: {Message}", grant.Id, e.Message);
            return StatusCode(StatusCodes.Status403Forbidden, new { Reason = "refused" });
        }
    }
}

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Xml.Serialization;
using Jellyfin.Plugin.Kale.Requests;
using Jellyfin.Plugin.Kale.Share;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Kale.Configuration;

/// <summary>
/// Repairs need no configuration (each is asked for one item at a time by an admin). The request
/// broker (kale#308) needs Seerr's address and API key, pushed here by an admin's Kale app.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Seerr's address. Not a secret.</summary>
    public string SeerrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Seerr's API key. Persisted to the plugin's XML on the server, and NEVER serialised to JSON:
    /// Jellyfin's own <c>GET /Plugins/{id}/Configuration</c> would otherwise hand it to anyone with an
    /// admin token, and nothing in Kale needs it back. Set only through <c>POST /Kale/Requests/Configuration</c>.
    /// </summary>
    [JsonIgnore]
    public string SeerrApiKey { get; set; } = string.Empty;

    /// <summary>Both, when both are usable.</summary>
    [JsonIgnore]
    [XmlIgnore]
    public SeerrSettings? Seerr =>
        !string.IsNullOrWhiteSpace(SeerrApiKey) && Uri.TryCreate(SeerrUrl, UriKind.Absolute, out var uri)
            ? new SeerrSettings(uri, SeerrApiKey)
            : null;

    /// <summary>
    /// Kale Share invitations' sign-ins (kale#331): hashes only, never a secret. Kept out of Jellyfin's
    /// <c>GET /Plugins/{id}/Configuration</c>; the owner's app lists them through <c>/Kale/Share/Grants</c>.
    /// </summary>
    [JsonIgnore]
    public List<ShareGrant> ShareGrants { get; set; } = new();

    /// <summary>
    /// Sharing through the Kale doorway is on (kale#373). The doorway itself may run only while
    /// <c>GET /Kale/Share/Doorway</c> says <c>CanStart</c>.
    /// </summary>
    public bool DoorwayEnabled { get; set; }

    /// <summary>
    /// The Known Proxies entries Kale itself appended to Jellyfin's list, so turning sharing off or
    /// uninstalling removes exactly those and never an entry the owner made. Not secret.
    /// </summary>
    public List<string> DoorwayKnownProxies { get; set; } = new();

    /// <summary>
    /// The LAN-network exclusions (<c>!&lt;address&gt;</c>) Kale appended for a guest classed local
    /// (<c>POST /Kale/Share/GuestLocality/Exclude</c>). Kept as a record for undoing by hand; deliberately NOT
    /// removed on uninstall: they keep guests remote, and the server works either way.
    /// </summary>
    public List<string> LanExclusionsAdded { get; set; } = new();

    /// <summary>
    /// Guest devices the doorway admits (kale#372 §3): public keys, not secrets, but kept out of Jellyfin's
    /// configuration endpoint like the grants; listed through <c>/Kale/Share/Doorway/Devices</c>.
    /// </summary>
    [JsonIgnore]
    public List<DoorwayDevice> DoorwayDevices { get; set; } = new();

    /// <summary>Kale Share guests' last local and remote sightings (ADR-020 §1c point 6). Addresses, not secrets.</summary>
    [JsonIgnore]
    public List<GuestSighting> GuestSightings { get; set; } = new();

    /// <summary>Read-merge-write: set the two Seerr fields on THIS configuration, keep everything else.</summary>
    public PluginConfiguration WithSeerr(string url, string apiKey)
    {
        SeerrUrl = url.Trim().TrimEnd('/');
        SeerrApiKey = apiKey.Trim();
        return this;
    }
}

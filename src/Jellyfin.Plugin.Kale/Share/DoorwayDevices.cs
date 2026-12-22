using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Kale.Share;

/// <summary>
/// One guest device the doorway admits (kale#372 §3): the device's own Tailcat public key, made on the device,
/// registered when the device redeemed an invitation through the doorway. Public keys only: nothing here is
/// secret. Kept apart from the grants, which are pruned a month after use, while a device stays admitted
/// until the owner stops sharing.
/// </summary>
public sealed class DoorwayDevice
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The invitation (or the guest's own grant) the device came in on.</summary>
    public Guid GrantId { get; set; }

    /// <summary><c>nodekey:</c> and 64 hex digits.</summary>
    public string Key { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public DateTime AddedUtc { get; set; }
}

public enum AddDeviceOutcome
{
    Added,
    AlreadyAdmitted,
    InvalidKey,
    TooMany,
}

/// <summary>The admitted devices and their rules, apart from Jellyfin. Persistence through the two delegates.</summary>
public sealed class DoorwayDevices
{
    /// <summary>Devices one account may have through the doorway: the per-invitation device cap (ADR-020 §3).</summary>
    public const int MaxPerAccount = 5;

    private readonly Func<List<DoorwayDevice>> _load;
    private readonly Action<List<DoorwayDevice>> _save;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();

    public DoorwayDevices(Func<List<DoorwayDevice>> load, Action<List<DoorwayDevice>> save, Func<DateTime> now)
    {
        _load = load;
        _save = save;
        _now = now;
    }

    /// <summary>A Tailcat node public key in its text form, normalised to lower case; null when it is not one.</summary>
    public static string? NormalKey(string? key)
    {
        if (key is null)
        {
            return null;
        }

        var k = key.Trim().ToLowerInvariant();
        const string prefix = "nodekey:";
        if (!k.StartsWith(prefix, StringComparison.Ordinal) || k.Length != prefix.Length + 64)
        {
            return null;
        }

        var hex = k[prefix.Length..];
        return hex.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')) && hex.Any(c => c != '0') ? k : null;
    }

    public IReadOnlyList<DoorwayDevice> List()
    {
        lock (_gate)
        {
            return _load().ToList();
        }
    }

    public int CountFor(Guid userId)
    {
        lock (_gate)
        {
            return _load().Count(d => d.UserId == userId);
        }
    }

    public (AddDeviceOutcome Outcome, DoorwayDevice? Device) Add(Guid userId, Guid grantId, string? key, string deviceName)
    {
        var k = NormalKey(key);
        if (k is null || userId == Guid.Empty)
        {
            return (AddDeviceOutcome.InvalidKey, null);
        }

        lock (_gate)
        {
            var all = _load();
            if (all.FirstOrDefault(d => d.Key == k) is { } existing)
            {
                // The same device repeating its redemption (the retry window): already in. A key already
                // admitted for ANOTHER account is refused: one key, one person.
                return existing.UserId == userId ? (AddDeviceOutcome.AlreadyAdmitted, existing) : (AddDeviceOutcome.InvalidKey, null);
            }

            if (all.Count(d => d.UserId == userId) >= MaxPerAccount)
            {
                return (AddDeviceOutcome.TooMany, null);
            }

            var device = new DoorwayDevice
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                GrantId = grantId,
                Key = k,
                DeviceName = deviceName.Length > 100 ? deviceName[..100] : deviceName,
                AddedUtc = _now(),
            };
            all.Add(device);
            _save(all);
            return (AddDeviceOutcome.Added, device);
        }
    }

    /// <summary>Stop admitting the devices that match. Returns how many went.</summary>
    public int Remove(Func<DoorwayDevice, bool> which)
    {
        lock (_gate)
        {
            var all = _load();
            var n = all.RemoveAll(d => which(d));
            if (n > 0)
            {
                _save(all);
            }

            return n;
        }
    }
}

/// <summary>What the doorway should admit right now, from the grants and devices: its whole allow list.</summary>
public static class DoorwayAllowList
{
    public const string Guest = "guest";

    public const string Enrol = "enrol";

    /// <summary>
    /// Every admitted device as a guest, and every OPEN invitation's enrolment key (not redeemed, not expired)
    /// as enrolment-only. A redeemed or expired invitation's enrolment key is left out, which retires it.
    /// A key listed as both (never, in Kale's flow) is a guest's: the device registration is the later fact.
    /// </summary>
    public static Dictionary<string, string> Compute(IEnumerable<ShareGrant> grants, IEnumerable<DoorwayDevice> devices, DateTime now)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var g in grants)
        {
            if (DoorwayDevices.NormalKey(g.EnrolmentKey) is { } e && g.RedeemedUtc is null && g.ExpiresUtc > now)
            {
                keys[e] = Enrol;
            }
        }

        foreach (var d in devices)
        {
            if (DoorwayDevices.NormalKey(d.Key) is { } k)
            {
                keys[k] = Guest;
            }
        }

        return keys;
    }
}

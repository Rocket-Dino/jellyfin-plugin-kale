using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Kale.Share;

/// Pilot only. A dedicated server key signs one operation on the exact JSON
/// bytes the phone will send. The service never receives a Jellyfin token.
internal static class PairingAuthorization
{
    private static string? KeyPath => Environment.GetEnvironmentVariable("KALE_PAIRING_KEY_FILE");

    public static bool Configured => File.Exists(KeyPath);

    // The verifier accepts at most 45 seconds into its own future. Leave
    // room for clock skew and rounding without extending a grant.
    internal static long ProofExpiry(DateTimeOffset now, DateTimeOffset grantExpiry) =>
        Math.Min(now.AddSeconds(35).ToUnixTimeSeconds(), grantExpiry.ToUnixTimeSeconds());

    public static bool Pending(ShareGrant grant, DateTime now) =>
        grant.FromDevice is null && grant.RedeemedUtc is null && grant.ExpiresUtc > now
        && !string.IsNullOrEmpty(grant.EnrolmentKey);

    public static string? Issue(string? operation, string? hash, DateTime expiresUtc)
    {
        var path = KeyPath;
        if (operation is not ("lookup" or "approve") || hash is null || !ShareGrants.IsHash(hash)
            || string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(path));
            if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            {
                return null;
            }

            var id = Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
            var now = DateTimeOffset.UtcNow;
            var end = ProofExpiry(now, new DateTimeOffset(expiresUtc));
            if (end <= now.ToUnixTimeSeconds())
            {
                return null;
            }

            var claims = FormattableString.Invariant($"{id}.{end}.{Guid.NewGuid():N}");
            var message = Encoding.ASCII.GetBytes($"KalePair1\n{claims}\n{operation}\n{hash.ToLowerInvariant()}");
            var signature = key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return $"KalePair1 {claims}.{Convert.ToBase64String(signature)}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }
}

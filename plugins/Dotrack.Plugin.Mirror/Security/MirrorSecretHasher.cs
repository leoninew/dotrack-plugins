using System.Security.Cryptography;
using System.Text;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Constant-time SHA-256 hashing and verification helpers shared across plugin commands and <c>mirror agent</c> (<c>T04</c>).
/// </summary>
public static class MirrorSecretHasher
{
    private const string Sha256Prefix = "sha256:";

    /// <summary>
    /// Computes the lowercase 64-character hex SHA-256 digest of a UTF-8 secret string.
    /// </summary>
    public static string ComputeSha256Hex(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var digest = ComputeSha256Bytes(secret);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>
    /// Computes the <c>sha256:&lt;hex&gt;</c> formatted digest of a UTF-8 secret string.
    /// </summary>
    public static string ComputeSha256Prefixed(string secret)
    {
        return Sha256Prefix + ComputeSha256Hex(secret);
    }

    /// <summary>
    /// Compares two secret strings in constant time by comparing their 32-byte SHA-256 digests,
    /// avoiding length-based timing side channels.
    /// </summary>
    public static bool FixedTimeEqualsSecret(string? providedSecret, string? expectedSecret)
    {
        if (string.IsNullOrEmpty(providedSecret) || string.IsNullOrEmpty(expectedSecret))
        {
            return false;
        }

        var providedDigest = ComputeSha256Bytes(providedSecret);
        var expectedDigest = ComputeSha256Bytes(expectedSecret);
        return CryptographicOperations.FixedTimeEquals(providedDigest, expectedDigest);
    }

    /// <summary>
    /// Verifies <paramref name="providedSecret"/> in constant time against a 64-char hex or <c>sha256:&lt;hex&gt;</c> digest.
    /// </summary>
    public static bool FixedTimeVerifyAgainstHash(string? providedSecret, string? expectedHashHexOrPrefixed)
    {
        if (string.IsNullOrEmpty(providedSecret) || string.IsNullOrWhiteSpace(expectedHashHexOrPrefixed))
        {
            return false;
        }

        var hex = expectedHashHexOrPrefixed.Trim();
        if (hex.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase))
        {
            hex = hex[Sha256Prefix.Length..];
        }

        if (hex.Length != 64)
        {
            return false;
        }

        byte[] expectedDigest;
        try
        {
            expectedDigest = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }

        var providedDigest = ComputeSha256Bytes(providedSecret);
        return CryptographicOperations.FixedTimeEquals(providedDigest, expectedDigest);
    }

    private static byte[] ComputeSha256Bytes(string secret)
    {
        var utf8 = Encoding.UTF8.GetBytes(secret);
        return SHA256.HashData(utf8);
    }
}

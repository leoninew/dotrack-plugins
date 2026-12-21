using System.Security.Cryptography;
using System.Text;
using Dotrack.Plugin.Mirror.Protocol;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Represents an RFC 8032 Ed25519 key pair encoded using unpadded base64url per <c>SPEC.md</c> Section 7.1.
/// </summary>
public sealed record Ed25519DeviceKeyPair(
    string SeedBase64Url,
    string PublicKeyBase64Url,
    string Fingerprint);

/// <summary>
/// RFC 8032 Ed25519 key generation, encoding, fingerprinting, canonical message construction,
/// signing, and verification for Stage 2 zero-trust device authentication.
/// </summary>
public static class Ed25519DeviceCrypto
{
    /// <summary>Length in bytes of a raw Ed25519 private seed.</summary>
    public const int SeedSizeBytes = 32;

    /// <summary>Length in bytes of a raw Ed25519 public key.</summary>
    public const int PublicKeySizeBytes = 32;

    /// <summary>Length in bytes of a raw Ed25519 signature.</summary>
    public const int SignatureSizeBytes = 64;

    private const string PairProofDomain = "dotrack-mirror-v1:pair-proof";
    private const string DeviceAuthDomain = "dotrack-mirror-v1:device-auth";

    /// <summary>
    /// Generates a new cryptographically random RFC 8032 Ed25519 key pair.
    /// </summary>
    public static Ed25519DeviceKeyPair GenerateKeyPair()
    {
        var seed = RandomNumberGenerator.GetBytes(SeedSizeBytes);
        try
        {
            return FromSeed(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Derives the deterministic Ed25519 key pair and 16-char lowercase hex fingerprint from a 32-byte raw seed.
    /// </summary>
    public static Ed25519DeviceKeyPair FromSeed(ReadOnlySpan<byte> seed32)
    {
        if (seed32.Length != SeedSizeBytes)
        {
            throw new ArgumentException($"Ed25519 seed must be exactly {SeedSizeBytes} bytes.", nameof(seed32));
        }

        var seedCopy = seed32.ToArray();
        try
        {
            var privateKey = new Ed25519PrivateKeyParameters(seedCopy, 0);
            var publicKeyBytes = privateKey.GeneratePublicKey().GetEncoded();
            var seedB64 = Base64UrlEncode(seedCopy);
            var pubB64 = Base64UrlEncode(publicKeyBytes);
            var fingerprint = ComputeFingerprint(publicKeyBytes);
            return new Ed25519DeviceKeyPair(seedB64, pubB64, fingerprint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedCopy);
        }
    }

    /// <summary>
    /// Derives the deterministic Ed25519 key pair from an unpadded base64url-encoded 32-byte seed.
    /// </summary>
    public static Ed25519DeviceKeyPair FromSeedBase64Url(string seedBase64Url)
    {
        if (!TryBase64UrlDecode(seedBase64Url, out var seedBytes) || seedBytes.Length != SeedSizeBytes)
        {
            throw new ArgumentException("Invalid base64url-encoded 32-byte Ed25519 seed.", nameof(seedBase64Url));
        }

        try
        {
            return FromSeed(seedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedBytes);
        }
    }

    /// <summary>
    /// Computes the canonical 16-character lowercase hex fingerprint (<c>SHA-256(pubKey32)[0..8]</c>).
    /// </summary>
    public static string ComputeFingerprint(ReadOnlySpan<byte> publicKey32)
    {
        if (publicKey32.Length != PublicKeySizeBytes)
        {
            throw new ArgumentException($"Ed25519 public key must be exactly {PublicKeySizeBytes} bytes.", nameof(publicKey32));
        }

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(publicKey32, digest);
        return Convert.ToHexString(digest[..8]).ToLowerInvariant();
    }

    /// <summary>
    /// Computes the canonical 16-character lowercase hex fingerprint from a base64url-encoded 32-byte Ed25519 public key.
    /// </summary>
    public static string ComputeFingerprintFromBase64Url(string publicKeyBase64Url)
    {
        if (!TryBase64UrlDecode(publicKeyBase64Url, out var publicKeyBytes) || publicKeyBytes.Length != PublicKeySizeBytes)
        {
            throw new ArgumentException("Invalid base64url-encoded 32-byte Ed25519 public key.", nameof(publicKeyBase64Url));
        }

        return ComputeFingerprint(publicKeyBytes);
    }

    private const int DefaultDeviceIdSuffixBytes = 3; // 6 lowercase hex characters
    private const int MaxDefaultDeviceIdSlugLength = 64 - 1 - (DefaultDeviceIdSuffixBytes * 2); // 57

    /// <summary>
    /// Converts a hostname into a lowercase ASCII slug suitable as the readable prefix of a default device ID.
    /// Contiguous non-alphanumeric characters collapse into a single <c>'-'</c>, leading/trailing dashes are trimmed,
    /// length is capped to leave room for the uniqueness suffix, and empty/non-ASCII inputs fall back to <c>"host"</c>.
    /// </summary>
    public static string BuildHostnameSlug(string? machineName = null)
    {
        const string fallback = "host";
        var raw = (machineName ?? Environment.MachineName)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, MaxDefaultDeviceIdSlugLength));
        var lastWasDash = false;
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (sb.Length > 0 && !lastWasDash)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxDefaultDeviceIdSlugLength)
        {
            slug = slug[..MaxDefaultDeviceIdSlugLength].TrimEnd('-');
        }

        return string.IsNullOrEmpty(slug) ? fallback : slug;
    }

    /// <summary>
    /// Generates a readable, unique default device ID in <c>&lt;hostname-slug&gt;-&lt;6hex&gt;</c> format
    /// (falling back to <c>host-&lt;6hex&gt;</c> when the hostname contains no ASCII alphanumerics).
    /// </summary>
    public static string GenerateDefaultDeviceId(string? machineName = null)
    {
        var slug = BuildHostnameSlug(machineName);
        Span<byte> bytes = stackalloc byte[DefaultDeviceIdSuffixBytes];
        RandomNumberGenerator.Fill(bytes);
        return $"{slug}-{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    /// <summary>
    /// Generates a cryptographically random grant ID in <c>grt_&lt;24hex&gt;</c> format.
    /// </summary>
    public static string GenerateGrantId()
    {
        Span<byte> bytes = stackalloc byte[12];
        RandomNumberGenerator.Fill(bytes);
        return $"grt_{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    /// <summary>
    /// Builds the domain-separated canonical <c>pair-proof</c> message (UTF-8, LF-separated, no trailing LF).
    /// </summary>
    public static string BuildPairProofMessage(
        string agentId,
        string clientDeviceId,
        string clientKeyAlgorithm,
        string clientPublicKey,
        string clientProofIssuedAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        ArgumentException.ThrowIfNullOrEmpty(clientDeviceId);
        ArgumentException.ThrowIfNullOrEmpty(clientKeyAlgorithm);
        ArgumentException.ThrowIfNullOrEmpty(clientPublicKey);
        ArgumentException.ThrowIfNullOrEmpty(clientProofIssuedAt);

        return string.Join(
            '\n',
            PairProofDomain,
            agentId,
            clientDeviceId,
            clientKeyAlgorithm,
            clientPublicKey,
            clientProofIssuedAt);
    }

    /// <summary>
    /// Builds the domain-separated canonical <c>device-auth</c> challenge message (UTF-8, LF-separated, no trailing LF).
    /// </summary>
    public static string BuildDeviceAuthMessage(
        string agentId,
        string clientDeviceId,
        string challengeId,
        string nonce)
    {
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        ArgumentException.ThrowIfNullOrEmpty(clientDeviceId);
        ArgumentException.ThrowIfNullOrEmpty(challengeId);
        ArgumentException.ThrowIfNullOrEmpty(nonce);

        return string.Join(
            '\n',
            DeviceAuthDomain,
            agentId,
            clientDeviceId,
            challengeId,
            nonce);
    }

    /// <summary>
    /// Builds the domain-separated canonical <c>tunnel-auth</c> message for Stage 4 Ed25519 tunnel handshakes
    /// (<c>SPEC.md</c> Section 10.1, UTF-8, LF-separated, no trailing LF).
    /// </summary>
    public static string BuildTunnelAuthMessage(
        string agentId,
        string deviceId,
        string publicKey,
        string challengeId,
        string nonce)
    {
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        ArgumentException.ThrowIfNullOrEmpty(publicKey);
        ArgumentException.ThrowIfNullOrEmpty(challengeId);
        ArgumentException.ThrowIfNullOrEmpty(nonce);

        return string.Join(
            '\n',
            MirrorProtocolConstants.TunnelAuthPrefix,
            agentId,
            deviceId,
            publicKey,
            challengeId,
            nonce);
    }

    /// <summary>
    /// Builds the domain-separated canonical <c>relay-api</c> message for Stage 4 Ed25519 signed HTTP requests
    /// (<c>SPEC.md</c> Section 10.2, UTF-8, LF-separated, <paramref name="path"/> excludes query string).
    /// </summary>
    public static string BuildRelayApiMessage(
        string method,
        string path,
        string agentId,
        string deviceId,
        string timestamp)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        ArgumentException.ThrowIfNullOrEmpty(timestamp);

        return string.Join(
            '\n',
            MirrorProtocolConstants.RelayApiPrefix,
            method.ToUpperInvariant(),
            path,
            agentId,
            deviceId,
            timestamp);
    }

    /// <summary>
    /// Builds the domain-separated canonical <c>e2ee-handshake</c> message authenticating the agent's
    /// ephemeral X25519 public key against relay MITM (<c>SPEC.md</c> Section 10.3).
    /// </summary>
    public static string BuildE2eeHandshakeMessage(
        string requestId,
        string agentId,
        string agentDeviceId,
        string clientEphemeralPublicKey,
        string agentEphemeralPublicKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(requestId);
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        ArgumentException.ThrowIfNullOrEmpty(agentDeviceId);
        ArgumentException.ThrowIfNullOrEmpty(clientEphemeralPublicKey);
        ArgumentException.ThrowIfNullOrEmpty(agentEphemeralPublicKey);

        return string.Join(
            '\n',
            MirrorProtocolConstants.E2eeHandshakePrefix,
            requestId,
            agentId,
            agentDeviceId,
            clientEphemeralPublicKey,
            agentEphemeralPublicKey);
    }

    /// <summary>
    /// Builds the domain-separated canonical <c>self-revoke</c> message for symmetric client-initiated unbinding
    /// (<c>SPEC.md</c> Section 14.1, UTF-8, LF-separated, no trailing LF).
    /// </summary>
    public static string BuildSelfRevokeMessage(
        string agentId,
        string clientDeviceId,
        string grantId,
        string timestamp)
    {
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        ArgumentException.ThrowIfNullOrEmpty(clientDeviceId);
        ArgumentException.ThrowIfNullOrEmpty(grantId);
        ArgumentException.ThrowIfNullOrEmpty(timestamp);

        return string.Join(
            '\n',
            MirrorProtocolConstants.SelfRevokeDomainPrefix,
            agentId,
            clientDeviceId,
            grantId,
            timestamp);
    }

    /// <summary>
    /// Signs <paramref name="message"/> (UTF-8) with the raw 32-byte Ed25519 seed and returns an unpadded base64url 64-byte signature.
    /// </summary>
    public static string SignBase64Url(string seedBase64Url, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!TryBase64UrlDecode(seedBase64Url, out var seedBytes) || seedBytes.Length != SeedSizeBytes)
        {
            throw new ArgumentException("Invalid base64url-encoded 32-byte Ed25519 seed.", nameof(seedBase64Url));
        }

        try
        {
            var messageBytes = Encoding.UTF8.GetBytes(message);
            var sigBytes = Sign(seedBytes, messageBytes);
            return Base64UrlEncode(sigBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedBytes);
        }
    }

    /// <summary>
    /// Signs raw <paramref name="messageBytes"/> with <paramref name="seed32"/> and returns the 64-byte RFC 8032 Ed25519 signature.
    /// </summary>
    public static byte[] Sign(ReadOnlySpan<byte> seed32, ReadOnlySpan<byte> messageBytes)
    {
        if (seed32.Length != SeedSizeBytes)
        {
            throw new ArgumentException($"Ed25519 seed must be exactly {SeedSizeBytes} bytes.", nameof(seed32));
        }

        var seedCopy = seed32.ToArray();
        try
        {
            var privateKey = new Ed25519PrivateKeyParameters(seedCopy, 0);
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, privateKey);
            var payload = messageBytes.ToArray();
            signer.BlockUpdate(payload, 0, payload.Length);
            return signer.GenerateSignature();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedCopy);
        }
    }

    /// <summary>
    /// Verifies an unpadded base64url Ed25519 signature against an unpadded base64url public key and UTF-8 message.
    /// Returns <see langword="false"/> for any malformed key, signature, or invalid cryptographic proof without throwing.
    /// </summary>
    public static bool VerifyBase64Url(string? publicKeyBase64Url, string? message, string? signatureBase64Url)
    {
        if (message is null ||
            !TryBase64UrlDecode(publicKeyBase64Url, out var publicKeyBytes) ||
            publicKeyBytes.Length != PublicKeySizeBytes ||
            !TryBase64UrlDecode(signatureBase64Url, out var signatureBytes) ||
            signatureBytes.Length != SignatureSizeBytes)
        {
            return false;
        }

        return Verify(publicKeyBytes, Encoding.UTF8.GetBytes(message), signatureBytes);
    }

    /// <summary>
    /// Verifies a raw 64-byte Ed25519 signature against a 32-byte public key and raw message bytes.
    /// </summary>
    public static bool Verify(
        ReadOnlySpan<byte> publicKey32,
        ReadOnlySpan<byte> messageBytes,
        ReadOnlySpan<byte> signature64)
    {
        if (publicKey32.Length != PublicKeySizeBytes || signature64.Length != SignatureSizeBytes)
        {
            return false;
        }

        try
        {
            var publicKey = new Ed25519PublicKeyParameters(publicKey32.ToArray(), 0);
            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, publicKey);
            var payload = messageBytes.ToArray();
            verifier.BlockUpdate(payload, 0, payload.Length);
            return verifier.VerifySignature(signature64.ToArray());
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Encodes bytes using unpadded RFC 4648 base64url (<c>-</c>, <c>_</c>, no <c>=</c>).
    /// </summary>
    public static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// Attempts to decode an unpadded RFC 4648 base64url string into raw bytes.
    /// Rejects strings containing standard base64 characters (<c>+</c>, <c>/</c>) or padding (<c>=</c>).
    /// </summary>
    public static bool TryBase64UrlDecode(string? encoded, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(encoded))
        {
            return false;
        }

        if (encoded.IndexOfAny(['+', '/', '=', ' ', '\t', '\r', '\n']) >= 0)
        {
            return false;
        }

        var remainder = encoded.Length % 4;
        if (remainder == 1)
        {
            return false;
        }

        var padded = encoded.Replace('-', '+').Replace('_', '/');
        padded = remainder switch
        {
            2 => padded + "==",
            3 => padded + "=",
            _ => padded,
        };

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    /// <summary>
    /// Validates that <paramref name="algorithm"/> equals <see cref="MirrorProtocolConstants.DeviceKeyAlgorithmEd25519"/>.
    /// </summary>
    public static bool IsSupportedKeyAlgorithm(string? algorithm)
    {
        return string.Equals(algorithm, MirrorProtocolConstants.DeviceKeyAlgorithmEd25519, StringComparison.Ordinal);
    }
}

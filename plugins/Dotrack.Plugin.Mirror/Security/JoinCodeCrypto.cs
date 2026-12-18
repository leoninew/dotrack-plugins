using System.Security.Cryptography;
using System.Text;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Cryptographic helpers for <c>mirror-join-code</c> (<c>SPEC.md</c> Section 11):
/// CSPRNG code generation, Crockford Base32 subset normalization, canonical message construction,
/// and constant-time HMAC-SHA256 proof computation/verification.
/// </summary>
public static class JoinCodeCrypto
{
    private const int HmacSha256SizeBytes = 32;

    /// <summary>
    /// Generates a new cryptographically random 8-character join code formatted as <c>XXXX-XXXX</c>
    /// using the unambiguous 30-character Crockford Base32 subset alphabet.
    /// </summary>
    public static string Generate()
    {
        Span<char> chars = stackalloc char[MirrorProtocolConstants.JoinCodeLength];
        var alphabet = MirrorProtocolConstants.JoinCodeAlphabet;
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return FormatDisplay(new string(chars));
    }

    /// <summary>
    /// Strips hyphens and whitespace, converts ASCII letters to uppercase, and validates that the resulting
    /// join code has length <see cref="MirrorProtocolConstants.JoinCodeLength"/> and uses only
    /// <see cref="MirrorProtocolConstants.JoinCodeAlphabet"/>.
    /// </summary>
    public static bool TryNormalize(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        Span<char> buffer = stackalloc char[MirrorProtocolConstants.JoinCodeLength];
        var written = 0;
        var alphabet = MirrorProtocolConstants.JoinCodeAlphabet;

        foreach (var ch in input)
        {
            if (ch == '-' || char.IsWhiteSpace(ch))
            {
                continue;
            }

            if (written >= MirrorProtocolConstants.JoinCodeLength)
            {
                return false;
            }

            var upper = char.ToUpperInvariant(ch);
            if (!alphabet.Contains(upper, StringComparison.Ordinal))
            {
                return false;
            }

            buffer[written++] = upper;
        }

        if (written != MirrorProtocolConstants.JoinCodeLength)
        {
            return false;
        }

        normalized = new string(buffer);
        return true;
    }

    /// <summary>
    /// Normalizes a user-supplied join code or throws <see cref="CommandUsageException"/> (exit code 2).
    /// </summary>
    public static string NormalizeOrThrow(string? input, string? commandName = null, string? optionName = "--join-code")
    {
        if (!TryNormalize(input, out var normalized))
        {
            throw new CommandUsageException(
                "Invalid join code format. Expected an 8-character code (for example, XXXX-XXXX) using alphabet ABCDEFGHJKMNPQRSTVWXYZ23456789.",
                commandName,
                optionName);
        }

        return normalized;
    }

    /// <summary>
    /// Formats a normalized 8-character join code as <c>XXXX-XXXX</c> for human display.
    /// </summary>
    public static string FormatDisplay(string normalizedOrRaw)
    {
        if (!TryNormalize(normalizedOrRaw, out var normalized))
        {
            throw new ArgumentException("Invalid join code.", nameof(normalizedOrRaw));
        }

        return $"{normalized[..4]}-{normalized[4..]}";
    }

    /// <summary>
    /// Constructs the domain-separated UTF-8 canonical message signed by the join code HMAC-SHA256 key.
    /// </summary>
    public static string BuildJoinProofMessage(
        string agentId,
        string clientDeviceId,
        string clientPublicKey,
        string clientProofIssuedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientDeviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientProofIssuedAt);

        return string.Concat(
            MirrorProtocolConstants.JoinCodeDomainPrefix,
            "\n",
            agentId.Trim(),
            "\n",
            clientDeviceId.Trim(),
            "\n",
            clientPublicKey.Trim(),
            "\n",
            clientProofIssuedAt.Trim());
    }

    /// <summary>
    /// Computes the unpadded base64url HMAC-SHA256 <c>joinProof</c> bound to the pairing request parameters.
    /// </summary>
    public static string ComputeProof(
        string joinCode,
        string agentId,
        string clientDeviceId,
        string clientPublicKey,
        string clientProofIssuedAt)
    {
        var macBytes = ComputeProofBytes(joinCode, agentId, clientDeviceId, clientPublicKey, clientProofIssuedAt);
        try
        {
            return Ed25519DeviceCrypto.Base64UrlEncode(macBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macBytes);
        }
    }

    /// <summary>
    /// Verifies <paramref name="expectedProof"/> against <paramref name="joinCode"/> using constant-time byte comparison.
    /// </summary>
    public static bool VerifyProof(
        string joinCode,
        string agentId,
        string clientDeviceId,
        string clientPublicKey,
        string clientProofIssuedAt,
        string? expectedProof)
    {
        if (string.IsNullOrWhiteSpace(expectedProof) ||
            expectedProof.Length > MirrorProtocolConstants.MaxJoinProofLength ||
            !TryNormalize(joinCode, out var normalized))
        {
            return false;
        }

        if (!Ed25519DeviceCrypto.TryBase64UrlDecode(expectedProof.Trim(), out var providedBytes) ||
            providedBytes.Length != HmacSha256SizeBytes)
        {
            return false;
        }

        // Enforce canonical unpadded base64url encoding without whitespace/padding anomalies.
        if (!string.Equals(Ed25519DeviceCrypto.Base64UrlEncode(providedBytes), expectedProof.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        var computedBytes = ComputeProofBytes(normalized, agentId, clientDeviceId, clientPublicKey, clientProofIssuedAt);
        try
        {
            return CryptographicOperations.FixedTimeEquals(computedBytes, providedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(computedBytes);
            CryptographicOperations.ZeroMemory(providedBytes);
        }
    }

    private static byte[] ComputeProofBytes(
        string joinCode,
        string agentId,
        string clientDeviceId,
        string clientPublicKey,
        string clientProofIssuedAt)
    {
        if (!TryNormalize(joinCode, out var normalized))
        {
            throw new ArgumentException("Invalid join code.", nameof(joinCode));
        }

        var canonical = BuildJoinProofMessage(agentId, clientDeviceId, clientPublicKey, clientProofIssuedAt);
        var keyBytes = Encoding.UTF8.GetBytes(normalized);
        var msgBytes = Encoding.UTF8.GetBytes(canonical);
        try
        {
            return HMACSHA256.HashData(keyBytes, msgBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }
}

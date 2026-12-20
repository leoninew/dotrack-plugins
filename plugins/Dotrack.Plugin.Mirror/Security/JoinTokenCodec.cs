using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Decoded payload of a self-contained <c>dmj1_...</c> join token (<c>SPEC.md</c> Section 13).
/// </summary>
public sealed record JoinTokenPayload
{
    /// <summary>Schema version (must equal <see cref="MirrorProtocolConstants.JoinTokenVersion"/>).</summary>
    [JsonPropertyName("v")]
    public int Version { get; init; } = MirrorProtocolConstants.JoinTokenVersion;

    /// <summary>Normalized relay HTTP(S) base URL without trailing slash.</summary>
    [JsonPropertyName("r")]
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    [JsonPropertyName("a")]
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Human-formatted one-time join code (<c>XXXX-XXXX</c>).</summary>
    [JsonPropertyName("c")]
    public string JoinCode { get; init; } = string.Empty;

    /// <summary>Optional 16-character lowercase hex Ed25519 fingerprint of the target agent for fail-closed pinning.</summary>
    [JsonPropertyName("f")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentFingerprint { get; init; }
}

/// <summary>
/// Encodes and parses self-contained <c>dmj1_...</c> join tokens as specified in <c>protocol/mirror-v1/SPEC.md</c> Section 13.
/// </summary>
public static class JoinTokenCodec
{
    private static readonly JsonSerializerOptions TokenJsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>
    /// Validates and encodes a <see cref="JoinTokenPayload"/> into a canonical <c>dmj1_...</c> token string.
    /// </summary>
    public static string Encode(
        string relayUrl,
        string agentId,
        string joinCode,
        string? agentFingerprint = null)
    {
        return Encode(new JoinTokenPayload
        {
            Version = MirrorProtocolConstants.JoinTokenVersion,
            RelayUrl = relayUrl,
            AgentId = agentId,
            JoinCode = joinCode,
            AgentFingerprint = agentFingerprint,
        });
    }

    /// <summary>
    /// Validates and encodes <paramref name="payload"/> into a canonical <c>dmj1_...</c> token string.
    /// </summary>
    public static string Encode(JoinTokenPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var normalized = NormalizeAndValidate(payload, out var errorMessage);
        if (normalized is null)
        {
            throw new ArgumentException(errorMessage ?? "Invalid join token payload.", nameof(payload));
        }

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(normalized, TokenJsonOptions);
        var encoded = MirrorProtocolConstants.JoinTokenPrefix + Ed25519DeviceCrypto.Base64UrlEncode(jsonBytes);
        if (encoded.Length > MirrorProtocolConstants.MaxJoinTokenLength)
        {
            throw new ArgumentException(
                $"Encoded join token length ({encoded.Length}) exceeds maximum allowed length of {MirrorProtocolConstants.MaxJoinTokenLength}.",
                nameof(payload));
        }

        return encoded;
    }

    /// <summary>
    /// Attempts to decode and strictly validate a <c>dmj1_...</c> join token string.
    /// </summary>
    public static bool TryParse(string? rawToken, out JoinTokenPayload? payload, out string? errorMessage)
    {
        payload = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawToken))
        {
            errorMessage = "Join token cannot be empty.";
            return false;
        }

        var trimmed = rawToken.Trim();
        if (trimmed.Length > MirrorProtocolConstants.MaxJoinTokenLength)
        {
            errorMessage = $"Join token length exceeds maximum allowed length of {MirrorProtocolConstants.MaxJoinTokenLength}.";
            return false;
        }

        if (!trimmed.StartsWith(MirrorProtocolConstants.JoinTokenPrefix, StringComparison.Ordinal))
        {
            errorMessage = $"Invalid join token prefix. Expected '{MirrorProtocolConstants.JoinTokenPrefix}'.";
            return false;
        }

        var body = trimmed[MirrorProtocolConstants.JoinTokenPrefix.Length..];
        if (string.IsNullOrEmpty(body) ||
            body.Contains('=', StringComparison.Ordinal) ||
            !Ed25519DeviceCrypto.TryBase64UrlDecode(body, out var jsonBytes) ||
            jsonBytes.Length == 0)
        {
            errorMessage = "Join token body is not valid unpadded base64url.";
            return false;
        }

        // Enforce canonical unpadded base64url encoding without trailing garbage bits.
        if (!string.Equals(Ed25519DeviceCrypto.Base64UrlEncode(jsonBytes), body, StringComparison.Ordinal))
        {
            errorMessage = "Join token body is not canonical unpadded base64url.";
            return false;
        }

        JoinTokenPayload? raw;
        try
        {
            raw = JsonSerializer.Deserialize<JoinTokenPayload>(jsonBytes, TokenJsonOptions);
        }
        catch (JsonException ex)
        {
            errorMessage = $"Join token payload is not valid JSON: {ex.Message}";
            return false;
        }

        if (raw is null)
        {
            errorMessage = "Join token payload is null.";
            return false;
        }

        var normalized = NormalizeAndValidate(raw, out errorMessage);
        if (normalized is null)
        {
            return false;
        }

        payload = normalized;
        return true;
    }

    /// <summary>
    /// Parses a <c>dmj1_...</c> join token string or throws <see cref="CommandUsageException"/> (exit code 2).
    /// </summary>
    public static JoinTokenPayload ParseOrThrow(string? rawToken, string? commandName = null, string? optionName = "token")
    {
        if (!TryParse(rawToken, out var payload, out var errorMessage) || payload is null)
        {
            throw new CommandUsageException(
                errorMessage ?? "Invalid join token.",
                commandName,
                optionName);
        }

        return payload;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="fingerprint"/> is a valid 16-character lowercase hex fingerprint.
    /// </summary>
    public static bool IsValidFingerprint(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint) || fingerprint.Length != 16)
        {
            return false;
        }

        foreach (var ch in fingerprint)
        {
            var isLowerHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isLowerHex)
            {
                return false;
            }
        }

        return true;
    }

    private static JoinTokenPayload? NormalizeAndValidate(JoinTokenPayload raw, out string? errorMessage)
    {
        errorMessage = null;

        if (raw.Version != MirrorProtocolConstants.JoinTokenVersion)
        {
            errorMessage = $"Unsupported join token version '{raw.Version}'. Expected {MirrorProtocolConstants.JoinTokenVersion}.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw.RelayUrl))
        {
            errorMessage = "Join token relay URL ('r') is required.";
            return null;
        }

        var trimmedRelay = raw.RelayUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmedRelay, UriKind.Absolute, out var relayUri) ||
            (relayUri.Scheme is not ("http" or "https")) ||
            string.IsNullOrWhiteSpace(relayUri.Host))
        {
            errorMessage = $"Join token relay URL '{raw.RelayUrl}' must be an absolute http:// or https:// URL.";
            return null;
        }

        var trimmedAgent = raw.AgentId?.Trim() ?? string.Empty;
        if (!AgentIdValidator.IsValid(trimmedAgent))
        {
            errorMessage = $"Join token agent ID '{raw.AgentId}' is invalid.";
            return null;
        }

        if (!JoinCodeCrypto.TryNormalize(raw.JoinCode, out var normalizedCode))
        {
            errorMessage = "Join token join code ('c') is invalid.";
            return null;
        }

        string? validatedFingerprint = null;
        if (raw.AgentFingerprint is not null)
        {
            if (!IsValidFingerprint(raw.AgentFingerprint))
            {
                errorMessage = $"Join token agent fingerprint '{raw.AgentFingerprint}' must be 16 lowercase hexadecimal characters.";
                return null;
            }

            validatedFingerprint = raw.AgentFingerprint;
        }

        return new JoinTokenPayload
        {
            Version = MirrorProtocolConstants.JoinTokenVersion,
            RelayUrl = trimmedRelay,
            AgentId = trimmedAgent,
            JoinCode = JoinCodeCrypto.FormatDisplay(normalizedCode),
            AgentFingerprint = validatedFingerprint,
        };
    }
}

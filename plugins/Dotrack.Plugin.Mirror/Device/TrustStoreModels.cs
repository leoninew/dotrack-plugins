using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Exception raised for domain-level trust store failures (such as expired or missing pairings).
/// </summary>
public sealed class TrustStoreException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TrustStoreException"/> class.
    /// </summary>
    public TrustStoreException(string errorCode, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
    }

    /// <summary>Gets the canonical error code describing the trust store failure.</summary>
    public string ErrorCode { get; }
}

/// <summary>
/// Persisted entry in <c>&lt;DataDir&gt;/mirror/trusted-devices.json</c> representing an approved (or revoked) client device.
/// </summary>
public sealed record TrustedDeviceRecord
{
    /// <summary>Trusted client device identifier.</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>Unique grant identifier (<c>grt_&lt;24hex&gt;</c>).</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Human-friendly device label.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Key algorithm identifier (<c>ed25519</c>).</summary>
    public string KeyAlgorithm { get; init; } = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519;

    /// <summary>Client device 32-byte raw public key encoded as unpadded base64url.</summary>
    public string PublicKey { get; init; } = string.Empty;

    /// <summary>16-character lowercase hex SHA-256 prefix fingerprint.</summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when the device was approved.</summary>
    public string ApprovedAt { get; init; } = string.Empty;

    /// <summary>Whether this device grant has been revoked.</summary>
    public bool Revoked { get; init; }

    /// <summary>UTC RFC3339 timestamp when the grant was revoked, if applicable.</summary>
    public string? RevokedAt { get; init; }
}

/// <summary>
/// Persisted entry in <c>&lt;DataDir&gt;/mirror/pending-pairings.json</c> awaiting operator approval or rejection.
/// </summary>
public sealed record PendingPairingRecord
{
    /// <summary>Unique pairing request identifier (<c>pair_&lt;32hex&gt;</c>).</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Human-friendly label of the requesting client device.</summary>
    public string DeviceLabel { get; init; } = string.Empty;

    /// <summary>Short 6-digit confirmation code.</summary>
    public string ConfirmCode { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 expiration timestamp of the pairing request.</summary>
    public string ExpiresAt { get; init; } = string.Empty;

    /// <summary>Requesting client device identifier.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Key algorithm (<c>ed25519</c>).</summary>
    public string ClientKeyAlgorithm { get; init; } = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519;

    /// <summary>Requesting client device public key (base64url).</summary>
    public string ClientPublicKey { get; init; } = string.Empty;

    /// <summary>16-character lowercase hex SHA-256 fingerprint of <see cref="ClientPublicKey"/>.</summary>
    public string ClientFingerprint { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when the agent received the pairing request.</summary>
    public string ReceivedAt { get; init; } = string.Empty;
}

/// <summary>
/// Queued pairing decision in <c>&lt;DataDir&gt;/mirror/pair-decisions.json</c> consumed by a running <c>mirror agent</c>.
/// </summary>
public sealed record PairDecisionRecord
{
    /// <summary>Pairing request identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Whether the pairing request was approved.</summary>
    public bool Approved { get; init; }

    /// <summary>Assigned grant identifier when approved.</summary>
    public string? GrantId { get; init; }

    /// <summary>Associated client device identifier.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional rejection reason.</summary>
    public string? Reason { get; init; }

    /// <summary>UTC RFC3339 timestamp when the operator recorded the decision.</summary>
    public string DecidedAt { get; init; } = string.Empty;
}

/// <summary>
/// Queued revocation event in <c>&lt;DataDir&gt;/mirror/revocations.json</c> consumed by a running <c>mirror agent</c>.
/// </summary>
public sealed record GrantRevocationRecord
{
    /// <summary>Revoked grant identifier.</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Optional client device identifier associated with the grant.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>UTC RFC3339 timestamp when revocation occurred.</summary>
    public string RevokedAt { get; init; } = string.Empty;
}

/// <summary>
/// Client-side record in <c>&lt;DataDir&gt;/mirror/paired-targets.json</c> storing paired remote agent metadata.
/// Never stores private keys or bearer tokens.
/// </summary>
public sealed record PairedTargetRecord
{
    /// <summary>Paired target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Relay base URL used during pairing.</summary>
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Grant identifier issued by the target agent.</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Local client device identifier used for pairing.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Fingerprint of the local device key paired with this agent.</summary>
    public string DeviceFingerprint { get; init; } = string.Empty;

    /// <summary>Pinned Ed25519 device identifier of the paired remote agent (Stage 4).</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Pinned 32-byte raw Ed25519 public key (base64url) of the paired remote agent (Stage 4).</summary>
    public string? AgentPublicKey { get; init; }

    /// <summary>Pinned 16-character lowercase hex SHA-256 fingerprint of <see cref="AgentPublicKey"/> (Stage 4).</summary>
    public string? AgentFingerprint { get; init; }

    /// <summary>UTC RFC3339 timestamp when pairing completed.</summary>
    public string PairedAt { get; init; } = string.Empty;

    /// <summary>Optional human-friendly local alias for multi-host routing (unique across aliases and agent IDs).</summary>
    public string? Alias { get; init; }

    /// <summary>Optional local classification tags attached to this paired host.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Optional UTC RFC3339 timestamp when this paired host was last used by a client command.</summary>
    public string? LastUsedAt { get; init; }
}

/// <summary>
/// Result returned by <see cref="TrustedDeviceStore.ApprovePairing"/>.
/// </summary>
public sealed record TrustApproveResult(
    string RequestId,
    string ConfirmCode,
    TrustedDeviceRecord Device);

/// <summary>
/// Result returned by <see cref="TrustedDeviceStore.RejectPairing"/>.
/// </summary>
public sealed record TrustRejectResult(
    string RequestId,
    string ConfirmCode,
    string ClientDeviceId,
    string Reason);

/// <summary>
/// Result returned by <see cref="TrustedDeviceStore.RevokeDevice"/>.
/// </summary>
public sealed record TrustRevokeResult(
    TrustedDeviceRecord Device,
    bool AlreadyRevoked);

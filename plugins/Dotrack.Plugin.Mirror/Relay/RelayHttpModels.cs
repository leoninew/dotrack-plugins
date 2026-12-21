using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Relay;

/// <summary>
/// Response payload returned by <c>GET /healthz</c> on <c>mirror-relay</c>.
/// </summary>
public sealed record RelayHealthResponse
{
    /// <summary>Health status string (expected <c>"ok"</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Relay serving mode (<c>direct_tls</c>, <c>trusted_proxy</c>, or <c>http</c>).</summary>
    public string Mode { get; init; } = string.Empty;

    /// <summary>Relay binary version.</summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>Number of currently connected online agents.</summary>
    public int OnlineAgents { get; init; }
}

/// <summary>
/// Single online agent record returned by <c>GET /v1/agents</c>.
/// </summary>
public sealed record RelayAgentInfo
{
    /// <summary>Agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Authenticated agent Ed25519 device identifier (Stage 4).</summary>
    public string? DeviceId { get; init; }

    /// <summary>16-character lowercase hex SHA-256 fingerprint of the agent's Ed25519 public key (Stage 4).</summary>
    public string? Fingerprint { get; init; }

    /// <summary>Current monotonic tunnel generation.</summary>
    public long Generation { get; init; }

    /// <summary>Agent operating system.</summary>
    public string Os { get; init; } = string.Empty;

    /// <summary>Agent CPU architecture.</summary>
    public string Arch { get; init; } = string.Empty;

    /// <summary>Agent host name.</summary>
    public string Hostname { get; init; } = string.Empty;

    /// <summary>Agent default working directory.</summary>
    public string WorkDir { get; init; } = string.Empty;

    /// <summary>Agent software version.</summary>
    public string AgentVersion { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when the current tunnel connected.</summary>
    public string ConnectedAt { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp of the last heartbeat.</summary>
    public string LastHeartbeatAt { get; init; } = string.Empty;

    /// <summary>Number of active command execution streams on this agent.</summary>
    public int ActiveStreams { get; init; }

    /// <summary>Optional Stage 3 capability/routing tags declared by the agent.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Optional Stage 3 policy, exposed tools, and feature capabilities declared by the agent.</summary>
    public AgentCapabilitiesPayload? Capabilities { get; init; }
}

/// <summary>
/// Response payload returned by <c>GET /v1/agents</c>.
/// </summary>
public sealed record RelayAgentsResponse
{
    /// <summary>List of currently online agents.</summary>
    public IReadOnlyList<RelayAgentInfo> Agents { get; init; } = [];
}

/// <summary>
/// Response payload returned by <c>GET /v1/agents/{agentId}</c>.
/// </summary>
public sealed record RelayAgentDetailResponse
{
    /// <summary>Online agent snapshot including optional Stage 3 tags and capabilities.</summary>
    public RelayAgentInfo Agent { get; init; } = new();
}

/// <summary>
/// Request payload for <c>POST /v1/jobs</c> (Stage 3 background job control).
/// </summary>
public sealed record JobControlHttpRequest
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Control action: <c>list</c>, <c>status</c>, <c>logs</c>, or <c>cancel</c>.</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Target job identifier (required for <c>status</c>, <c>logs</c>, and <c>cancel</c>).</summary>
    public string? JobId { get; init; }

    /// <summary>Maximum trailing bytes to read for <c>logs</c> (optional).</summary>
    public int? TailBytes { get; init; }

    /// <summary>Optional Stage 1 caller authentication token.</summary>
    public string? CallerToken { get; init; }

    /// <summary>Optional Stage 2 client device identifier.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional Stage 2 short-lived device authentication token.</summary>
    public string? DeviceAuthToken { get; init; }
}

/// <summary>
/// Structured error JSON returned by <c>mirror-relay</c> HTTP endpoints.
/// </summary>
public sealed record RelayHttpErrorResponse
{
    /// <summary>Canonical protocol error code.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Human-readable error description.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Request payload for <c>POST /v1/pairings</c>.
/// </summary>
public sealed record CreatePairingRequest
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Human-friendly label describing the requesting client device.</summary>
    public string DeviceLabel { get; init; } = string.Empty;

    /// <summary>Client device identifier.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Client key algorithm (<c>ed25519</c>).</summary>
    public string ClientKeyAlgorithm { get; init; } = "ed25519";

    /// <summary>Client 32-byte raw public key encoded as unpadded base64url.</summary>
    public string ClientPublicKey { get; init; } = string.Empty;

    /// <summary>Ed25519 proof-of-possession signature encoded as unpadded base64url.</summary>
    public string ClientProof { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when <see cref="ClientProof"/> was generated.</summary>
    public string ClientProofIssuedAt { get; init; } = string.Empty;

    /// <summary>Optional unpadded base64url HMAC-SHA256 one-time join-code proof (<c>SPEC.md</c> Section 11).</summary>
    public string? JoinProof { get; init; }
}

/// <summary>
/// Response payload returned by <c>POST /v1/pairings</c>.
/// </summary>
public sealed record CreatePairingResponse
{
    /// <summary>Unique pairing request identifier (<c>pair_&lt;32hex&gt;</c>).</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Short 6-digit out-of-band confirmation code.</summary>
    public string ConfirmCode { get; init; } = string.Empty;

    /// <summary>Ephemeral claim secret presented in <c>X-Mirror-Claim-Secret</c> when polling status.</summary>
    public string ClaimSecret { get; init; } = string.Empty;

    /// <summary>Current pairing status (<c>pending</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Optional machine-readable rejection reason (for example, <c>join_code_invalid</c>).</summary>
    public string? Reason { get; init; }

    /// <summary>UTC RFC3339 expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;
}

/// <summary>
/// Response payload returned by <c>GET /v1/pairings/{requestId}</c>.
/// </summary>
public sealed record PairingStatusResponse
{
    /// <summary>Unique pairing request identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Short 6-digit confirmation code.</summary>
    public string ConfirmCode { get; init; } = string.Empty;

    /// <summary>Status (<c>pending</c>, <c>approved</c>, <c>rejected</c>, <c>expired</c>, or <c>offline</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Assigned grant identifier when <see cref="Status"/> is <c>approved</c>.</summary>
    public string? GrantId { get; init; }

    /// <summary>Agent Ed25519 device identifier returned on approval for client TOFU pinning (Stage 4).</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 public key (base64url) returned on approval for pinning (Stage 4).</summary>
    public string? AgentPublicKey { get; init; }

    /// <summary>16-character lowercase hex SHA-256 fingerprint of <see cref="AgentPublicKey"/> (Stage 4).</summary>
    public string? AgentFingerprint { get; init; }

    /// <summary>Optional machine-readable rejection reason (for example, <c>join_code_invalid</c>).</summary>
    public string? Reason { get; init; }

    /// <summary>UTC RFC3339 expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;
}

/// <summary>
/// Request payload for <c>POST /v1/auth/challenge</c>.
/// </summary>
public sealed record DeviceAuthChallengeRequest
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Client device identifier.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;
}

/// <summary>
/// Response payload returned by <c>POST /v1/auth/challenge</c>.
/// </summary>
public sealed record DeviceAuthChallengeResponse
{
    /// <summary>Single-use challenge identifier.</summary>
    public string ChallengeId { get; init; } = string.Empty;

    /// <summary>High-entropy nonce to sign with the device private key.</summary>
    public string Nonce { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 challenge expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;
}

/// <summary>
/// Request payload for <c>POST /v1/auth/exchange</c>.
/// </summary>
public sealed record DeviceAuthExchangeRequest
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Single-use challenge identifier.</summary>
    public string ChallengeId { get; init; } = string.Empty;

    /// <summary>Client device identifier.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Ed25519 signature over the canonical <c>device-auth</c> message encoded as unpadded base64url.</summary>
    public string Signature { get; init; } = string.Empty;
}

/// <summary>
/// Response payload returned by <c>POST /v1/auth/exchange</c>.
/// </summary>
public sealed record DeviceAuthExchangeResponse
{
    /// <summary>Authorization status (<c>authorized</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Grant identifier bound to the issued token.</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Short-lived opaque device authentication token (<c>mdt_...</c>).</summary>
    public string DeviceToken { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 expiration timestamp of <see cref="DeviceToken"/>.</summary>
    public string ExpiresAt { get; init; } = string.Empty;
}

/// <summary>
/// Request payload for <c>POST /v1/auth/revoke</c> (symmetric client-initiated unbinding).
/// </summary>
public sealed record DeviceSelfRevokeRequest
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Client device identifier owning <see cref="GrantId"/>.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Persistent grant identifier to revoke (<c>grt_...</c>).</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp signed in the canonical <c>self-revoke</c> message.</summary>
    public string Timestamp { get; init; } = string.Empty;

    /// <summary>Ed25519 signature encoded as unpadded base64url.</summary>
    public string Signature { get; init; } = string.Empty;
}

/// <summary>
/// Response payload returned by <c>POST /v1/auth/revoke</c>.
/// </summary>
public sealed record DeviceSelfRevokeResponse
{
    /// <summary>Whether the revocation completed successfully.</summary>
    public bool Ok { get; init; }

    /// <summary>Whether the grant is revoked on the agent after this call.</summary>
    public bool Revoked { get; init; }

    /// <summary>Whether the grant had already been revoked prior to this call.</summary>
    public bool AlreadyRevoked { get; init; }

    /// <summary>Revoked grant identifier.</summary>
    public string GrantId { get; init; } = string.Empty;
}

/// <summary>
/// Local Ed25519 device credentials used to sign read-only relay HTTP API calls
/// (<c>GET /v1/agents</c>, <c>GET /v1/agents/{agentId}</c>) when no Bearer API token is configured.
/// </summary>
public sealed record RelayApiDeviceAuth(
    string AgentId,
    string DeviceId,
    string PrivateKeySeed);

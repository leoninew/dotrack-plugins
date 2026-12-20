using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Aggregated agent-side status snapshot returned by <see cref="IAgentControlPlane.GetStatus"/>.
/// </summary>
public sealed record AgentControlPlaneStatus
{
    /// <summary>Schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether the local agent process described by <see cref="RuntimeState"/> is currently alive and active.</summary>
    public bool IsAlive { get; init; }

    /// <summary>Latest persisted runtime state from <c>runtime-state.json</c>, if present.</summary>
    public AgentRuntimeState? RuntimeState { get; init; }

    /// <summary>Number of non-revoked trusted client devices.</summary>
    public int TrustedDeviceCount { get; init; }

    /// <summary>Number of non-expired pending pairing requests.</summary>
    public int PendingPairingCount { get; init; }

    /// <summary>Number of currently active (non-expired, non-exhausted) one-time join codes.</summary>
    public int ActiveJoinCodeCount { get; init; }

    /// <summary>Currently active execution and file transfer sessions when alive.</summary>
    public IReadOnlyList<ActiveSessionSnapshot> ActiveSessions { get; init; } = [];
}

/// <summary>
/// Issued self-contained join token result returned by <see cref="IAgentControlPlane.IssueJoinToken"/>.
/// </summary>
public sealed record IssuedJoinTokenResult
{
    /// <summary>Schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Normalized relay base URL.</summary>
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Agent Ed25519 16-char lowercase hex fingerprint embedded in the token, if available.</summary>
    public string? AgentFingerprint { get; init; }

    /// <summary>Unique join code record identifier.</summary>
    public string CodeId { get; init; } = string.Empty;

    /// <summary>Human-formatted 8-character join code (<c>XXXX-XXXX</c>).</summary>
    public string JoinCode { get; init; } = string.Empty;

    /// <summary>Self-contained <c>dmj1_...</c> join token.</summary>
    public string JoinToken { get; init; } = string.Empty;

    /// <summary>Copy-pasteable CLI join command (<c>dotrack mirror join dmj1_...</c>).</summary>
    public string JoinCommand { get; init; } = string.Empty;

    /// <summary>Maximum allowed uses.</summary>
    public int MaxUses { get; init; }

    /// <summary>Time-to-live in seconds.</summary>
    public int TtlSeconds { get; init; }

    /// <summary>ISO-8601 UTC expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;
}

/// <summary>
/// Result of enqueuing a control action on the local agent.
/// </summary>
public sealed record AgentControlActionResult
{
    /// <summary>Schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether the requested control action succeeded.</summary>
    public bool Ok { get; init; }

    /// <summary>Action identifier executed or enqueued.</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Enqueued control command record, if queued for an active agent.</summary>
    public AgentControlCommand? Command { get; init; }

    /// <summary>Whether an active local agent process was detected at enqueue time.</summary>
    public bool AgentWasAlive { get; init; }

    /// <summary>Optional revocation result when <c>--revoke</c> was requested.</summary>
    public TrustRevokeResult? RevokeResult { get; init; }

    /// <summary>Human-readable summary message.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// UI-agnostic control plane contract for operating a local mirror agent host.
/// Shared by CLI commands (<c>up</c>, <c>status</c>, <c>disconnect</c>) and future GUI/tray/Web frontends.
/// </summary>
public interface IAgentControlPlane
{
    /// <summary>Reads aggregated runtime state, active sessions, and trust/join-code counts.</summary>
    AgentControlPlaneStatus GetStatus(string dataDirectory, DateTimeOffset? now = null);

    /// <summary>Issues a fresh one-time join code and encodes a self-contained <c>dmj1_...</c> join token.</summary>
    IssuedJoinTokenResult IssueJoinToken(
        string dataDirectory,
        string agentId,
        string relayUrl,
        int ttlSeconds,
        int maxUses,
        string? label = null,
        string? agentFingerprint = null);

    /// <summary>Enqueues an operator command to disconnect a single active stream by <paramref name="streamId"/>.</summary>
    AgentControlActionResult DisconnectSession(string dataDirectory, uint streamId);

    /// <summary>
    /// Enqueues an operator command to disconnect all active streams for <paramref name="deviceOrGrantId"/>,
    /// optionally revoking persistent device trust when <paramref name="revoke"/> is <see langword="true"/>.
    /// </summary>
    AgentControlActionResult DisconnectDevice(string dataDirectory, string deviceOrGrantId, bool revoke = false);

    /// <summary>Enqueues an operator command to gracefully stop the running local agent process.</summary>
    AgentControlActionResult StopAgent(string dataDirectory);
}

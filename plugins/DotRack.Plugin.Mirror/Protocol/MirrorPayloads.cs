namespace DotRack.Plugin.Mirror.Protocol;

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthHello"/> (<c>type = 1, streamId = 0</c>).
/// </summary>
public sealed record AuthHelloPayload
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Agent authentication secret presented over TLS tunnel.</summary>
    public string AgentSecret { get; init; } = string.Empty;

    /// <summary>Operating system identifier (<c>linux</c>, <c>windows</c>, <c>darwin</c>).</summary>
    public string Os { get; init; } = string.Empty;

    /// <summary>CPU architecture (<c>amd64</c>, <c>arm64</c>).</summary>
    public string Arch { get; init; } = string.Empty;

    /// <summary>Host machine name.</summary>
    public string Hostname { get; init; } = string.Empty;

    /// <summary>Default working directory reported by the agent.</summary>
    public string WorkDir { get; init; } = string.Empty;

    /// <summary>Mirror plugin / agent version string.</summary>
    public string AgentVersion { get; init; } = string.Empty;

    /// <summary>Protocol major version (must be <c>1</c>).</summary>
    public int ProtocolVersion { get; init; } = MirrorProtocolConstants.Version;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthOk"/> (<c>type = 2, streamId = 0</c>).
/// </summary>
public sealed record AuthOkPayload
{
    /// <summary>Authenticated agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Monotonically increasing tunnel generation number.</summary>
    public long Generation { get; init; }

    /// <summary>Negotiated heartbeat interval in seconds.</summary>
    public int HeartbeatIntervalSec { get; init; } = MirrorProtocolConstants.HeartbeatIntervalSeconds;

    /// <summary>Negotiated heartbeat timeout in seconds.</summary>
    public int HeartbeatTimeoutSec { get; init; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <summary>Negotiated per-stream sliding window size in bytes.</summary>
    public int StreamWindowBytes { get; init; } = MirrorProtocolConstants.StreamWindowBytes;

    /// <summary>Negotiated maximum payload chunk size in bytes.</summary>
    public int MaxChunkBytes { get; init; } = MirrorProtocolConstants.MaxChunkBytes;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthError"/> (<c>type = 3, streamId = 0</c>).
/// </summary>
public sealed record AuthErrorPayload
{
    /// <summary>Canonical protocol error code.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Human-readable authentication error message.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.Ping"/> end-to-end probe (<c>type = 4, streamId = 0</c>).
/// </summary>
public sealed record PingPayload
{
    /// <summary>Target agent identifier being probed.</summary>
    public string? AgentId { get; init; }

    /// <summary>Client Unix epoch timestamp in milliseconds.</summary>
    public long? ClientTsMs { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.Pong"/> end-to-end probe response (<c>type = 5, streamId = 0</c>).
/// </summary>
public sealed record PongPayload
{
    /// <summary>Target agent identifier that responded.</summary>
    public string? AgentId { get; init; }

    /// <summary>Whether the target agent was online and answered the probe.</summary>
    public bool AgentOnline { get; init; }

    /// <summary>Current tunnel generation of the responding agent.</summary>
    public long Generation { get; init; }

    /// <summary>Relay-to-agent round-trip latency in milliseconds.</summary>
    public long RelayRttMs { get; init; }

    /// <summary>Echoed client Unix epoch timestamp in milliseconds, if supplied.</summary>
    public long? ClientTsMs { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.ExecOpen"/> (<c>type = 20, streamId >= 1</c>).
/// </summary>
public sealed record ExecOpenPayload
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Unique request identifier for tracing and audit logging.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Optional caller authentication token forwarded opaquely to the target agent (Stage 1 compatibility).</summary>
    public string? CallerToken { get; init; }

    /// <summary>Optional client device identifier for Stage 2 zero-trust device authentication.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional short-lived bound device authentication token forwarded opaquely to the target agent.</summary>
    public string? DeviceAuthToken { get; init; }

    /// <summary>Non-empty command and argument vector.</summary>
    public IReadOnlyList<string> Argv { get; init; } = [];

    /// <summary>Whether to execute via the platform shell (<c>cmd.exe /c</c> or <c>/bin/sh -c</c>).</summary>
    public bool Shell { get; init; }

    /// <summary>Optional working directory override on the target agent.</summary>
    public string? Cwd { get; init; }

    /// <summary>Optional additional environment variables for the remote process.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Execution timeout in seconds (<c>&lt;= 0</c> uses agent default).</summary>
    public int TimeoutSec { get; init; }

    /// <summary>Whether standard input frames will follow.</summary>
    public bool HasStdin { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.ExecStarted"/> (<c>type = 21, streamId >= 1</c>).
/// </summary>
public sealed record ExecStartedPayload
{
    /// <summary>Request identifier matching <see cref="ExecOpenPayload.RequestId"/>.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Operating system process ID of the started remote process.</summary>
    public int Pid { get; init; }

    /// <summary>UTC RFC3339 timestamp when the process started.</summary>
    public string StartedAt { get; init; } = string.Empty;

    /// <summary>Optional grant ID when authorized via Stage 2 device authentication (used for instant revocation).</summary>
    public string? GrantId { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.ExecSignal"/> (<c>type = 25, streamId >= 1</c>).
/// </summary>
public sealed record ExecSignalPayload
{
    /// <summary>Signal name (<c>SIGINT</c>, <c>SIGTERM</c>, or <c>SIGKILL</c>).</summary>
    public string Signal { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.ExecExit"/> (<c>type = 26, streamId >= 1</c>).
/// </summary>
public sealed record ExecExitPayload
{
    /// <summary>Request identifier matching <see cref="ExecOpenPayload.RequestId"/>.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Exit code returned by the remote process (0-255).</summary>
    public int ExitCode { get; init; }

    /// <summary>Whether the remote process was terminated due to timeout.</summary>
    public bool TimedOut { get; init; }

    /// <summary>Whether the remote process was cancelled via signal or stream reset.</summary>
    public bool Cancelled { get; init; }

    /// <summary>Total execution duration in milliseconds.</summary>
    public long DurationMs { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.StreamWindow"/> (<c>type = 40, streamId >= 1</c>).
/// </summary>
public sealed record StreamWindowPayload
{
    /// <summary>Positive number of bytes to add to the peer's send window.</summary>
    public int DeltaBytes { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.StreamReset"/> (<c>type = 41, streamId >= 0</c>).
/// </summary>
public sealed record StreamResetPayload
{
    /// <summary>Canonical protocol error code explaining the reset.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Human-readable reset reason.</summary>
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.PairRequest"/> (<c>type = 10, streamId = 0</c>).
/// </summary>
public sealed record PairRequestPayload
{
    /// <summary>Unique pairing request identifier (<c>pair_&lt;32hex&gt;</c>).</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Human-friendly label describing the requesting client device.</summary>
    public string DeviceLabel { get; init; } = string.Empty;

    /// <summary>Short 6-digit confirmation code for out-of-band operator verification.</summary>
    public string ConfirmCode { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 expiration timestamp for this pairing ticket.</summary>
    public string ExpiresAt { get; init; } = string.Empty;

    /// <summary>Client device identifier.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Client key algorithm (expected <c>ed25519</c>).</summary>
    public string ClientKeyAlgorithm { get; init; } = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519;

    /// <summary>Client 32-byte raw public key encoded as unpadded base64url.</summary>
    public string ClientPublicKey { get; init; } = string.Empty;

    /// <summary>16-character lowercase hex SHA-256 prefix fingerprint of <see cref="ClientPublicKey"/>.</summary>
    public string ClientFingerprint { get; init; } = string.Empty;

    /// <summary>Ed25519 proof-of-possession signature encoded as unpadded base64url.</summary>
    public string ClientProof { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when <see cref="ClientProof"/> was issued.</summary>
    public string ClientProofIssuedAt { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.PairDecision"/> (<c>type = 11, streamId = 0</c>).
/// </summary>
public sealed record PairDecisionPayload
{
    /// <summary>Pairing request identifier being decided.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Whether the pairing request was approved.</summary>
    public bool Approved { get; init; }

    /// <summary>Assigned grant identifier (<c>grt_&lt;hex&gt;</c>) when approved.</summary>
    public string? GrantId { get; init; }

    /// <summary>Associated client device identifier.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional human-readable rejection reason.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.GrantRevoked"/> (<c>type = 12, streamId = 0</c>).
/// </summary>
public sealed record GrantRevokedPayload
{
    /// <summary>Revoked grant identifier.</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Optional client device identifier associated with the revoked grant.</summary>
    public string? ClientDeviceId { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.GrantRevokedAck"/> (<c>type = 13, streamId = 0</c>).
/// </summary>
public sealed record GrantRevokedAckPayload
{
    /// <summary>Revoked grant identifier acknowledged by the relay.</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Number of in-flight execution streams closed immediately by the relay.</summary>
    public int ClosedStreams { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.DeviceAuthChallenge"/> (<c>type = 14, streamId = 0</c>).
/// </summary>
public sealed record DeviceAuthChallengePayload
{
    /// <summary>Relay RPC correlation identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Client device identifier requesting an authentication challenge.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.DeviceAuthChallengeResult"/> (<c>type = 15, streamId = 0</c>).
/// </summary>
public sealed record DeviceAuthChallengeResultPayload
{
    /// <summary>Relay RPC correlation identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Whether the challenge was successfully issued.</summary>
    public bool Ok { get; init; }

    /// <summary>Canonical error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Single-use challenge identifier (<c>chl_...</c>).</summary>
    public string? ChallengeId { get; init; }

    /// <summary>High-entropy nonce to be signed by the client device.</summary>
    public string? Nonce { get; init; }

    /// <summary>Target agent identifier.</summary>
    public string? AgentId { get; init; }

    /// <summary>UTC RFC3339 challenge expiration timestamp.</summary>
    public string? ExpiresAt { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.DeviceAuthExchange"/> (<c>type = 16, streamId = 0</c>).
/// </summary>
public sealed record DeviceAuthExchangePayload
{
    /// <summary>Relay RPC correlation identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Single-use challenge identifier previously issued by the agent.</summary>
    public string ChallengeId { get; init; } = string.Empty;

    /// <summary>Client device identifier signing the challenge.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Ed25519 signature over the canonical <c>device-auth</c> message encoded as unpadded base64url.</summary>
    public string Signature { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.DeviceAuthExchangeResult"/> (<c>type = 17, streamId = 0</c>).
/// </summary>
public sealed record DeviceAuthExchangeResultPayload
{
    /// <summary>Relay RPC correlation identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Whether the signature verified and a short-lived device token was issued.</summary>
    public bool Ok { get; init; }

    /// <summary>Canonical error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Trust grant identifier bound to the issued device token.</summary>
    public string? GrantId { get; init; }

    /// <summary>Short-lived opaque device authentication token (<c>mdt_...</c>).</summary>
    public string? DeviceToken { get; init; }

    /// <summary>Target agent identifier.</summary>
    public string? AgentId { get; init; }

    /// <summary>UTC RFC3339 expiration timestamp of <see cref="DeviceToken"/>.</summary>
    public string? ExpiresAt { get; init; }
}

using System.Text.Json.Serialization;

namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthHello"/> (<c>type = 1, streamId = 0</c>).
/// </summary>
public sealed record AuthHelloPayload
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Agent Ed25519 device identifier.</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>Public key algorithm identifier (expected <c>ed25519</c>).</summary>
    public string KeyAlgorithm { get; init; } = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519;

    /// <summary>Agent 32-byte raw Ed25519 public key encoded as unpadded base64url.</summary>
    public string PublicKey { get; init; } = string.Empty;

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

    /// <summary>Optional discovery tags declared by the agent (Stage 3).</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Optional capabilities and policy summary declared by the agent (Stage 3).</summary>
    public AgentCapabilitiesPayload? Capabilities { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthChallenge"/> (<c>type = 6, streamId = 0</c>).
/// </summary>
public sealed record AuthChallengePayload
{
    /// <summary>Single-use tunnel challenge identifier (<c>tchl_&lt;24hex&gt;</c>).</summary>
    public string ChallengeId { get; init; } = string.Empty;

    /// <summary>High-entropy 32-byte base64url challenge nonce.</summary>
    public string Nonce { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 challenge expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthResponse"/> (<c>type = 7, streamId = 0</c>).
/// </summary>
public sealed record AuthResponsePayload
{
    /// <summary>Challenge identifier matching <see cref="AuthChallengePayload.ChallengeId"/>.</summary>
    public string ChallengeId { get; init; } = string.Empty;

    /// <summary>Unpadded base64url 64-byte Ed25519 signature over the canonical <c>tunnel-auth</c> message.</summary>
    public string Signature { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.AuthOk"/> (<c>type = 2, streamId = 0</c>).
/// </summary>
public sealed record AuthOkPayload
{
    /// <summary>Authenticated agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Authenticated agent Ed25519 device identifier (Stage 4).</summary>
    public string? DeviceId { get; init; }

    /// <summary>16-character lowercase hex SHA-256 fingerprint of the authenticated agent public key (Stage 4).</summary>
    public string? Fingerprint { get; init; }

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

    /// <summary>Optional Stage 3 X25519 E2EE ephemeral handshake parameters from caller.</summary>
    public E2eeHandshakePayload? E2ee { get; init; }

    /// <summary>Optional Stage 3 detached background job flag.</summary>
    public bool? Detach { get; init; }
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

    /// <summary>Optional Stage 3 X25519 E2EE ephemeral handshake response from agent.</summary>
    public E2eeHandshakePayload? E2ee { get; init; }

    /// <summary>Optional Stage 3 detached background job identifier (<c>job_&lt;16hex&gt;</c>).</summary>
    public string? JobId { get; init; }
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
/// JSON payload for <see cref="MirrorFrameType.FileOpen"/> (<c>type = 30, streamId >= 1</c>).
/// </summary>
public sealed record FileOpenPayload
{
    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Caller-generated transfer request identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Transfer direction: <c>"upload"</c> or <c>"download"</c>.</summary>
    public string Direction { get; init; } = string.Empty;

    /// <summary>Target file path on the remote agent (relative paths resolve against the agent working directory).</summary>
    public string RemotePath { get; init; } = string.Empty;

    /// <summary>Total file size in bytes (required for <c>upload</c>; ignored or 0 for <c>download</c>).</summary>
    public long FileSize { get; init; }

    /// <summary>Requested chunk size in bytes (<c>65536..524288</c>, default <c>65536</c>).</summary>
    public int ChunkSize { get; init; } = MirrorProtocolConstants.DefaultFileChunkBytes;

    /// <summary>Requested per-stream sliding window in bytes (<c>524288..4194304</c>, default <c>524288</c>).</summary>
    public int WindowBytes { get; init; } = MirrorProtocolConstants.DefaultFileWindowBytes;

    /// <summary>Whether resumable transfer via sibling <c>.part</c> files is enabled (default <see langword="true"/>).</summary>
    public bool Resume { get; init; } = true;

    /// <summary>Whether overwriting an existing final target file is permitted (default <see langword="false"/>).</summary>
    public bool Overwrite { get; init; }

    /// <summary>Optional existing local <c>.part</c> byte length when requesting a <c>download</c> resume.</summary>
    public long? ResumeOffset { get; init; }

    /// <summary>Optional 64-character lowercase hex SHA-256 of the local <c>.part</c> prefix when requesting a <c>download</c> resume.</summary>
    public string? ResumePrefixSha256 { get; init; }

    /// <summary>Optional source file modification timestamp in Unix milliseconds.</summary>
    public long? MtimeUnixMs { get; init; }

    /// <summary>Optional Stage 1 caller authentication token verified locally on the agent.</summary>
    public string? CallerToken { get; init; }

    /// <summary>Optional Stage 2 client device identifier.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional Stage 2 short-lived device authentication token (<c>mdt_*</c>).</summary>
    public string? DeviceAuthToken { get; init; }

    /// <summary>Optional Stage 3/4 X25519 E2EE ephemeral handshake parameters from caller.</summary>
    public E2eeHandshakePayload? E2ee { get; init; }

    /// <summary>Optional entry type (<c>"file"</c> default or <c>"directory"</c>; <c>SPEC.md</c> §12.4).</summary>
    public string? EntryType { get; init; }

    /// <summary>Optional stream compression mode (<c>"none"</c> default or <c>"gzip"</c>; <c>SPEC.md</c> §12.4).</summary>
    public string? Compression { get; init; }

    /// <summary>Optional regular file count for directory upload pre-scan (<c>SPEC.md</c> §12.4).</summary>
    public int? FileCount { get; init; }

    /// <summary>Optional estimated total uncompressed regular-file bytes for directory upload (<c>SPEC.md</c> §12.4).</summary>
    public long? TotalUncompressedBytes { get; init; }

    /// <summary>Optional glob exclude patterns for directory download (<c>&lt;= 64</c>; <c>SPEC.md</c> §12.4).</summary>
    public IReadOnlyList<string>? Excludes { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.FileReady"/> (<c>type = 31, streamId >= 1</c>).
/// </summary>
public sealed record FileReadyPayload
{
    /// <summary>Request identifier matching <see cref="FileOpenPayload.RequestId"/>.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Optional grant ID when authorized via Stage 2 device auth (bound by relay for live revocation).</summary>
    public string? GrantId { get; init; }

    /// <summary>Confirmed transfer direction (<c>"upload"</c> or <c>"download"</c>).</summary>
    public string Direction { get; init; } = string.Empty;

    /// <summary>Canonicalized remote file path on the agent.</summary>
    public string RemotePath { get; init; } = string.Empty;

    /// <summary>Authoritative file size in bytes (actual remote size for <c>download</c>; echoed size for <c>upload</c>).</summary>
    public long FileSize { get; init; }

    /// <summary>Negotiated effective chunk size in bytes.</summary>
    public int ChunkSize { get; init; }

    /// <summary>Negotiated effective per-stream sliding window in bytes.</summary>
    public int WindowBytes { get; init; }

    /// <summary>Agreed byte offset from which <c>FILE_CHUNK</c> streaming will start.</summary>
    public long ResumeOffset { get; init; }

    /// <summary>Optional 64-character lowercase hex SHA-256 of the agent's existing <c>.part</c> prefix for <c>upload</c> resume verification.</summary>
    public string? ResumePrefixSha256 { get; init; }

    /// <summary>Optional authoritative remote file modification timestamp in Unix milliseconds (populated on <c>download</c>).</summary>
    public long? MtimeUnixMs { get; init; }

    /// <summary>Optional signed Stage 4 X25519 E2EE handshake response from the agent.</summary>
    public E2eeHandshakePayload? E2ee { get; init; }

    /// <summary>Optional confirmed entry type (<c>"file"</c> or <c>"directory"</c>; <c>SPEC.md</c> §12.4).</summary>
    public string? EntryType { get; init; }

    /// <summary>Optional confirmed stream compression mode (<c>"none"</c> or <c>"gzip"</c>; <c>SPEC.md</c> §12.4).</summary>
    public string? Compression { get; init; }

    /// <summary>Optional regular file count for directory download pre-scan (<c>SPEC.md</c> §12.4).</summary>
    public int? FileCount { get; init; }

    /// <summary>Optional estimated total uncompressed regular-file bytes for directory download (<c>SPEC.md</c> §12.4).</summary>
    public long? TotalUncompressedBytes { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.FileDone"/> (<c>type = 33, streamId >= 1</c>).
/// </summary>
public sealed record FileDonePayload
{
    /// <summary>Request identifier matching <see cref="FileOpenPayload.RequestId"/>.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Optional canonical remote file path (populated by the agent on final <c>FILE_DONE(FlagFin)</c>).</summary>
    public string? RemotePath { get; init; }

    /// <summary>64-character lowercase hex SHA-256 digest of the complete file (<c>[0..totalBytes)</c>).</summary>
    public string Sha256 { get; init; } = string.Empty;

    /// <summary>Number of bytes newly transferred in this session (<c>totalBytes - resumeOffset</c>).</summary>
    public long BytesTransferred { get; init; }

    /// <summary>Complete file size in bytes.</summary>
    public long TotalBytes { get; init; }

    /// <summary>Optional file modification timestamp in Unix milliseconds.</summary>
    public long? MtimeUnixMs { get; init; }

    /// <summary>Optional count of regular files transferred when <c>entryType == "directory"</c> (<c>SPEC.md</c> §12.4).</summary>
    public int? FilesTransferred { get; init; }

    /// <summary>Optional actual wire payload bytes transferred (post-compression, pre-E2EE; <c>SPEC.md</c> §12.4).</summary>
    public long? WireBytesTransferred { get; init; }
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

    /// <summary>Optional unpadded base64url HMAC-SHA256 one-time join-code proof (<c>SPEC.md</c> Section 11).</summary>
    public string? JoinProof { get; init; }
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

    /// <summary>Agent Ed25519 device identifier returned on approval for client TOFU pinning (Stage 4).</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 public key (base64url) returned on approval for pinning (Stage 4).</summary>
    public string? AgentPublicKey { get; init; }

    /// <summary>16-character lowercase hex SHA-256 fingerprint of <see cref="AgentPublicKey"/> (Stage 4).</summary>
    public string? AgentFingerprint { get; init; }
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
/// JSON payload for <see cref="MirrorFrameType.GrantSelfRevoke"/> (<c>type = 8, streamId = 0</c>).
/// </summary>
public sealed record GrantSelfRevokePayload
{
    /// <summary>Relay RPC correlation identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Client device identifier owning <see cref="GrantId"/>.</summary>
    public string ClientDeviceId { get; init; } = string.Empty;

    /// <summary>Persistent grant identifier to revoke (<c>grt_...</c>).</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp signed in the canonical <c>self-revoke</c> message.</summary>
    public string Timestamp { get; init; } = string.Empty;

    /// <summary>64-byte raw Ed25519 signature encoded as unpadded base64url.</summary>
    public string Signature { get; init; } = string.Empty;
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.GrantSelfRevokeResult"/> (<c>type = 9, streamId = 0</c>).
/// </summary>
public sealed record GrantSelfRevokeResultPayload
{
    /// <summary>Relay RPC correlation identifier matching <see cref="GrantSelfRevokePayload.RequestId"/>.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Whether the self-revoke request succeeded (including idempotent already-revoked).</summary>
    public bool Ok { get; init; }

    /// <summary>Whether the grant is revoked on the agent after this operation.</summary>
    public bool Revoked { get; init; }

    /// <summary>Whether the grant had already been revoked prior to this request.</summary>
    public bool AlreadyRevoked { get; init; }

    /// <summary>Revoked grant identifier when <see cref="Ok"/> is <see langword="true"/>.</summary>
    public string? GrantId { get; init; }

    /// <summary>Number of active local streams immediately aborted on the agent.</summary>
    public int ClosedStreams { get; init; }

    /// <summary>Canonical error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Optional human-readable error message.</summary>
    public string? Message { get; init; }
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

/// <summary>
/// Single probed tool capability entry reported by an agent in <see cref="AgentCapabilitiesPayload"/>.
/// </summary>
public sealed record ExposedToolPayload
{
    /// <summary>Command or tool name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Whether the executable was found on the agent's <c>PATH</c>.</summary>
    public bool Available { get; init; }

    /// <summary>Resolved executable path when <see cref="Available"/> is <see langword="true"/>.</summary>
    public string? Path { get; init; }
}

/// <summary>
/// Capabilities and policy summary advertised by an agent during <c>AUTH_HELLO</c> (Stage 3).
/// </summary>
public sealed record AgentCapabilitiesPayload
{
    /// <summary>Effective policy mode (<c>unrestricted</c> or <c>allowlist</c>).</summary>
    public string PolicyMode { get; init; } = "unrestricted";

    /// <summary>Whether shell execution (<c>--shell</c>) is permitted by default policy.</summary>
    public bool AllowShell { get; init; } = true;

    /// <summary>Allowed command names when <see cref="PolicyMode"/> is <c>allowlist</c>.</summary>
    public IReadOnlyList<string>? AllowedCommands { get; init; }

    /// <summary>Probed availability of exposed or allowlisted tools on this agent.</summary>
    public IReadOnlyList<ExposedToolPayload>? ExposedTools { get; init; }

    /// <summary>Whether this agent supports Stage 3 X25519 + AES-256-GCM E2EE.</summary>
    [JsonPropertyName("supportsE2EE")]
    public bool SupportsE2ee { get; init; } = true;

    /// <summary>Whether this agent requires E2EE for all execution requests.</summary>
    [JsonPropertyName("requireE2EE")]
    public bool RequireE2ee { get; init; }

    /// <summary>Whether this agent supports Stage 3 detached background jobs (<c>--detach</c>).</summary>
    public bool SupportsDetach { get; init; } = true;
}

/// <summary>
/// Ephemeral X25519 key-exchange handshake metadata carried inside <c>EXEC_OPEN</c> and <c>EXEC_STARTED</c>.
/// </summary>
public sealed record E2eeHandshakePayload
{
    /// <summary>E2EE algorithm identifier (expected <c>x25519-aes256gcm</c>).</summary>
    public string Algorithm { get; init; } = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm;

    /// <summary>32-byte raw X25519 ephemeral public key encoded as unpadded base64url (43 characters).</summary>
    public string EphemeralPublicKey { get; init; } = string.Empty;

    /// <summary>Agent Ed25519 device identifier authenticating <c>EXEC_STARTED.e2ee</c> (Stage 4).</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 public key (base64url) authenticating <c>EXEC_STARTED.e2ee</c> (Stage 4).</summary>
    public string? AgentPublicKey { get; init; }

    /// <summary>Unpadded base64url 64-byte Ed25519 signature over the canonical <c>e2ee-handshake</c> message (Stage 4).</summary>
    public string? Signature { get; init; }
}

/// <summary>
/// Summary metadata describing a Stage 3 detached background job.
/// </summary>
public sealed record JobSummaryPayload
{
    /// <summary>Unique job identifier (<c>job_&lt;16hex&gt;</c>).</summary>
    public string JobId { get; init; } = string.Empty;

    /// <summary>Agent identifier hosting this job.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Command and arguments executed by this job.</summary>
    public IReadOnlyList<string> Argv { get; init; } = [];

    /// <summary>Whether the job ran in shell mode.</summary>
    public bool Shell { get; init; }

    /// <summary>Effective working directory of the job.</summary>
    public string? Cwd { get; init; }

    /// <summary>Job lifecycle status (<c>running</c>, <c>completed</c>, <c>failed</c>, <c>cancelled</c>, <c>timed_out</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Operating system process ID of the job.</summary>
    public int Pid { get; init; }

    /// <summary>Exit code once the job has finished, if available.</summary>
    public int? ExitCode { get; init; }

    /// <summary>UTC RFC3339 timestamp when the job started.</summary>
    public string StartedAt { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when the job finished, if completed.</summary>
    public string? CompletedAt { get; init; }

    /// <summary>Elapsed execution duration in milliseconds.</summary>
    public long? DurationMs { get; init; }

    /// <summary>Optional client device identifier that launched the job.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional trust grant identifier that authorized the job.</summary>
    public string? GrantId { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.JobControl"/> (<c>type = 18, streamId = 0</c>).
/// </summary>
public sealed record JobControlPayload
{
    /// <summary>Relay RPC correlation identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Control action (<c>list</c>, <c>status</c>, <c>logs</c>, or <c>cancel</c>).</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Target job identifier (required for <c>status</c>, <c>logs</c>, and <c>cancel</c>).</summary>
    public string? JobId { get; init; }

    /// <summary>Maximum trailing bytes to return for <c>logs</c>.</summary>
    public int? TailBytes { get; init; }

    /// <summary>Optional Stage 1 caller token forwarded opaquely to the target agent.</summary>
    public string? CallerToken { get; init; }

    /// <summary>Optional Stage 2 client device identifier.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Optional Stage 2 bound device authentication token forwarded opaquely to the target agent.</summary>
    public string? DeviceAuthToken { get; init; }
}

/// <summary>
/// JSON payload for <see cref="MirrorFrameType.JobControlResult"/> (<c>type = 19, streamId = 0</c>).
/// </summary>
public sealed record JobControlResultPayload
{
    /// <summary>Relay RPC correlation identifier matching <see cref="JobControlPayload.RequestId"/>.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Whether the job control operation succeeded.</summary>
    public bool Ok { get; init; }

    /// <summary>Canonical error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Optional human-readable status or error message.</summary>
    public string? Message { get; init; }

    /// <summary>Job list returned for <c>action = "list"</c>.</summary>
    public IReadOnlyList<JobSummaryPayload>? Jobs { get; init; }

    /// <summary>Job summary returned for <c>status</c>, <c>logs</c>, or <c>cancel</c>.</summary>
    public JobSummaryPayload? Job { get; init; }

    /// <summary>Captured standard output returned for <c>action = "logs"</c>.</summary>
    public string? Stdout { get; init; }

    /// <summary>Captured standard error returned for <c>action = "logs"</c>.</summary>
    public string? Stderr { get; init; }

    /// <summary>Indicates whether <see cref="Stdout"/> or <see cref="Stderr"/> was truncated by <c>tailBytes</c>.</summary>
    public bool? Truncated { get; init; }
}

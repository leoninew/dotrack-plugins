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

    /// <summary>Optional caller authentication token forwarded opaquely to the target agent.</summary>
    public string? CallerToken { get; init; }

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

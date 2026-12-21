namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Canonical constants for the Phase 2 ControlPlane state, control commands, and NDJSON event schemas.
/// </summary>
public static class ControlPlaneSchema
{
    /// <summary>Current JSON schema version for <c>runtime-state.json</c>, NDJSON events, and new CLI JSON outputs.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Maximum age in seconds of <c>runtime-state.json.updatedAt</c> considered live.</summary>
    public const int LiveHeartbeatMaxAgeSeconds = 60;

    /// <summary>Maximum allowed absolute difference in seconds between recorded and live process start times.</summary>
    public const int ProcessStartTimeToleranceSeconds = 2;

    /// <summary>Environment variable indicating how the current agent process is hosted.</summary>
    public const string HostingModeEnvVar = "DOTRACK_MIRROR_HOSTING_MODE";

    /// <summary>Hosting mode for foreground interactive or direct CLI execution.</summary>
    public const string HostingModeForeground = "foreground";

    /// <summary>Hosting mode for OS user-level background service management.</summary>
    public const string HostingModeService = "service";

    /// <summary>Hosting mode for detached terminal-independent background fallback execution.</summary>
    public const string HostingModeDetached = "detached";

    /// <summary>Action identifier to abort a single active stream by <c>streamId</c>.</summary>
    public const string ActionDisconnectSession = "disconnect_session";

    /// <summary>Action identifier to abort all active streams belonging to a client device or grant.</summary>
    public const string ActionDisconnectDevice = "disconnect_device";

    /// <summary>Action identifier to gracefully stop the running agent process.</summary>
    public const string ActionStopAgent = "stop_agent";
}

/// <summary>
/// Non-secret snapshot of a single active execution or file transfer stream on an agent.
/// </summary>
public sealed record ActiveSessionSnapshot
{
    /// <summary>Protocol stream identifier (<c>&gt;= 1</c>).</summary>
    public uint StreamId { get; init; }

    /// <summary>Session kind: <c>exec</c>, <c>file_upload</c>, or <c>file_download</c>.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>Authenticated client device identifier, if available.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Authenticated grant identifier, if available.</summary>
    public string? GrantId { get; init; }

    /// <summary>Whether Stage 3 end-to-end encryption is active on this stream.</summary>
    public bool E2ee { get; init; }

    /// <summary>Short non-secret summary (for example, executable name or transfer path basename).</summary>
    public string? Summary { get; init; }

    /// <summary>ISO-8601 UTC timestamp when this stream started.</summary>
    public string StartedAt { get; init; } = string.Empty;
}

/// <summary>
/// Non-secret persisted runtime state snapshot written atomically to <c>&lt;DataDir&gt;/mirror/runtime-state.json</c>.
/// Never contains private keys, join codes, bearer tokens, device tokens, or caller tokens.
/// </summary>
public sealed record AgentRuntimeState
{
    /// <summary>Schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Operating system process identifier of the running agent.</summary>
    public int Pid { get; init; }

    /// <summary>ISO-8601 UTC start timestamp of the operating system process, used to guard against PID reuse.</summary>
    public string? ProcessStartTimeUtc { get; init; }

    /// <summary>Random per-process instance nonce (16 bytes lowercase hex) distinguishing restarts that share a PID.</summary>
    public string? InstanceNonce { get; init; }

    /// <summary>Hosting mode of the running agent (<c>foreground</c>, <c>service</c>, or <c>detached</c>).</summary>
    public string? HostingMode { get; init; }

    /// <summary>Agent identifier registered with the relay.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Agent Ed25519 device identifier.</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Agent 16-character lowercase hex Ed25519 fingerprint.</summary>
    public string? AgentFingerprint { get; init; }

    /// <summary>Normalized relay base URL.</summary>
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Agent default working directory.</summary>
    public string? WorkDir { get; init; }

    /// <summary>Lifecycle state: <c>starting</c>, <c>connecting</c>, <c>connected</c>, <c>reconnecting</c>, or <c>stopped</c>.</summary>
    public string State { get; init; } = "stopped";

    /// <summary>Monotonic tunnel connection generation assigned by the relay.</summary>
    public long Generation { get; init; }

    /// <summary>ISO-8601 UTC timestamp when the agent process started.</summary>
    public string StartedAt { get; init; } = string.Empty;

    /// <summary>ISO-8601 UTC timestamp when the current tunnel connected, if connected.</summary>
    public string? ConnectedAt { get; init; }

    /// <summary>ISO-8601 UTC timestamp when this runtime state snapshot was last updated.</summary>
    public string UpdatedAt { get; init; } = string.Empty;

    /// <summary>Currently active execution and file transfer sessions.</summary>
    public IReadOnlyList<ActiveSessionSnapshot> ActiveSessions { get; init; } = [];
}

/// <summary>
/// Queued local operator control command persisted in <c>&lt;DataDir&gt;/mirror/control-commands.json</c>
/// and drained by a running <c>mirror agent</c> / <c>mirror up</c> instance.
/// </summary>
public sealed record AgentControlCommand
{
    /// <summary>Unique command identifier (<c>cmd_&lt;16hex&gt;</c>).</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Action name: <c>disconnect_session</c>, <c>disconnect_device</c>, or <c>stop_agent</c>.</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Target stream identifier for <c>disconnect_session</c>.</summary>
    public uint? StreamId { get; init; }

    /// <summary>Target client device ID or grant ID for <c>disconnect_device</c>.</summary>
    public string? DeviceOrGrantId { get; init; }

    /// <summary>Whether <c>disconnect_device</c> also revoked persistent device trust.</summary>
    public bool Revoke { get; init; }

    /// <summary>ISO-8601 UTC timestamp when the control command was enqueued.</summary>
    public string IssuedAt { get; init; } = string.Empty;
}

/// <summary>
/// Structured NDJSON lifecycle event emitted to <c>stderr</c> when <c>--events-json</c> is enabled.
/// </summary>
public sealed record MirrorLifecycleEvent
{
    /// <summary>Schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>ISO-8601 UTC timestamp when the event occurred.</summary>
    public string Timestamp { get; init; } = DateTimeOffset.UtcNow.ToString("O");

    /// <summary>Machine-readable event name (for example, <c>tunnel_connected</c>, <c>session_started</c>).</summary>
    public string Event { get; init; } = string.Empty;

    /// <summary>Agent identifier emitting this event.</summary>
    public string? AgentId { get; init; }

    /// <summary>Tunnel generation, when applicable.</summary>
    public long? Generation { get; init; }

    /// <summary>Stream identifier, when applicable.</summary>
    public uint? StreamId { get; init; }

    /// <summary>Session kind (<c>exec</c>, <c>file_upload</c>, <c>file_download</c>), when applicable.</summary>
    public string? Kind { get; init; }

    /// <summary>Client device identifier, when applicable.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Grant identifier, when applicable.</summary>
    public string? GrantId { get; init; }

    /// <summary>Relay URL, when applicable.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Short reason or error code, when applicable.</summary>
    public string? Reason { get; init; }

    /// <summary>Optional non-secret summary details.</summary>
    public string? Summary { get; init; }
}

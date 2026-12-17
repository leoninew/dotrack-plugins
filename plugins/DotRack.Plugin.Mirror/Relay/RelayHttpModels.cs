namespace DotRack.Plugin.Mirror.Relay;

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
/// Structured error JSON returned by <c>mirror-relay</c> HTTP endpoints.
/// </summary>
public sealed record RelayHttpErrorResponse
{
    /// <summary>Canonical protocol error code.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Human-readable error description.</summary>
    public string Message { get; init; } = string.Empty;
}

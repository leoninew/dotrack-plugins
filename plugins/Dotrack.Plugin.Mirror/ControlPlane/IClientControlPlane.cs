using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Paired host entry enriched with default selection marker and optional live probe telemetry.
/// </summary>
public sealed record HostInventoryItem
{
    /// <summary>Paired target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Optional human-friendly local alias.</summary>
    public string? Alias { get; init; }

    /// <summary>Relay base URL associated with this host.</summary>
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Grant identifier issued by this host.</summary>
    public string GrantId { get; init; } = string.Empty;

    /// <summary>Pinned agent Ed25519 device identifier, if available.</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Pinned agent 16-char lowercase hex Ed25519 fingerprint, if available.</summary>
    public string? AgentFingerprint { get; init; }

    /// <summary>Optional local tags attached to this host.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>ISO-8601 UTC timestamp when this host was paired.</summary>
    public string PairedAt { get; init; } = string.Empty;

    /// <summary>ISO-8601 UTC timestamp when this host was last targeted, if available.</summary>
    public string? LastUsedAt { get; init; }

    /// <summary>Whether this host is currently the active profile's default target.</summary>
    public bool IsDefault { get; init; }

    /// <summary>Optional online status populated when <c>--probe</c> is requested.</summary>
    public bool? Online { get; init; }

    /// <summary>Optional end-to-end RTT in milliseconds populated when <c>--probe</c> is requested.</summary>
    public long? EndToEndRttMs { get; init; }

    /// <summary>Optional relay RTT in milliseconds populated when <c>--probe</c> is requested.</summary>
    public long? RelayRttMs { get; init; }

    /// <summary>Optional probe error code when <see cref="Online"/> is <see langword="false"/>.</summary>
    public string? ProbeErrorCode { get; init; }
}

/// <summary>
/// Result of disconnecting/removing a paired host from the local client inventory.
/// </summary>
public sealed record HostDisconnectResult
{
    /// <summary>Schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether a matching host was found and removed.</summary>
    public bool Removed { get; init; }

    /// <summary>Removed host record, if found.</summary>
    public PairedTargetRecord? Host { get; init; }

    /// <summary>Whether a cached <c>device-grant-token:&lt;agentId&gt;</c> was deleted from <see cref="ISecretStore"/>.</summary>
    public bool GrantTokenCleared { get; init; }

    /// <summary>Whether the active profile's <c>defaultTarget</c> was cleared because it pointed to this host.</summary>
    public bool DefaultTargetCleared { get; init; }

    /// <summary>Whether the remote agent confirmed grant revocation online (or was already revoked).</summary>
    public bool RemoteRevoked { get; init; }

    /// <summary>Optional machine-readable reason when remote revocation did not complete online (or <c>already_revoked</c>).</summary>
    public string? RemoteRevokeReason { get; init; }

    /// <summary>Optional human-readable one-line note when only local cleanup occurred.</summary>
    public string? RemoteRevokeMessage { get; init; }
}

/// <summary>
/// UI-agnostic control plane contract for managing paired remote hosts on a mirror client.
/// Shared by CLI commands (<c>hosts</c>, <c>use</c>, <c>status</c>, <c>disconnect</c>) and future UI clients.
/// </summary>
public interface IClientControlPlane
{
    /// <summary>Lists paired hosts filtered by optional tag and annotated with <c>IsDefault</c>.</summary>
    IReadOnlyList<HostInventoryItem> ListHosts(
        string dataDirectory,
        string? defaultTargetAgentId,
        string? tagFilter = null);

    /// <summary>Concurrently probes paired hosts using end-to-end <c>PING</c> over each host's configured relay.</summary>
    Task<IReadOnlyList<HostInventoryItem>> ProbeHostsAsync(
        IReadOnlyList<HostInventoryItem> hosts,
        int timeoutSeconds,
        CancellationToken cancellationToken = default);

    /// <summary>Switches the active profile's default target (and relay URL) to the host matched by <paramref name="selector"/>.</summary>
    PairedTargetRecord SwitchDefaultHost(
        string dataDirectory,
        string? profileName,
        string selector);

    /// <summary>Renames the local alias of the paired host matched by <paramref name="selector"/>.</summary>
    PairedTargetRecord RenameHost(
        string dataDirectory,
        string selector,
        string newAlias);

    /// <summary>
    /// Removes the paired host matched by <paramref name="selector"/> from <c>paired-targets.json</c>,
    /// deletes its cached grant token from <paramref name="secrets"/>, and clears the active profile default if matched.
    /// </summary>
    HostDisconnectResult DisconnectHost(
        string dataDirectory,
        string? profileName,
        string selector,
        ISecretStore secrets);

    /// <summary>
    /// Attempts to notify the remote agent online via <c>POST /v1/auth/revoke</c> to revoke the persistent grant,
    /// then always cleans up local paired state and cached grant tokens. When the remote host is offline,
    /// unreachable, or running an older relay (<c>404</c>), succeeds cleanly with <c>RemoteRevoked = false</c>.
    /// </summary>
    Task<HostDisconnectResult> DisconnectHostWithRemoteRevokeAsync(
        string dataDirectory,
        string? profileName,
        string selector,
        ISecretStore secrets,
        int timeoutSeconds = 10,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DisconnectHost(dataDirectory, profileName, selector, secrets));
}

using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Security;

/// <summary>
/// Canonical environment variable names and <c>ISecretStore</c> keys for <c>DotRack.Plugin.Mirror</c>.
/// </summary>
public static class MirrorSecretKeys
{
    /// <summary>Environment variable overriding the agent authentication secret.</summary>
    public const string EnvAgentSecret = "DOTRACK_MIRROR_AGENT_SECRET";

    /// <summary>Environment variable overriding the caller execution token.</summary>
    public const string EnvCallerToken = "DOTRACK_MIRROR_CALLER_TOKEN";

    /// <summary>Environment variable overriding the relay HTTP API bearer token.</summary>
    public const string EnvRelayApiToken = "DOTRACK_MIRROR_RELAY_API_TOKEN";

    /// <summary>Default <c>ISecretStore</c> key for the agent secret.</summary>
    public const string DefaultAgentSecretKey = "agent-secret";

    /// <summary>Default <c>ISecretStore</c> key for the caller token.</summary>
    public const string DefaultCallerTokenKey = "caller-token";

    /// <summary>Default <c>ISecretStore</c> key for the relay HTTP API token.</summary>
    public const string DefaultRelayApiTokenKey = "relay-api-token";

    /// <summary><c>ISecretStore</c> key storing the local device's Ed25519 32-byte raw seed (base64url).</summary>
    public const string DevicePrivateKey = "device-private-key";

    /// <summary>Prefix for per-agent cached short-lived device grant tokens in <c>ISecretStore</c>.</summary>
    public const string DeviceGrantTokenPrefix = "device-grant-token:";

    /// <summary>
    /// Builds the <c>ISecretStore</c> key for a cached short-lived device grant token targeting <paramref name="agentId"/>.
    /// </summary>
    public static string BuildDeviceGrantTokenKey(string agentId)
    {
        var validated = AgentIdValidator.ValidateOrThrow(agentId);
        return DeviceGrantTokenPrefix + validated;
    }

    /// <summary>
    /// Parses a CLI kind token (<c>agent-secret</c>, <c>caller-token</c>, or <c>relay-api-token</c>).
    /// </summary>
    public static MirrorSecretKind ParseKind(string rawKind, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(rawKind))
        {
            throw new CommandUsageException(
                "Credential kind is required. Expected one of: agent-secret, caller-token, relay-api-token.",
                commandName,
                "kind");
        }

        return rawKind.Trim().ToLowerInvariant() switch
        {
            DefaultAgentSecretKey => MirrorSecretKind.AgentSecret,
            DefaultCallerTokenKey => MirrorSecretKind.CallerToken,
            DefaultRelayApiTokenKey => MirrorSecretKind.RelayApiToken,
            _ => throw new CommandUsageException(
                $"Unsupported credential kind '{rawKind}'. Expected one of: agent-secret, caller-token, relay-api-token.",
                commandName,
                "kind"),
        };
    }

    /// <summary>
    /// Returns the canonical CLI/store base name for <paramref name="kind"/>.
    /// </summary>
    public static string GetCanonicalName(MirrorSecretKind kind) => kind switch
    {
        MirrorSecretKind.AgentSecret => DefaultAgentSecretKey,
        MirrorSecretKind.CallerToken => DefaultCallerTokenKey,
        MirrorSecretKind.RelayApiToken => DefaultRelayApiTokenKey,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported secret kind."),
    };

    /// <summary>
    /// Returns the environment variable name associated with <paramref name="kind"/>.
    /// </summary>
    public static string GetEnvironmentVariableName(MirrorSecretKind kind) => kind switch
    {
        MirrorSecretKind.AgentSecret => EnvAgentSecret,
        MirrorSecretKind.CallerToken => EnvCallerToken,
        MirrorSecretKind.RelayApiToken => EnvRelayApiToken,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported secret kind."),
    };

    /// <summary>
    /// Builds the <c>ISecretStore</c> key for <paramref name="kind"/> and optional <paramref name="agentId"/>.
    /// </summary>
    public static string BuildStoreKey(MirrorSecretKind kind, string? agentId = null, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return GetCanonicalName(kind);
        }

        if (kind == MirrorSecretKind.RelayApiToken)
        {
            throw new CommandUsageException(
                "The 'relay-api-token' credential is global and does not support --agent-id.",
                commandName,
                "--agent-id");
        }

        var validatedAgentId = AgentIdValidator.ValidateOrThrow(agentId, commandName, "--agent-id");
        return $"{GetCanonicalName(kind)}:{validatedAgentId}";
    }
}

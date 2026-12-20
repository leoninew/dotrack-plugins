using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Canonical environment variable names and <c>ISecretStore</c> keys for <c>Dotrack.Plugin.Mirror</c>.
/// </summary>
public static class MirrorSecretKeys
{
    /// <summary>Environment variable overriding the relay HTTP API bearer token.</summary>
    public const string EnvRelayApiToken = "DOTRACK_MIRROR_RELAY_API_TOKEN";

    /// <summary>Optional environment variable providing a self-contained <c>dmj1_...</c> join token for non-interactive <c>mirror join</c>.</summary>
    public const string EnvJoinToken = "DOTRACK_MIRROR_JOIN_TOKEN";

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
    /// Parses a CLI credential kind token (<c>relay-api-token</c>).
    /// </summary>
    public static MirrorSecretKind ParseKind(string rawKind, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(rawKind))
        {
            throw new CommandUsageException(
                "Credential kind is required. Expected: relay-api-token.",
                commandName,
                "kind");
        }

        return rawKind.Trim().ToLowerInvariant() switch
        {
            DefaultRelayApiTokenKey => MirrorSecretKind.RelayApiToken,
            _ => throw new CommandUsageException(
                $"Unsupported credential kind '{rawKind}'. Expected: relay-api-token.",
                commandName,
                "kind"),
        };
    }

    /// <summary>
    /// Returns the canonical CLI/store base name for <paramref name="kind"/>.
    /// </summary>
    public static string GetCanonicalName(MirrorSecretKind kind) => kind switch
    {
        MirrorSecretKind.RelayApiToken => DefaultRelayApiTokenKey,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported secret kind."),
    };

    /// <summary>
    /// Returns the environment variable name associated with <paramref name="kind"/>.
    /// </summary>
    public static string GetEnvironmentVariableName(MirrorSecretKind kind) => kind switch
    {
        MirrorSecretKind.RelayApiToken => EnvRelayApiToken,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported secret kind."),
    };

    /// <summary>
    /// Builds the <c>ISecretStore</c> key for <paramref name="kind"/>.
    /// </summary>
    public static string BuildStoreKey(MirrorSecretKind kind) => GetCanonicalName(kind);
}

namespace DotRack.Plugin.Mirror.Security;

/// <summary>
/// Supported credential kinds managed under the <c>dotrack.mirror</c> secret scope.
/// </summary>
public enum MirrorSecretKind
{
    /// <summary>Agent tunnel authentication secret (<c>agent-secret</c>).</summary>
    AgentSecret,

    /// <summary>Caller execution token verified locally by the target agent (<c>caller-token</c>).</summary>
    CallerToken,

    /// <summary>Relay HTTP management API bearer token (<c>relay-api-token</c>).</summary>
    RelayApiToken,
}

/// <summary>
/// Indicates where a resolved secret value originated without revealing the secret itself.
/// </summary>
public enum SecretSource
{
    /// <summary>No secret value was configured.</summary>
    None,

    /// <summary>Provided explicitly via a CLI option.</summary>
    CommandLine,

    /// <summary>Resolved from an environment variable.</summary>
    Environment,

    /// <summary>Resolved from a node-scoped key in <c>ISecretStore</c>.</summary>
    SecretStoreAgent,

    /// <summary>Resolved from a default key in <c>ISecretStore</c>.</summary>
    SecretStoreDefault,
}

/// <summary>
/// Represents the result of resolving a secret, including its provenance for non-sensitive diagnostics.
/// </summary>
public sealed record ResolvedSecret(
    string? Value,
    SecretSource Source,
    string? SourceIdentifier)
{
    /// <summary>
    /// Gets a value indicating whether a non-empty secret value was found.
    /// </summary>
    public bool HasValue => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// Sentinel value representing an unresolved secret.
    /// </summary>
    public static ResolvedSecret Empty { get; } = new(null, SecretSource.None, null);
}

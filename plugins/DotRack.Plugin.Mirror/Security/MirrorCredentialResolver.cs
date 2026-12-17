using DotRack.Abstractions.Security;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Security;

/// <summary>
/// Resolves <c>DotRack.Plugin.Mirror</c> credentials following the strict priority order:
/// explicit CLI value (when allowed) -&gt; environment variable -&gt; node-scoped <see cref="ISecretStore"/> key -&gt; default <see cref="ISecretStore"/> key.
/// </summary>
public sealed class MirrorCredentialResolver
{
    private readonly IEnvironmentVariableProvider _environment;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorCredentialResolver"/> class.
    /// </summary>
    public MirrorCredentialResolver(IEnvironmentVariableProvider environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
    }

    /// <summary>
    /// Resolves a credential of the specified <paramref name="kind"/> using <paramref name="secretStore"/>
    /// under scope <see cref="MirrorProtocolConstants.SecretStoreScope"/>.
    /// </summary>
    public ResolvedSecret Resolve(
        ISecretStore secretStore,
        MirrorSecretKind kind,
        string? agentId = null,
        string? explicitOverride = null)
    {
        ArgumentNullException.ThrowIfNull(secretStore);

        if (!string.IsNullOrEmpty(explicitOverride))
        {
            return new ResolvedSecret(explicitOverride, SecretSource.CommandLine, "cli");
        }

        var envName = MirrorSecretKeys.GetEnvironmentVariableName(kind);
        var envValue = _environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrEmpty(envValue))
        {
            return new ResolvedSecret(envValue, SecretSource.Environment, envName);
        }

        var baseKey = MirrorSecretKeys.GetCanonicalName(kind);
        if (kind != MirrorSecretKind.RelayApiToken && !string.IsNullOrWhiteSpace(agentId))
        {
            var nodeKey = $"{baseKey}:{agentId.Trim()}";
            var nodeValue = secretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, nodeKey);
            if (!string.IsNullOrEmpty(nodeValue))
            {
                return new ResolvedSecret(nodeValue, SecretSource.SecretStoreAgent, nodeKey);
            }
        }

        var defaultValue = secretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, baseKey);
        if (!string.IsNullOrEmpty(defaultValue))
        {
            return new ResolvedSecret(defaultValue, SecretSource.SecretStoreDefault, baseKey);
        }

        return ResolvedSecret.Empty;
    }

    /// <summary>
    /// Resolves the bearer token used to call <c>GET /v1/agents</c>:
    /// explicit override -&gt; <see cref="MirrorSecretKind.RelayApiToken"/> -&gt; <see cref="MirrorSecretKind.AgentSecret"/>
    /// (including falling back to the first stored <c>agent-secret:&lt;id&gt;</c> if no default exists).
    /// </summary>
    public ResolvedSecret ResolveRelayHttpBearerToken(
        ISecretStore secretStore,
        string? agentId = null,
        string? explicitApiToken = null)
    {
        ArgumentNullException.ThrowIfNull(secretStore);

        var apiToken = Resolve(secretStore, MirrorSecretKind.RelayApiToken, explicitOverride: explicitApiToken);
        if (apiToken.HasValue)
        {
            return apiToken;
        }

        var agentSecret = Resolve(secretStore, MirrorSecretKind.AgentSecret, agentId: agentId);
        if (agentSecret.HasValue)
        {
            return agentSecret;
        }

        // Fall back to any stored node-scoped agent-secret:<id> so operators who only configured
        // per-agent secrets can still list targets without re-specifying --agent-id.
        var keys = secretStore.ListKeys(MirrorProtocolConstants.SecretStoreScope);
        foreach (var key in keys)
        {
            if (key.StartsWith($"{MirrorSecretKeys.DefaultAgentSecretKey}:", StringComparison.Ordinal))
            {
                var value = secretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, key);
                if (!string.IsNullOrEmpty(value))
                {
                    return new ResolvedSecret(value, SecretSource.SecretStoreAgent, key);
                }
            }
        }

        return ResolvedSecret.Empty;
    }
}

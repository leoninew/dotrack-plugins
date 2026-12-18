using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Resolves <c>Dotrack.Plugin.Mirror</c> credentials following the strict priority order:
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
    /// Resolves the optional global bearer token used to call relay management endpoints:
    /// explicit override -&gt; <see cref="MirrorSecretKind.RelayApiToken"/>.
    /// When empty, callers fall back to Stage 4 Ed25519 device request signing.
    /// </summary>
    public ResolvedSecret ResolveRelayHttpBearerToken(
        ISecretStore secretStore,
        string? explicitApiToken = null)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        return Resolve(secretStore, MirrorSecretKind.RelayApiToken, explicitOverride: explicitApiToken);
    }
}

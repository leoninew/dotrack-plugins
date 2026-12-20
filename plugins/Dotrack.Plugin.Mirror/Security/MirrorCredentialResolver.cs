using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Security;

/// <summary>
/// Resolves optional relay HTTP management credentials following the priority order:
/// explicit CLI value -&gt; environment variable (<c>DOTRACK_MIRROR_RELAY_API_TOKEN</c>) -&gt; <see cref="ISecretStore"/> key (<c>relay-api-token</c>).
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
    /// When empty, callers fall back to Ed25519 device request signing.
    /// </summary>
    public ResolvedSecret ResolveRelayHttpBearerToken(
        ISecretStore secretStore,
        string? explicitApiToken = null)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        return Resolve(secretStore, MirrorSecretKind.RelayApiToken, explicitOverride: explicitApiToken);
    }
}

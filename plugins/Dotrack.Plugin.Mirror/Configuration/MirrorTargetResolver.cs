using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Resolved target agent, relay endpoint, and optional paired host record for client commands.
/// </summary>
public sealed record ResolvedMirrorTarget(
    string AgentId,
    Uri RelayBaseUri,
    PairedTargetRecord? PairedTarget);

/// <summary>
/// Resolves target host selectors (<c>alias</c> or <c>agentId</c>) and per-host relay URLs
/// with full precedence:
/// CLI flags &gt; env vars (<c>DOTRACK_MIRROR__*</c>) &gt; target host record (<c>paired-targets.json</c>)
/// &gt; plugin profile (<see cref="MirrorProfileSettingsStore"/>) &gt; Host <c>IConfiguration</c> &gt; built-in defaults.
/// </summary>
public static class MirrorTargetResolver
{
    /// <summary>
    /// Resolves a target selector (explicit CLI <c>--target</c> or <see cref="MirrorSettings.DefaultTarget"/>)
    /// and relay base URI, touching <c>lastUsedAt</c> when a paired target is matched.
    /// </summary>
    public static ResolvedMirrorTarget Resolve(
        ICommandContext context,
        MirrorSettings settings,
        TrustedDeviceStore trustStore,
        string? cliTargetSelector,
        string? cliRelayOverride,
        string commandName,
        bool touchLastUsed = true)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(trustStore);

        var rawSelector = !string.IsNullOrWhiteSpace(cliTargetSelector)
            ? cliTargetSelector.Trim()
            : settings.DefaultTarget;

        var dataDir = context.Paths?.DataDirectory;
        PairedTargetRecord? paired = null;
        string targetAgentId;

        if (!string.IsNullOrWhiteSpace(rawSelector))
        {
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                paired = trustStore.ResolvePairedTarget(dataDir, rawSelector);
            }

            targetAgentId = paired is not null
                ? paired.AgentId
                : AgentIdValidator.ValidateOrThrow(rawSelector, commandName, "--target");
        }
        else
        {
            targetAgentId = AgentIdValidator.ValidateOrThrow(rawSelector, commandName, "--target");
        }

        var relayBaseUri = ResolveRelayBaseUri(context, settings, paired, cliRelayOverride, commandName);

        if (touchLastUsed && paired is not null && !string.IsNullOrWhiteSpace(dataDir))
        {
            try
            {
                trustStore.TouchHostLastUsed(dataDir, paired.AgentId);
            }
            catch
            {
                // Best-effort bookkeeping; never fail command execution due to lastUsedAt write contention.
            }
        }

        return new ResolvedMirrorTarget(targetAgentId, relayBaseUri, paired);
    }

    /// <summary>
    /// Resolves the effective relay base URI for an optionally matched <see cref="PairedTargetRecord"/>:
    /// CLI <c>--relay</c> &gt; env <c>DOTRACK_MIRROR__RELAYURL</c> &gt; paired host <c>RelayUrl</c> &gt; profile/config <c>RelayUrl</c>.
    /// </summary>
    public static Uri ResolveRelayBaseUri(
        ICommandContext context,
        MirrorSettings settings,
        PairedTargetRecord? pairedTarget,
        string? cliRelayOverride,
        string commandName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);

        if (!string.IsNullOrWhiteSpace(cliRelayOverride))
        {
            return MirrorRelayEndpoint.ParseBaseUri(cliRelayOverride.Trim(), commandName);
        }

        var envRelay = MirrorSettings.TryGetEnvironmentOverride(context, MirrorConfigurationKeys.RelayUrl);
        if (!string.IsNullOrWhiteSpace(envRelay))
        {
            return MirrorRelayEndpoint.ParseBaseUri(envRelay, commandName);
        }

        if (!string.IsNullOrWhiteSpace(pairedTarget?.RelayUrl))
        {
            return MirrorRelayEndpoint.ParseBaseUri(pairedTarget.RelayUrl.Trim(), commandName);
        }

        return MirrorRelayEndpoint.ResolveBaseUri(null, settings, commandName);
    }
}

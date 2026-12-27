using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Displays unified local mirror agent runtime status, active sessions, and client host inventory
/// (<c>dotrack mirror status</c>).
/// </summary>
[Command("status", Description = "Show local mirror agent runtime state, active sessions, and paired host summary.")]
public sealed class MirrorStatusCommand : CommandBase<MirrorRootCommand>
{
    private readonly IAgentControlPlane _agentControlPlane;
    private readonly IClientControlPlane _clientControlPlane;
    private readonly DeviceIdentityStore _identityStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorWorkspaceResolver? _workspaceResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorStatusCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorStatusCommand(
        IAgentControlPlane agentControlPlane,
        IClientControlPlane clientControlPlane,
        DeviceIdentityStore identityStore,
        MirrorProfileSettingsStore profileStore,
        MirrorWorkspaceResolver? workspaceResolver = null)
    {
        _agentControlPlane = agentControlPlane ?? throw new ArgumentNullException(nameof(agentControlPlane));
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _workspaceResolver = workspaceResolver;
    }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);
        var settings = MirrorSettings.FromContext(context, _profileStore);
        var localDevice = _identityStore.TryGet(context.Paths.DataDirectory);
        var agentStatus = _agentControlPlane.GetStatus(context.Paths.DataDirectory);
        var hosts = _clientControlPlane.ListHosts(context.Paths.DataDirectory, settings.DefaultTarget);

        var workspaceResolver = MirrorWorkspaceCommandHelpers.ResolveEffectiveResolver(_workspaceResolver, context);
        var resolvedWorkspace = workspaceResolver.Resolve(context, cliWorkDir: null, _profileStore, commandName: "mirror status");
        var runtimeWorkDir = agentStatus.IsAlive && !string.IsNullOrWhiteSpace(agentStatus.RuntimeState?.WorkDir)
            ? TryNormalizePath(agentStatus.RuntimeState.WorkDir.Trim())
            : null;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var workspacePath = runtimeWorkDir ?? resolvedWorkspace.Path;
        var differsFromConfigured = runtimeWorkDir is not null &&
            !string.Equals(runtimeWorkDir, resolvedWorkspace.Path, pathComparison);
        var workspaceSource = differsFromConfigured ? "runtime" : resolvedWorkspace.Source;
        var workspaceIsDefault = !differsFromConfigured && resolvedWorkspace.IsDefault;
        var workspaceExists = Directory.Exists(workspacePath);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Profile = profileName,
                LocalDevice = localDevice is null
                    ? null
                    : new
                    {
                        localDevice.DeviceId,
                        localDevice.Label,
                        localDevice.KeyAlgorithm,
                        localDevice.Fingerprint,
                    },
                Agent = new
                {
                    agentStatus.IsAlive,
                    State = agentStatus.IsAlive
                        ? agentStatus.RuntimeState?.State ?? "connected"
                        : agentStatus.RuntimeState?.State ?? "stopped",
                    Pid = agentStatus.RuntimeState?.Pid,
                    HostingMode = agentStatus.RuntimeState?.HostingMode,
                    AgentId = agentStatus.RuntimeState?.AgentId ?? settings.AgentId,
                    RelayUrl = agentStatus.RuntimeState?.RelayUrl ?? settings.RelayUrl,
                    Generation = agentStatus.RuntimeState?.Generation ?? 0,
                    StartedAt = agentStatus.RuntimeState?.StartedAt,
                    ConnectedAt = agentStatus.RuntimeState?.ConnectedAt,
                    UpdatedAt = agentStatus.RuntimeState?.UpdatedAt,
                    agentStatus.TrustedDeviceCount,
                    agentStatus.ActiveJoinCodeCount,
                    agentStatus.ActiveSessions,
                },
                Client = new
                {
                    DefaultTarget = settings.DefaultTarget,
                    RelayUrl = settings.RelayUrl,
                    settings.DefaultE2ee,
                    HostCount = hosts.Count,
                    Hosts = hosts,
                },
                Workspace = new
                {
                    Path = workspacePath,
                    Source = workspaceSource,
                    Exists = workspaceExists,
                    IsDefault = workspaceIsDefault,
                    RestrictToWorkspace = settings.RestrictToWorkspace,
                },
            });
            return Task.FromResult(ExitCodes.Success);
        }

        context.Output.WriteResultLine($"Mirror status (profile '{profileName}'):");
        if (localDevice is not null)
        {
            context.Output.WriteResultLine($"  Local Device : {localDevice.DeviceId} (fp={localDevice.Fingerprint})");
        }
        else
        {
            context.Output.WriteResultLine("  Local Device : not initialized");
        }

        var hostingModePart = !string.IsNullOrWhiteSpace(agentStatus.RuntimeState?.HostingMode)
            ? $", mode={agentStatus.RuntimeState.HostingMode}"
            : string.Empty;
        var agentStateLabel = agentStatus.IsAlive
            ? $"{agentStatus.RuntimeState!.State} (pid={agentStatus.RuntimeState.Pid}{hostingModePart}, gen={agentStatus.RuntimeState.Generation}, agentId={agentStatus.RuntimeState.AgentId})"
            : "stopped";
        context.Output.WriteResultLine($"  Agent        : {agentStateLabel}");
        if (agentStatus.IsAlive && !string.IsNullOrWhiteSpace(agentStatus.RuntimeState?.RelayUrl))
        {
            context.Output.WriteResultLine($"  Agent Relay  : {agentStatus.RuntimeState.RelayUrl}");
        }

        context.Output.WriteResultLine(
            $"  Agent Trust  : trusted={agentStatus.TrustedDeviceCount} joinCodes={agentStatus.ActiveJoinCodeCount} activeSessions={agentStatus.ActiveSessions.Count}");
        foreach (var session in agentStatus.ActiveSessions)
        {
            context.Output.WriteResultLine(
                $"    stream={session.StreamId} kind={session.Kind} device={session.ClientDeviceId ?? "-"} e2ee={session.E2ee.ToString().ToLowerInvariant()} summary={session.Summary ?? "-"}");
        }

        context.Output.WriteResultLine(
            $"  Client Hosts : {hosts.Count} paired (default={settings.DefaultTarget ?? "none"}, defaultE2ee={settings.DefaultE2ee.ToString().ToLowerInvariant()})");
        context.Output.WriteResultLine(
            $"  Workspace    : {workspacePath} (source={workspaceSource}, exists={workspaceExists.ToString().ToLowerInvariant()}, isDefault={workspaceIsDefault.ToString().ToLowerInvariant()}, restrictToWorkspace={settings.RestrictToWorkspace.ToString().ToLowerInvariant()})");

        return Task.FromResult(ExitCodes.Success);
    }

    private static string TryNormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}

/// <summary>
/// Bidirectional operator disconnect command (<c>dotrack mirror disconnect</c>) supporting:
/// agent-side <c>--stream &lt;id&gt;</c>, <c>--device &lt;id&gt; [--revoke]</c>, <c>--agent</c>,
/// and client-side <c>--host &lt;selector&gt;</c>.
/// </summary>
[Command("disconnect", Description = "Disconnect an active stream/device, stop the local agent, or remove a paired client host.")]
public sealed class MirrorDisconnectCommand : CommandBase<MirrorRootCommand>
{
    private readonly IAgentControlPlane _agentControlPlane;
    private readonly IClientControlPlane _clientControlPlane;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorDisconnectCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorDisconnectCommand(
        IAgentControlPlane agentControlPlane,
        IClientControlPlane clientControlPlane)
    {
        _agentControlPlane = agentControlPlane ?? throw new ArgumentNullException(nameof(agentControlPlane));
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
    }

    [Option("--stream", Description = "Abort a single active stream on the local agent by streamId.")]
    public uint? StreamId { get; set; }

    [Option("--device", Description = "Abort all active streams for a client device ID on the local agent.")]
    public string? Device { get; set; }

    [Option("--revoke", Description = "When combined with --device, also revoke persistent trust in trusted-devices.json.")]
    public bool Revoke { get; set; }

    [Option("--agent", Description = "Gracefully stop the running local mirror agent process.")]
    public bool StopAgent { get; set; }

    [Option("--host", Description = "Client-side: unbind a paired host (alias or agentId), notify remote revocation when online, and clear local token.")]
    public string? Host { get; set; }

    [Option("--timeout", Description = "Timeout in seconds for notifying the remote host to revoke access when using --host (default: 10).")]
    public int TimeoutSeconds { get; set; } = 10;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var selectedModes = 0;
        if (StreamId.HasValue)
        {
            selectedModes++;
        }

        if (!string.IsNullOrWhiteSpace(Device))
        {
            selectedModes++;
        }

        if (StopAgent)
        {
            selectedModes++;
        }

        if (!string.IsNullOrWhiteSpace(Host))
        {
            selectedModes++;
        }

        if (selectedModes == 0)
        {
            throw new CommandUsageException(
                "Specify one target to disconnect: --stream <id>, --device <deviceId> [--revoke], --agent, or --host <alias|agentId>.",
                "mirror disconnect");
        }

        if (selectedModes > 1)
        {
            throw new CommandUsageException(
                "--stream, --device, --agent, and --host are mutually exclusive.",
                "mirror disconnect");
        }

        if (Revoke && string.IsNullOrWhiteSpace(Device))
        {
            throw new CommandUsageException(
                "--revoke can only be used together with --device <deviceId>.",
                "mirror disconnect",
                "--revoke");
        }

        if (StreamId.HasValue)
        {
            if (StreamId.Value == 0)
            {
                throw new CommandUsageException("--stream must be a positive integer (>= 1).", "mirror disconnect", "--stream");
            }

            var res = _agentControlPlane.DisconnectSession(context.Paths.DataDirectory, StreamId.Value);
            EmitAgentActionResult(context, res);
            return ExitCodes.Success;
        }

        if (!string.IsNullOrWhiteSpace(Device))
        {
            try
            {
                var res = _agentControlPlane.DisconnectDevice(context.Paths.DataDirectory, Device.Trim(), Revoke);
                EmitAgentActionResult(context, res);
                return ExitCodes.Success;
            }
            catch (TrustStoreException ex)
            {
                context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
                if (context.Format == OutputFormat.Json)
                {
                    context.Output.WriteJson(new
                    {
                        SchemaVersion = ControlPlaneSchema.CurrentVersion,
                        Ok = false,
                        ErrorCode = ex.ErrorCode,
                        Message = ex.Message,
                    });
                }

                return ExitCodes.RuntimeError;
            }
        }

        if (StopAgent)
        {
            var res = _agentControlPlane.StopAgent(context.Paths.DataDirectory);
            EmitAgentActionResult(context, res);
            return ExitCodes.Success;
        }

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror disconnect", "--timeout");
        }

        // Client-side --host <selector>
        HostDisconnectResult hostResult;
        try
        {
            hostResult = await _clientControlPlane
                .DisconnectHostWithRemoteRevokeAsync(
                    context.Paths.DataDirectory,
                    context.ActiveProfile,
                    Host!.Trim(),
                    context.Secrets,
                    TimeoutSeconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }

        if (!hostResult.Removed || hostResult.Host is null)
        {
            var msg = $"No paired host found matching '{Host!.Trim()}'.";
            context.Output.WriteError($"[mirror:{MirrorErrorCodes.DeviceNotTrusted}] {msg}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = false,
                    Action = "disconnect_host",
                    Removed = false,
                    ErrorCode = MirrorErrorCodes.DeviceNotTrusted,
                    Message = msg,
                });
            }

            return ExitCodes.RuntimeError;
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Action = "disconnect_host",
                Removed = true,
                hostResult.Host.AgentId,
                hostResult.Host.Alias,
                hostResult.Host.RelayUrl,
                hostResult.GrantTokenCleared,
                hostResult.DefaultTargetCleared,
                hostResult.RemoteRevoked,
                hostResult.RemoteRevokeReason,
                hostResult.RemoteRevokeMessage,
            });
        }
        else
        {
            var aliasPart = string.IsNullOrWhiteSpace(hostResult.Host.Alias) ? string.Empty : $" (alias '{hostResult.Host.Alias}')";
            var remoteSuffix = hostResult.RemoteRevoked
                ? ", revoked remote access, and cleared cached token."
                : " and cleared cached token.";
            context.Output.WriteResultLine($"Disconnected client host '{hostResult.Host.AgentId}'{aliasPart}{remoteSuffix}");
            if (!hostResult.RemoteRevoked && !string.IsNullOrWhiteSpace(hostResult.RemoteRevokeMessage))
            {
                context.Output.WriteResultLine(hostResult.RemoteRevokeMessage);
            }
        }

        return ExitCodes.Success;
    }

    private static void EmitAgentActionResult(ICommandContext context, AgentControlActionResult res)
    {
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                res.SchemaVersion,
                res.Ok,
                res.Action,
                res.AgentWasAlive,
                CommandId = res.Command?.Id,
                StreamId = res.Command?.StreamId,
                DeviceOrGrantId = res.Command?.DeviceOrGrantId,
                Revoked = res.RevokeResult is not null,
                res.Message,
            });
        }
        else
        {
            context.Output.WriteResultLine(res.Message);
        }
    }
}

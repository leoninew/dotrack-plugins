using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Lists and manages paired remote hosts on this client (<c>dotrack mirror hosts</c> / <c>dotrack mirror ls</c>).
/// </summary>
[Command("hosts", Aliases = ["ls"], Description = "List paired remote hosts with default marker, alias, relay, and optional live probe.")]
public sealed class MirrorHostsCommand : CommandBase<MirrorRootCommand>
{
    private readonly IClientControlPlane _clientControlPlane;
    private readonly MirrorProfileSettingsStore _profileStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorHostsCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorHostsCommand(
        IClientControlPlane clientControlPlane,
        MirrorProfileSettingsStore profileStore)
    {
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    }

    [Option("--tag", Description = "Filter paired hosts by local tag.")]
    public string? Tag { get; set; }

    [Option("--probe", Description = "Concurrently probe each paired host via end-to-end PING to report online status and RTT.")]
    public bool Probe { get; set; }

    [Option("--timeout", Description = "Per-host probe timeout in seconds when --probe is set (default: 5).")]
    public int TimeoutSeconds { get; set; } = 5;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror hosts", "--timeout");
        }

        var settings = MirrorSettings.FromContext(context, _profileStore);
        var hosts = _clientControlPlane.ListHosts(context.Paths.DataDirectory, settings.DefaultTarget, Tag);

        if (Probe && hosts.Count > 0)
        {
            try
            {
                hosts = await _clientControlPlane
                    .ProbeHostsAsync(hosts, TimeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ExitCodes.Cancelled;
            }
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Profile = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile),
                DefaultTarget = settings.DefaultTarget,
                Probed = Probe,
                Count = hosts.Count,
                Hosts = hosts,
            });
            return ExitCodes.Success;
        }

        if (hosts.Count == 0)
        {
            context.Output.WriteResultLine("No paired hosts found. Run 'dotrack mirror join <dmj1_...>' to add a host.");
            return ExitCodes.Success;
        }

        context.Output.WriteResultLine($"Paired hosts ({hosts.Count}):");
        foreach (var h in hosts)
        {
            var marker = h.IsDefault ? "*" : " ";
            var aliasDisplay = string.IsNullOrWhiteSpace(h.Alias) ? "-" : h.Alias;
            var fpDisplay = string.IsNullOrWhiteSpace(h.AgentFingerprint) ? "-" : h.AgentFingerprint;
            var tagPart = h.Tags.Count > 0 ? $"  tags=[{string.Join(",", h.Tags)}]" : string.Empty;
            var probePart = Probe
                ? (h.Online == true
                    ? $"  online (rtt={h.EndToEndRttMs}ms)"
                    : $"  offline ({h.ProbeErrorCode ?? MirrorErrorCodes.AgentOffline})")
                : string.Empty;
            context.Output.WriteResultLine(
                $" {marker} {aliasDisplay,-16}  {h.AgentId,-22}  {h.RelayUrl}  fp={fpDisplay}{tagPart}{probePart}");
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// Assigns or renames the local alias of a paired host (<c>dotrack mirror hosts rename &lt;selector&gt; &lt;newAlias&gt;</c>).
/// </summary>
[Command("rename", Description = "Assign or rename the local alias of a paired host.")]
public sealed class MirrorHostsRenameCommand : CommandBase<MirrorHostsCommand>
{
    private readonly IClientControlPlane _clientControlPlane;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorHostsRenameCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorHostsRenameCommand(IClientControlPlane clientControlPlane)
    {
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
    }

    [Argument(0, "selector", Description = "Existing host alias or agentId.", Required = true)]
    public string Selector { get; set; } = string.Empty;

    [Argument(1, "newAlias", Description = "New unique local alias matching ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$.", Required = true)]
    public string NewAlias { get; set; } = string.Empty;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(Selector))
        {
            throw new CommandUsageException("Host selector is required.", "mirror hosts rename", "selector");
        }

        var validatedAlias = TrustedDeviceStore.ValidateHostAliasOrThrow(NewAlias, "mirror hosts rename", "newAlias");

        try
        {
            var updated = _clientControlPlane.RenameHost(context.Paths.DataDirectory, Selector.Trim(), validatedAlias);
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = true,
                    updated.AgentId,
                    updated.Alias,
                    updated.RelayUrl,
                });
            }
            else
            {
                context.Output.WriteResultLine($"Renamed host '{updated.AgentId}' alias to '{updated.Alias}'.");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (TrustStoreException ex)
        {
            if (string.Equals(ex.ErrorCode, MirrorErrorCodes.InvalidRequest, StringComparison.Ordinal))
            {
                throw new CommandUsageException(ex.Message, "mirror hosts rename", "newAlias");
            }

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

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}

/// <summary>
/// Removes a paired host from the local inventory and clears its cached device grant token
/// (<c>dotrack mirror hosts remove &lt;selector&gt;</c> / <c>rm</c>).
/// </summary>
[Command("remove", Aliases = ["rm"], Description = "Remove a paired host, clear its cached grant token, and unset default if matched.")]
public sealed class MirrorHostsRemoveCommand : CommandBase<MirrorHostsCommand>
{
    private readonly IClientControlPlane _clientControlPlane;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorHostsRemoveCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorHostsRemoveCommand(IClientControlPlane clientControlPlane)
    {
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
    }

    [Argument(0, "selector", Description = "Paired host alias or agentId to remove.", Required = true)]
    public string Selector { get; set; } = string.Empty;

    [Option("--timeout", Description = "Timeout in seconds for notifying the remote host to revoke the grant (default: 10).")]
    public int TimeoutSeconds { get; set; } = 10;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(Selector))
        {
            throw new CommandUsageException("Host selector is required.", "mirror hosts remove", "selector");
        }

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror hosts remove", "--timeout");
        }

        HostDisconnectResult result;
        try
        {
            result = await _clientControlPlane
                .DisconnectHostWithRemoteRevokeAsync(
                    context.Paths.DataDirectory,
                    context.ActiveProfile,
                    Selector.Trim(),
                    context.Secrets,
                    TimeoutSeconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }

        if (!result.Removed || result.Host is null)
        {
            var msg = $"No paired host found matching '{Selector.Trim()}'.";
            context.Output.WriteError($"[mirror:{MirrorErrorCodes.DeviceNotTrusted}] {msg}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = false,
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
                Removed = true,
                result.Host.AgentId,
                result.Host.Alias,
                result.Host.RelayUrl,
                result.GrantTokenCleared,
                result.DefaultTargetCleared,
                result.RemoteRevoked,
                result.RemoteRevokeReason,
                result.RemoteRevokeMessage,
            });
        }
        else
        {
            var aliasPart = string.IsNullOrWhiteSpace(result.Host.Alias) ? string.Empty : $" (alias '{result.Host.Alias}')";
            var remoteSuffix = result.RemoteRevoked ? " and revoked remote grant." : ".";
            context.Output.WriteResultLine($"Removed paired host '{result.Host.AgentId}'{aliasPart}{remoteSuffix}");
            if (!result.RemoteRevoked && !string.IsNullOrWhiteSpace(result.RemoteRevokeMessage))
            {
                context.Output.WriteResultLine(result.RemoteRevokeMessage);
            }
        }

        return ExitCodes.Success;
    }
}

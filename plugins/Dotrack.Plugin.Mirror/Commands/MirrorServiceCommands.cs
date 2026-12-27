using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Manages non-admin user-level background agent services across Windows (<c>schtasks</c>),
/// Linux (<c>systemd --user</c>), and macOS (<c>launchd</c>) (<c>dotrack mirror service</c>).
/// </summary>
[Command("service", Description = "Install, start, stop, inspect, and view logs for the user-level background mirror agent service.")]
public sealed class MirrorServiceCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Installs and optionally starts the user-level background mirror agent service (<c>dotrack mirror service install</c>).
/// </summary>
[Command("install", Description = "Install (and start by default) a user-level background service for mirror agent.")]
public sealed class MirrorServiceInstallCommand : CommandBase<MirrorServiceCommand>
{
    private readonly AgentServiceManager _serviceManager;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorWorkspaceResolver? _workspaceResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorServiceInstallCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorServiceInstallCommand(
        AgentServiceManager serviceManager,
        MirrorProfileSettingsStore profileStore,
        MirrorWorkspaceResolver? workspaceResolver = null)
    {
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _workspaceResolver = workspaceResolver;
    }

    [Option("-r|--relay", Description = "Optional relay base URL embedded in the service command.")]
    public string? Relay { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID embedded in the service command.")]
    public string? AgentId { get; set; }

    [Option("--workdir", Description = "Optional default working directory embedded in the service command (defaults to ~/.dotrack/workspace).")]
    public string? WorkDir { get; set; }

    [Option("--workspace-only", Description = "Restrict remote command execution and file transfers to the active workspace directory.")]
    public bool WorkspaceOnly { get; set; }

    [Option("--dotrack-path", Description = "Optional explicit path to the dotrack executable.")]
    public string? DotrackPath { get; set; }

    [Option("--no-start", Description = "Install the user-level service definition without starting it immediately.")]
    public bool NoStart { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromContext(context, _profileStore);
        string? normalizedRelay = null;
        if (!string.IsNullOrWhiteSpace(Relay))
        {
            normalizedRelay = MirrorRelayEndpoint.ParseBaseUri(Relay, "mirror service install").ToString().TrimEnd('/');
        }
        else if (!string.IsNullOrWhiteSpace(settings.RelayUrl))
        {
            normalizedRelay = MirrorRelayEndpoint.ParseBaseUri(settings.RelayUrl, "mirror service install").ToString().TrimEnd('/');
        }

        string? validatedAgentId = null;
        if (!string.IsNullOrWhiteSpace(AgentId))
        {
            validatedAgentId = AgentIdValidator.ValidateOrThrow(AgentId, "mirror service install", "--agent-id");
        }
        else if (!string.IsNullOrWhiteSpace(settings.AgentId))
        {
            validatedAgentId = AgentIdValidator.ValidateOrThrow(settings.AgentId, "mirror service install", "--agent-id");
        }

        var workspaceResolver = MirrorWorkspaceCommandHelpers.ResolveEffectiveResolver(_workspaceResolver, context);
        var resolvedWorkspace = workspaceResolver.Resolve(context, WorkDir, _profileStore, commandName: "mirror service install");
        var effectiveWorkDir = workspaceResolver.EnsureReady(resolvedWorkspace, "mirror service install");
        var effectiveRestrictToWorkspace = WorkspaceOnly || settings.RestrictToWorkspace;
        MirrorWorkspaceCommandHelpers.EmitOverlapWarnings(context, workspaceResolver, effectiveWorkDir);

        var result = await _serviceManager.InstallAsync(
            new AgentServiceInstallOptions
            {
                DataDirectory = context.Paths.DataDirectory,
                ProfileName = context.ActiveProfile,
                DotrackExecutableOverride = DotrackPath,
                RelayUrl = normalizedRelay,
                AgentId = validatedAgentId,
                WorkDir = effectiveWorkDir,
                RestrictToWorkspace = effectiveRestrictToWorkspace,
                AllowCleartextFallback = settings.AllowCleartextSecretFallback,
                StartImmediately = !NoStart,
            },
            cancellationToken).ConfigureAwait(false);

        return MirrorServiceCommandOutput.EmitOperation(context, result);
    }
}

/// <summary>
/// Uninstalls the user-level background mirror agent service (<c>dotrack mirror service uninstall</c>).
/// </summary>
[Command("uninstall", Description = "Gracefully stop and remove the user-level background mirror agent service.")]
public sealed class MirrorServiceUninstallCommand : CommandBase<MirrorServiceCommand>
{
    private readonly AgentServiceManager _serviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorServiceUninstallCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorServiceUninstallCommand(AgentServiceManager serviceManager)
    {
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await _serviceManager
            .UninstallAsync(context.Paths.DataDirectory, context.ActiveProfile, cancellationToken)
            .ConfigureAwait(false);
        return MirrorServiceCommandOutput.EmitOperation(context, result);
    }
}

/// <summary>
/// Starts the installed user-level background mirror agent service (<c>dotrack mirror service start</c>).
/// </summary>
[Command("start", Description = "Start the installed user-level background mirror agent service.")]
public sealed class MirrorServiceStartCommand : CommandBase<MirrorServiceCommand>
{
    private readonly AgentServiceManager _serviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorServiceStartCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorServiceStartCommand(AgentServiceManager serviceManager)
    {
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await _serviceManager
            .StartAsync(context.Paths.DataDirectory, context.ActiveProfile, cancellationToken)
            .ConfigureAwait(false);
        return MirrorServiceCommandOutput.EmitOperation(context, result);
    }
}

/// <summary>
/// Gracefully stops the running user-level background mirror agent service (<c>dotrack mirror service stop</c>).
/// </summary>
[Command("stop", Description = "Gracefully stop the user-level background mirror agent service.")]
public sealed class MirrorServiceStopCommand : CommandBase<MirrorServiceCommand>
{
    private readonly AgentServiceManager _serviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorServiceStopCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorServiceStopCommand(AgentServiceManager serviceManager)
    {
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await _serviceManager
            .StopAsync(context.Paths.DataDirectory, context.ActiveProfile, cancellationToken)
            .ConfigureAwait(false);
        return MirrorServiceCommandOutput.EmitOperation(context, result);
    }
}

/// <summary>
/// Inspects both OS-level user service state and live <c>runtime-state.json</c> telemetry (<c>dotrack mirror service status</c>).
/// </summary>
[Command("status", Description = "Show user-level background service state combined with live agent runtime status.")]
public sealed class MirrorServiceStatusCommand : CommandBase<MirrorServiceCommand>
{
    private readonly AgentServiceManager _serviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorServiceStatusCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorServiceStatusCommand(AgentServiceManager serviceManager)
    {
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var status = await _serviceManager
            .GetStatusAsync(context.Paths.DataDirectory, context.ActiveProfile, cancellationToken)
            .ConfigureAwait(false);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(status);
        }
        else
        {
            context.Output.WriteResultLine($"Mirror background service ({status.Platform}, profile '{status.Profile}'):");
            context.Output.WriteResultLine($"  Service Name : {status.ServiceName}");
            context.Output.WriteResultLine($"  Installed    : {status.Installed.ToString().ToLowerInvariant()}");
            context.Output.WriteResultLine($"  Service State: {status.ServiceState} (running={status.ServiceRunning.ToString().ToLowerInvariant()})");
            if (!string.IsNullOrWhiteSpace(status.HostingMode))
            {
                context.Output.WriteResultLine($"  Hosting Mode : {status.HostingMode}");
            }

            context.Output.WriteResultLine($"  Agent Alive  : {status.AgentAlive.ToString().ToLowerInvariant()} (activeSessions={status.ActiveSessionCount})");
            if (status.RuntimeState is not null)
            {
                context.Output.WriteResultLine(
                    $"  Runtime      : state={status.RuntimeState.State} pid={status.RuntimeState.Pid} agentId={status.RuntimeState.AgentId} gen={status.RuntimeState.Generation}");
            }

            context.Output.WriteResultLine($"  Definition   : {status.DefinitionPath}");
            context.Output.WriteResultLine($"  Log File     : {status.LogFilePath}");
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// Reads tail log lines from the background mirror agent log file (<c>dotrack mirror service logs</c>).
/// </summary>
[Command("logs", Description = "Display tail lines from the background mirror agent log file.")]
public sealed class MirrorServiceLogsCommand : CommandBase<MirrorServiceCommand>
{
    private readonly AgentServiceManager _serviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorServiceLogsCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorServiceLogsCommand(AgentServiceManager serviceManager)
    {
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
    }

    [Option("-n|--lines", Description = "Number of trailing log lines to display (1-5000, default: 50).")]
    public int Lines { get; set; } = 50;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Lines <= 0)
        {
            throw new CommandUsageException("--lines must be a positive integer.", "mirror service logs", "--lines");
        }

        var logs = _serviceManager.ReadLogs(context.Paths.DataDirectory, context.ActiveProfile, Lines);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(logs);
        }
        else if (!logs.Exists)
        {
            context.Output.WriteResultLine($"No service log file found yet at '{logs.LogFilePath}'.");
        }
        else if (logs.LineCount == 0)
        {
            context.Output.WriteResultLine($"Service log file '{logs.LogFilePath}' is empty.");
        }
        else
        {
            foreach (var line in logs.Lines)
            {
                context.Output.WriteResultLine(line);
            }
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

internal static class MirrorServiceCommandOutput
{
    public static int EmitOperation(ICommandContext context, AgentServiceOperationResult result)
    {
        if (!result.Ok)
        {
            context.Output.WriteError($"[mirror:{result.ErrorCode ?? "service_error"}] {result.Message}");
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(result);
        }
        else if (result.Ok)
        {
            context.Output.WriteResultLine(result.Message);
            context.Output.WriteResultLine($"  Service Name: {result.ServiceName}");
            if (!string.IsNullOrWhiteSpace(result.HostingMode))
            {
                context.Output.WriteResultLine($"  Hosting Mode: {result.HostingMode}");
            }

            context.Output.WriteResultLine($"  Definition  : {result.DefinitionPath}");
            context.Output.WriteResultLine($"  Log File    : {result.LogFilePath}");
        }

        return result.Ok ? ExitCodes.Success : ExitCodes.RuntimeError;
    }
}

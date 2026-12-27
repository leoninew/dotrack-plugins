using System.Reflection;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Single host entry point (<c>dotrack mirror up</c>):
/// by default runs the mirror agent in the foreground (or reuses an already-alive local tunnel)
/// and prints a 15-minute self-contained <c>dmj1_...</c> join token with stdin hotkeys (<c>i</c>/<c>s</c>/<c>q</c>)
/// and optional <c>--events-json</c>.
/// Pass <c>-b|--background</c> to install and start the user-level background agent service
/// (falling back to a detached background process on Linux without systemd/D-Bus) before exiting immediately,
/// or use <c>--list-codes</c> / <c>--clear-codes</c> to inspect/clear active join codes.
/// </summary>
[Command("up", Description = "Bring this host online as a mirror agent (foreground by default) and issue a dmj1_... join token.")]
public sealed class MirrorUpCommand : CommandBase<MirrorRootCommand>
{
    private const string ForegroundFallbackTip =
        "Tip: run 'dotrack mirror up' (foreground default) if no user service manager is available in this environment.";

    private readonly IRelayHttpClient _relayHttpClient;
    private readonly DeviceIdentityStore _identityStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorAgentRunner _agentRunner;
    private readonly ToolCapabilityProber _capabilityProber;
    private readonly IAgentControlPlane _agentControlPlane;
    private readonly AgentRuntimeStateStore _runtimeStateStore;
    private readonly AgentServiceManager _serviceManager;
    private readonly JoinCodeStore _joinCodeStore;
    private readonly MirrorWorkspaceResolver? _workspaceResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorUpCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorUpCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        MirrorProfileSettingsStore profileStore,
        MirrorAgentRunner agentRunner,
        ToolCapabilityProber capabilityProber,
        IAgentControlPlane agentControlPlane,
        AgentRuntimeStateStore runtimeStateStore,
        AgentServiceManager serviceManager,
        JoinCodeStore joinCodeStore,
        MirrorWorkspaceResolver? workspaceResolver = null)
    {
        _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _agentRunner = agentRunner ?? throw new ArgumentNullException(nameof(agentRunner));
        _capabilityProber = capabilityProber ?? throw new ArgumentNullException(nameof(capabilityProber));
        _agentControlPlane = agentControlPlane ?? throw new ArgumentNullException(nameof(agentControlPlane));
        _runtimeStateStore = runtimeStateStore ?? throw new ArgumentNullException(nameof(runtimeStateStore));
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
        _joinCodeStore = joinCodeStore ?? throw new ArgumentNullException(nameof(joinCodeStore));
        _workspaceResolver = workspaceResolver;
    }

    [Option("-r|--relay", Description = "Relay base URL (persisted to the active profile; inherits existing config if omitted).")]
    public string? Relay { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID matching ^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$ (defaults to profile setting or this machine's device ID).")]
    public string? AgentId { get; set; }

    [Option("--workdir", Description = "Default working directory persisted for mirror executions (defaults to ~/.dotrack/workspace).")]
    public string? WorkDir { get; set; }

    [Option("--workspace-only", Description = "Restrict remote command execution and file transfers to the active workspace directory.")]
    public bool WorkspaceOnly { get; set; }

    [Option("--label", Description = "Human-friendly device label stored in device.json when initializing identity.")]
    public string? Label { get; set; }

    [Option("--tag", Description = "Capability/routing tags advertised to the relay (repeatable or comma-separated).")]
    public string[]? Tags { get; set; }

    [Option("--expose", Description = "Explicit tool names to probe and advertise in agent capabilities (repeatable or comma-separated).")]
    public string[]? ExposeTools { get; set; }

    [Option("--require-e2ee", Description = "Require end-to-end encryption (--e2ee) for interactive executions.")]
    public bool RequireE2ee { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--skip-probe", Description = "Skip probing GET /healthz on the relay.")]
    public bool SkipProbe { get; set; }

    [Option("--no-join-code", Description = "Skip issuing a self-contained dmj1_... join token on startup (useful for reconnecting paired hosts).")]
    public bool NoJoinCode { get; set; }

    [Option("--join-code-ttl", Description = "Join code lifetime in seconds (30-3600, default: 900).")]
    public int JoinCodeTtlSeconds { get; set; } = MirrorProtocolConstants.UpDefaultJoinCodeTtlSeconds;

    [Option("--join-code-uses", Description = "Maximum number of uses for the issued join code (1-20, default: 1).")]
    public int JoinCodeUses { get; set; } = MirrorProtocolConstants.JoinCodeDefaultMaxUses;

    [Option("-b|--background", Description = "Run the mirror agent in the background via user-level OS service (or detached fallback on Linux without systemd/D-Bus).")]
    public bool Background { get; set; }

    [Option("--list-codes", Description = "List active one-time join code metadata (never prints plaintext codes) and exit.")]
    public bool ListCodes { get; set; }

    [Option("--clear-codes", Description = "Clear active one-time join codes and exit.")]
    public bool ClearCodes { get; set; }

    [Option("--events-json", Description = "Emit single-line NDJSON lifecycle events (schemaVersion: 1) to stderr (foreground mode only).")]
    public bool EventsJson { get; set; }

    [Option("--policy-file", Description = "Optional JSON file configuring execution policy.")]
    public string? PolicyFile { get; set; }

    [Option("--allow", Description = "Allowlist executable names (repeatable or comma-separated).")]
    public string[]? AllowCommands { get; set; }

    [Option("--deny", Description = "Explicitly deny executable names (repeatable or comma-separated).")]
    public string[]? DenyCommands { get; set; }

    [Option("--allow-cwd", Description = "Permitted working directory roots (repeatable or comma-separated).")]
    public string[]? AllowCwds { get; set; }

    [Option("--no-shell", Description = "Disable remote --shell execution unconditionally.")]
    public bool NoShell { get; set; }

    [Option("--allow-env", Description = "Permitted caller-supplied environment variable keys (repeatable or comma-separated).")]
    public string[]? AllowEnvKeys { get; set; }

    [Option("--timeout", Description = "Relay health probe timeout in seconds (default: 15).")]
    public int TimeoutSeconds { get; set; } = 15;

    [Option("--dotrack-path", Description = "Optional explicit path to the dotrack executable embedded into the background service.")]
    public string? DotrackPath { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (ListCodes && ClearCodes)
        {
            throw new CommandUsageException(
                "--list-codes and --clear-codes cannot be used together.",
                "mirror up",
                "--clear-codes");
        }

        if ((ListCodes || ClearCodes) && Background)
        {
            throw new CommandUsageException(
                "--list-codes and --clear-codes cannot be combined with --background.",
                "mirror up",
                "--background");
        }

        if (EventsJson && (Background || ListCodes || ClearCodes))
        {
            throw new CommandUsageException(
                "--events-json cannot be combined with --background, --list-codes, or --clear-codes.",
                "mirror up",
                "--events-json");
        }

        if (ListCodes)
        {
            return ExecuteListCodes(context);
        }

        if (ClearCodes)
        {
            return ExecuteClearCodes(context);
        }

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror up", "--timeout");
        }

        if (!NoJoinCode &&
            (JoinCodeTtlSeconds < MirrorProtocolConstants.JoinCodeMinTtlSeconds ||
             JoinCodeTtlSeconds > MirrorProtocolConstants.JoinCodeMaxTtlSeconds))
        {
            throw new CommandUsageException(
                $"--join-code-ttl must be between {MirrorProtocolConstants.JoinCodeMinTtlSeconds} and {MirrorProtocolConstants.JoinCodeMaxTtlSeconds} seconds.",
                "mirror up",
                "--join-code-ttl");
        }

        if (!NoJoinCode &&
            (JoinCodeUses < 1 || JoinCodeUses > MirrorProtocolConstants.JoinCodeMaxUsesLimit))
        {
            throw new CommandUsageException(
                $"--join-code-uses must be between 1 and {MirrorProtocolConstants.JoinCodeMaxUsesLimit}.",
                "mirror up",
                "--join-code-uses");
        }

        var settings = MirrorSettings.FromContext(context, _profileStore);
        var effectiveRestrictToWorkspace = WorkspaceOnly || settings.RestrictToWorkspace;
        var pluginVersion = ResolveCurrentPluginVersion();
        var existingIdentity = _identityStore.TryGet(context.Paths.DataDirectory);
        string? preResolvedAgentId = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror up", "--agent-id")
            : !string.IsNullOrWhiteSpace(settings.AgentId)
                ? AgentIdValidator.ValidateOrThrow(settings.AgentId, "mirror up", "--agent-id")
                : existingIdentity is not null && AgentIdValidator.IsValid(existingIdentity.DeviceId)
                    ? existingIdentity.DeviceId
                    : null;

        // Smart anti-hijack reuse: if an active local agent is already running for this agentId,
        // issue a fresh join token without stealing its live relay tunnel.
        var existingState = _runtimeStateStore.Read(context.Paths.DataDirectory);
        if (preResolvedAgentId is not null &&
            _runtimeStateStore.IsAgentAlive(existingState, preResolvedAgentId) &&
            existingState is not null)
        {
            var runningRelay = !string.IsNullOrWhiteSpace(existingState.RelayUrl)
                ? existingState.RelayUrl.Trim().TrimEnd('/')
                : MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror up").ToString().TrimEnd('/');
            var fingerprint = !string.IsNullOrWhiteSpace(existingState.AgentFingerprint)
                ? existingState.AgentFingerprint
                : existingIdentity?.Fingerprint;

            IssuedJoinTokenResult? freshToken = null;
            if (!NoJoinCode)
            {
                freshToken = _agentControlPlane.IssueJoinToken(
                    context.Paths.DataDirectory,
                    preResolvedAgentId,
                    runningRelay,
                    JoinCodeTtlSeconds,
                    JoinCodeUses,
                    label: "up-reuse",
                    agentFingerprint: fingerprint);
            }

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = true,
                    Version = pluginVersion,
                    Background = Background,
                    AlreadyRunning = true,
                    existingState.Pid,
                    existingState.HostingMode,
                    AgentId = preResolvedAgentId,
                    RelayUrl = runningRelay,
                    WorkDir = existingState.WorkDir,
                    RestrictToWorkspace = effectiveRestrictToWorkspace,
                    existingState.State,
                    existingState.Generation,
                    AgentFingerprint = fingerprint,
                    ActiveSessionCount = existingState.ActiveSessions.Count,
                    JoinCode = freshToken?.JoinCode,
                    JoinToken = freshToken?.JoinToken,
                    JoinCommand = freshToken?.JoinCommand,
                    JoinCodeExpiresAt = freshToken?.ExpiresAt,
                });
            }
            else
            {
                context.Output.WriteResultLine(
                    $"Mirror agent '{preResolvedAgentId}' (v{pluginVersion}) is already running (pid={existingState.Pid}, state={existingState.State}, generation={existingState.Generation}). Reusing existing tunnel.");
                if (!string.IsNullOrWhiteSpace(existingState.WorkDir))
                {
                    context.Output.WriteResultLine($"  WorkDir    : {existingState.WorkDir}");
                }

                context.Output.WriteResultLine($"  Restrict   : {effectiveRestrictToWorkspace.ToString().ToLowerInvariant()}");
                if (freshToken is not null)
                {
                    context.Output.WriteResultLine($"  Expires At : {freshToken.ExpiresAt} ({JoinCodeTtlSeconds}s, uses={JoinCodeUses})");
                    context.Output.WriteResultLine("Run on client host:");
                    context.Output.WriteResultLine($"  {freshToken.JoinCommand}");
                }
            }

            return ExitCodes.Success;
        }

        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror up");
        var normalizedRelayUrl = relayBaseUri.ToString().TrimEnd('/');

        var workspaceResolver = MirrorWorkspaceCommandHelpers.ResolveEffectiveResolver(_workspaceResolver, context);
        var resolvedWorkspace = workspaceResolver.Resolve(context, WorkDir, _profileStore, commandName: "mirror up");
        var effectiveWorkDir = workspaceResolver.EnsureReady(resolvedWorkspace, "mirror up");
        string? explicitWorkDir = !string.IsNullOrWhiteSpace(WorkDir) ? effectiveWorkDir : null;

        var basePolicy = string.IsNullOrWhiteSpace(PolicyFile)
            ? AgentPolicyConfig.Unrestricted
            : AgentPolicyFileLoader.LoadFromFile(PolicyFile, "mirror up");

        var explicitTags = NormalizeOrNull(Tags);
        var explicitExposeTools = NormalizeOrNull(ExposeTools);
        var explicitAllowCommands = NormalizeOrNull(AllowCommands);
        var explicitDenyCommands = NormalizeOrNull(DenyCommands);
        var explicitAllowCwds = NormalizeOrNull(AllowCwds);
        var explicitAllowEnvKeys = NormalizeOrNull(AllowEnvKeys);
        var effectiveRequireE2ee = RequireE2ee || settings.RequireE2ee;
        var effectiveExposeTools = explicitExposeTools ?? (settings.ExposeTools.Count > 0 ? settings.ExposeTools : null);
        var effectiveTags = explicitTags ?? (settings.Tags.Count > 0 ? settings.Tags : null);

        // Validate policy + workspace sandbox BEFORE persisting profile settings or installing a background service.
        var mergedPolicy = AgentPolicyFileLoader.MergeCliOverrides(
            basePolicy,
            allowCommands: explicitAllowCommands,
            denyCommands: explicitDenyCommands,
            allowCwds: explicitAllowCwds,
            allowShell: NoShell ? false : null,
            allowEnvKeys: explicitAllowEnvKeys,
            exposeTools: effectiveExposeTools,
            requireE2ee: effectiveRequireE2ee ? true : null);
        mergedPolicy = workspaceResolver.ApplyWorkspaceSandbox(
            mergedPolicy,
            effectiveWorkDir,
            effectiveRestrictToWorkspace,
            "mirror up");

        MirrorWorkspaceCommandHelpers.EmitOverlapWarnings(context, workspaceResolver, effectiveWorkDir);

        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;
        DeviceInitResult initResult;
        try
        {
            initResult = _identityStore.EnsureInitialized(
                context.Paths.DataDirectory,
                context.Secrets,
                new DeviceInitOptions
                {
                    Label = Label,
                    AllowCleartextFallback = allowFallback,
                });
        }
        catch (SecretStoreException ex)
        {
            var hint = allowFallback
                ? string.Empty
                : " Pass --allow-cleartext-fallback or set mirror:allowCleartextSecretFallback=true on headless Unix hosts without a keyring.";
            context.Output.WriteError($"[mirror:secret_store_error] {ex.Message}{hint}");
            return ExitCodes.RuntimeError;
        }

        var identity = initResult.Identity;
        var validatedAgentId = preResolvedAgentId
            ?? (AgentIdValidator.IsValid(identity.DeviceId)
                ? identity.DeviceId
                : AgentIdValidator.ResolveDefaultFromHostname());
        var agentSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (string.IsNullOrEmpty(agentSeed))
        {
            context.Output.WriteError(
                $"[mirror:{MirrorErrorCodes.InvalidDeviceAuth}] Local device private key is missing from ISecretStore. Run 'dotrack mirror device init --force'.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }

        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);

        _ = _profileStore.Update(context.Paths.DataDirectory, context.ActiveProfile, current => current with
        {
            RelayUrl = normalizedRelayUrl,
            AgentId = validatedAgentId,
            WorkDir = explicitWorkDir ?? current.WorkDir,
            Tags = explicitTags ?? current.Tags,
            ExposeTools = explicitExposeTools ?? current.ExposeTools,
            RequireE2ee = RequireE2ee ? true : current.RequireE2ee,
            RestrictToWorkspace = WorkspaceOnly ? true : current.RestrictToWorkspace,
            AllowCleartextSecretFallback = AllowCleartextFallback ? true : current.AllowCleartextSecretFallback,
        });

        if (!SkipProbe)
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
                _ = await _relayHttpClient.GetHealthAsync(relayBaseUri, probeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ExitCodes.Cancelled;
            }
            catch (OperationCanceledException)
            {
                context.Output.WriteError($"[mirror:{MirrorErrorCodes.RelayUnreachable}] Timed out probing relay health at '{normalizedRelayUrl}'.");
                return MirrorProtocolConstants.ExitCodeTransportError;
            }
            catch (RelayRequestException ex)
            {
                var relayHint = string.IsNullOrWhiteSpace(Relay)
                    ? $" Hint: pass '-r <relay-url>' or run 'dotrack config set {MirrorConfigurationKeys.RelayUrl} <relay-url> --base' if cached relay '{normalizedRelayUrl}' is unreachable or outdated."
                    : string.Empty;
                context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}{relayHint}");
                return MirrorProtocolConstants.ExitCodeTransportError;
            }
        }

        var configWarnings = MirrorConfigShadowDetector.DetectOverrides(
            context,
            profileName,
            savedRelayUrl: normalizedRelayUrl,
            savedDefaultTarget: null,
            savedAgentId: validatedAgentId);
        foreach (var warning in configWarnings)
        {
            context.Output.WriteDiagnostic($"[mirror:config_shadowed] {warning}");
        }

        // Background mode (-b|--background): install/start user-level service (or detached fallback on Linux without systemd/D-Bus).
        if (Background)
        {
            var serviceResult = await _serviceManager.InstallAsync(
                new AgentServiceInstallOptions
                {
                    DataDirectory = context.Paths.DataDirectory,
                    ProfileName = context.ActiveProfile,
                    DotrackExecutableOverride = DotrackPath,
                    RelayUrl = normalizedRelayUrl,
                    AgentId = validatedAgentId,
                    WorkDir = effectiveWorkDir,
                    RestrictToWorkspace = effectiveRestrictToWorkspace,
                    PolicyFile = string.IsNullOrWhiteSpace(PolicyFile) ? null : Path.GetFullPath(PolicyFile.Trim()),
                    RequireE2ee = effectiveRequireE2ee,
                    NoShell = NoShell,
                    AllowCleartextFallback = allowFallback,
                    Tags = effectiveTags,
                    ExposeTools = effectiveExposeTools,
                    AllowCommands = explicitAllowCommands,
                    DenyCommands = explicitDenyCommands,
                    AllowCwds = explicitAllowCwds,
                    AllowEnvKeys = explicitAllowEnvKeys,
                    StartImmediately = true,
                },
                cancellationToken).ConfigureAwait(false);

            if (!serviceResult.Ok)
            {
                var failureMessage = $"{serviceResult.Message} {ForegroundFallbackTip}";
                context.Output.WriteError($"[mirror:{serviceResult.ErrorCode ?? "service_error"}] {failureMessage}");
                if (context.Format == OutputFormat.Json)
                {
                    context.Output.WriteJson(new
                    {
                        SchemaVersion = ControlPlaneSchema.CurrentVersion,
                        Ok = false,
                        Version = pluginVersion,
                        Background = true,
                        AlreadyRunning = false,
                        AgentId = validatedAgentId,
                        RelayUrl = normalizedRelayUrl,
                        WorkDir = effectiveWorkDir,
                        RestrictToWorkspace = effectiveRestrictToWorkspace,
                        serviceResult.ServiceName,
                        serviceResult.Platform,
                        serviceResult.HostingMode,
                        serviceResult.FallbackUsed,
                        serviceResult.Pid,
                        serviceResult.LogFilePath,
                        ErrorCode = serviceResult.ErrorCode ?? "service_error",
                        Message = failureMessage,
                        Tip = ForegroundFallbackTip,
                    });
                }

                return ExitCodes.RuntimeError;
            }

            IssuedJoinTokenResult? bgToken = null;
            if (!NoJoinCode)
            {
                bgToken = _agentControlPlane.IssueJoinToken(
                    context.Paths.DataDirectory,
                    validatedAgentId,
                    normalizedRelayUrl,
                    JoinCodeTtlSeconds,
                    JoinCodeUses,
                    label: "up",
                    agentFingerprint: identity.Fingerprint);
            }

            var effectiveHostingMode = serviceResult.HostingMode ?? ControlPlaneSchema.HostingModeService;
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = true,
                    Version = pluginVersion,
                    Background = true,
                    AlreadyRunning = false,
                    AgentId = validatedAgentId,
                    RelayUrl = normalizedRelayUrl,
                    WorkDir = effectiveWorkDir,
                    RestrictToWorkspace = effectiveRestrictToWorkspace,
                    AgentDeviceId = identity.DeviceId,
                    AgentFingerprint = identity.Fingerprint,
                    serviceResult.Platform,
                    serviceResult.ServiceName,
                    HostingMode = effectiveHostingMode,
                    serviceResult.FallbackUsed,
                    serviceResult.Pid,
                    serviceResult.DefinitionPath,
                    serviceResult.LogFilePath,
                    JoinCode = bgToken?.JoinCode,
                    JoinToken = bgToken?.JoinToken,
                    JoinCommand = bgToken?.JoinCommand,
                    JoinCodeExpiresAt = bgToken?.ExpiresAt,
                });
            }
            else
            {
                if (serviceResult.FallbackUsed)
                {
                    var pidLabel = serviceResult.Pid.HasValue ? $", pid={serviceResult.Pid.Value}" : string.Empty;
                    context.Output.WriteResultLine(
                        $"Systemd user service unavailable; mirror agent started in detached background mode (hostingMode={effectiveHostingMode}{pidLabel}).");
                }
                else
                {
                    context.Output.WriteResultLine(
                        $"Mirror agent started in background ({serviceResult.Platform}, hostingMode={effectiveHostingMode}, service '{serviceResult.ServiceName}').");
                }

                context.Output.WriteResultLine($"  Version     : {pluginVersion}");
                context.Output.WriteResultLine($"  Agent ID    : {validatedAgentId}");
                context.Output.WriteResultLine($"  Relay       : {normalizedRelayUrl}");
                context.Output.WriteResultLine($"  WorkDir     : {effectiveWorkDir}");
                context.Output.WriteResultLine($"  Restrict    : {effectiveRestrictToWorkspace.ToString().ToLowerInvariant()}");
                context.Output.WriteResultLine($"  Fingerprint : {identity.Fingerprint}");
                context.Output.WriteResultLine($"  Log File    : {serviceResult.LogFilePath}");
                if (serviceResult.FallbackUsed)
                {
                    context.Output.WriteResultLine("  Stop With   : dotrack mirror disconnect --agent");
                }

                if (bgToken is not null)
                {
                    context.Output.WriteResultLine($"  Expires At  : {bgToken.ExpiresAt} ({JoinCodeTtlSeconds}s, uses={JoinCodeUses})");
                    context.Output.WriteResultLine("Run on client host:");
                    context.Output.WriteResultLine($"  {bgToken.JoinCommand}");
                }
            }

            return ExitCodes.Success;
        }

        // Default mode (foreground): attach in current terminal with interactive stdin hotkeys.
        IssuedJoinTokenResult? initialToken = null;
        if (!NoJoinCode)
        {
            initialToken = _agentControlPlane.IssueJoinToken(
                context.Paths.DataDirectory,
                validatedAgentId,
                normalizedRelayUrl,
                JoinCodeTtlSeconds,
                JoinCodeUses,
                label: "up-foreground",
                agentFingerprint: identity.Fingerprint);
        }

        var stderr = context.Output.StandardError;
        stderr.WriteLine($"Mirror agent starting in foreground (v{pluginVersion}): agentId={validatedAgentId} relay={normalizedRelayUrl} workDir={effectiveWorkDir} restrictToWorkspace={effectiveRestrictToWorkspace.ToString().ToLowerInvariant()} fingerprint={identity.Fingerprint}");
        if (initialToken is not null)
        {
            stderr.WriteLine($"  Expires At : {initialToken.ExpiresAt} ({JoinCodeTtlSeconds}s, uses={JoinCodeUses})");
            stderr.WriteLine("  Join on client host:");
            stderr.WriteLine($"    {initialToken.JoinCommand}");
        }

        stderr.WriteLine("  Interactive commands (type line + Enter): [i] new join token | [s] status | [q] stop");
        stderr.Flush();

        var capabilities = _capabilityProber.BuildCapabilities(mergedPolicy);

        using var hotkeyStopCts = new CancellationTokenSource();
        using var linkedRunCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hotkeyStopCts.Token);
        using var hotkeyLoopCts = CancellationTokenSource.CreateLinkedTokenSource(linkedRunCts.Token);

        var hotkeyTask = Task.Run(() => RunForegroundHotkeyLoopAsync(
            context,
            validatedAgentId,
            normalizedRelayUrl,
            identity.Fingerprint,
            hotkeyStopCts,
            hotkeyLoopCts.Token));

        int exitCode;
        try
        {
            var runnerOptions = new AgentRunnerOptions
            {
                RelayBaseUri = relayBaseUri,
                AgentId = validatedAgentId,
                AgentDeviceId = identity.DeviceId,
                AgentPublicKey = identity.PublicKey,
                AgentFingerprint = identity.Fingerprint,
                AgentPrivateKeySeed = agentSeed,
                WorkDir = effectiveWorkDir,
                AgentVersion = ResolveCurrentPluginVersion(),
                DataDirectory = context.Paths.DataDirectory,
                Tags = effectiveTags,
                Policy = mergedPolicy,
                Capabilities = capabilities,
                EventSink = EventsJson ? new NdjsonMirrorEventSink(stderr) : NullMirrorEventSink.Instance,
                RuntimeStateStore = _runtimeStateStore,
            };

            exitCode = await _agentRunner
                .RunAsync(runnerOptions, stderr, linkedRunCts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await hotkeyLoopCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }

            try
            {
                await hotkeyTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort hotkey loop exit (stdin reader may still be awaiting OS input).
            }
        }

        if (hotkeyStopCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Success;
        }

        return exitCode;
    }

    private int ExecuteListCodes(ICommandContext context)
    {
        var filterAgent = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror up", "--agent-id")
            : null;
        var active = _joinCodeStore.ListActive(context.Paths.DataDirectory, filterAgent);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Action = "list-codes",
                Count = active.Count,
                Codes = active.Select(static c => new
                {
                    c.Id,
                    c.AgentId,
                    c.Label,
                    c.CreatedAt,
                    c.ExpiresAt,
                    c.MaxUses,
                    c.RemainingUses,
                    c.FailedAttempts,
                }),
            });
        }
        else if (active.Count == 0)
        {
            context.Output.WriteResultLine("No active join codes.");
        }
        else
        {
            context.Output.WriteResultLine($"Active join codes ({active.Count}):");
            foreach (var c in active)
            {
                var labelSuffix = string.IsNullOrWhiteSpace(c.Label) ? string.Empty : $" label={c.Label}";
                context.Output.WriteResultLine(
                    $"  {c.Id}  agent={c.AgentId ?? "*"}  remaining={c.RemainingUses}/{c.MaxUses}  failed={c.FailedAttempts}/{MirrorProtocolConstants.JoinCodeMaxFailedAttempts}  expires={c.ExpiresAt}{labelSuffix}");
            }
        }

        return ExitCodes.Success;
    }

    private int ExecuteClearCodes(ICommandContext context)
    {
        var filterAgent = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror up", "--agent-id")
            : null;
        var clearedCount = _joinCodeStore.Clear(context.Paths.DataDirectory, filterAgent);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Action = "clear-codes",
                AgentId = filterAgent,
                ClearedCount = clearedCount,
            });
        }
        else
        {
            var scope = filterAgent is null ? "all agents" : $"agent '{filterAgent}'";
            context.Output.WriteResultLine($"Cleared {clearedCount} active join code(s) for {scope}.");
        }

        return ExitCodes.Success;
    }

    private async Task RunForegroundHotkeyLoopAsync(
        ICommandContext context,
        string agentId,
        string normalizedRelayUrl,
        string agentFingerprint,
        CancellationTokenSource hotkeyStopCts,
        CancellationToken cancellationToken)
    {
        var stdin = context.Streams.StandardInput;
        var stderr = context.Output.StandardError;

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await stdin.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            // EOF on redirected/closed stdin: exit hotkey loop silently without stopping the agent tunnel.
            if (line is null)
            {
                break;
            }

            var cmd = line.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cmd))
            {
                continue;
            }

            switch (cmd)
            {
                case "i":
                case "invite":
                    try
                    {
                        var issued = _agentControlPlane.IssueJoinToken(
                            context.Paths.DataDirectory,
                            agentId,
                            normalizedRelayUrl,
                            JoinCodeTtlSeconds,
                            JoinCodeUses,
                            label: "up-hotkey",
                            agentFingerprint: agentFingerprint);
                        stderr.WriteLine($"[mirror:invite] New join token (expires {issued.ExpiresAt}):");
                        stderr.WriteLine($"  {issued.JoinCommand}");
                        stderr.Flush();
                    }
                    catch (Exception ex)
                    {
                        stderr.WriteLine($"[mirror:invite_error] {ex.Message}");
                        stderr.Flush();
                    }

                    break;

                case "s":
                case "status":
                    try
                    {
                        var status = _agentControlPlane.GetStatus(context.Paths.DataDirectory);
                        var stateName = status.RuntimeState?.State ?? "unknown";
                        var gen = status.RuntimeState?.Generation ?? 0;
                        stderr.WriteLine(
                            $"[mirror:status] agentId={agentId} version={ResolveCurrentPluginVersion()} state={stateName} generation={gen} activeSessions={status.ActiveSessions.Count} trustedDevices={status.TrustedDeviceCount} activeJoinCodes={status.ActiveJoinCodeCount}");
                        stderr.Flush();
                    }
                    catch (Exception ex)
                    {
                        stderr.WriteLine($"[mirror:status_error] {ex.Message}");
                        stderr.Flush();
                    }

                    break;

                case "q":
                case "quit":
                case "exit":
                    stderr.WriteLine("[mirror:up] Stopping mirror agent gracefully...");
                    stderr.Flush();
                    try
                    {
                        await hotkeyStopCts.CancelAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Ignore.
                    }

                    return;
            }
        }
    }

    private static IReadOnlyList<string>? NormalizeOrNull(string[]? values)
    {
        if (values is null || values.Length == 0)
        {
            return null;
        }

        var normalized = MirrorSettings.NormalizeList(values);
        return normalized.Count == 0 ? null : normalized;
    }

    internal static string ResolveCurrentPluginVersion()
    {
        var assembly = typeof(MirrorPlugin).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var trimmed = informational.Trim();
            var plusIndex = trimmed.IndexOf('+', StringComparison.Ordinal);
            var core = plusIndex >= 0 ? trimmed[..plusIndex] : trimmed;
            if (!string.IsNullOrWhiteSpace(core))
            {
                return core;
            }
        }

        return assembly.GetName().Version?.ToString(3) ?? MirrorProtocolConstants.DefaultRelayVersion;
    }
}

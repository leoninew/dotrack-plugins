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
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Minimalist single-command agent launcher (<c>dotrack mirror up</c>) that initializes identity,
/// persists profile defaults, probes the relay, issues a 15-minute self-contained <c>dmj1_...</c> join token,
/// avoids hijacking an already-running local agent for the same <c>agentId</c>, and runs the foreground tunnel
/// with an optional stdin hotkey loop (<c>i</c> / <c>s</c> / <c>q</c>) reading strictly from <see cref="ICommandContext.Streams"/>.
/// </summary>
[Command("up", Description = "Bring this host online as a mirror agent and print a self-contained dmj1_... join token.")]
public sealed class MirrorUpCommand : CommandBase<MirrorRootCommand>
{
    private readonly IRelayHttpClient _relayHttpClient;
    private readonly DeviceIdentityStore _identityStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorAgentRunner _agentRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly ToolCapabilityProber _capabilityProber;
    private readonly IAgentControlPlane _agentControlPlane;
    private readonly AgentRuntimeStateStore _runtimeStateStore;
    private readonly AgentServiceManager _serviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorUpCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorUpCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        MirrorProfileSettingsStore profileStore,
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver,
        ToolCapabilityProber capabilityProber,
        IAgentControlPlane agentControlPlane,
        AgentRuntimeStateStore runtimeStateStore,
        AgentServiceManager serviceManager)
    {
        _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _agentRunner = agentRunner ?? throw new ArgumentNullException(nameof(agentRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _capabilityProber = capabilityProber ?? throw new ArgumentNullException(nameof(capabilityProber));
        _agentControlPlane = agentControlPlane ?? throw new ArgumentNullException(nameof(agentControlPlane));
        _runtimeStateStore = runtimeStateStore ?? throw new ArgumentNullException(nameof(runtimeStateStore));
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));
    }

    /// <summary>
    /// Compatibility constructor using a default <see cref="AgentServiceManager"/>.
    /// </summary>
    public MirrorUpCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        MirrorProfileSettingsStore profileStore,
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver,
        ToolCapabilityProber capabilityProber,
        IAgentControlPlane agentControlPlane,
        AgentRuntimeStateStore runtimeStateStore)
        : this(
            relayHttpClient,
            identityStore,
            profileStore,
            agentRunner,
            credentialResolver,
            capabilityProber,
            agentControlPlane,
            runtimeStateStore,
            new AgentServiceManager(new SystemServiceProcessRunner(), new SystemServicePlatformProvider(), agentControlPlane))
    {
    }

    [Option("-r|--relay", Description = "Relay base URL (persisted to the active profile; inherits existing config if omitted).")]
    public string? Relay { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID matching ^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$ (defaults to profile setting or sanitized hostname).")]
    public string? AgentId { get; set; }

    [Option("--workdir", Description = "Default working directory persisted for mirror agent executions.")]
    public string? WorkDir { get; set; }

    [Option("--label", Description = "Human-friendly device label stored in device.json when initializing identity.")]
    public string? Label { get; set; }

    [Option("--auth-mode", Description = "Caller authorization mode: auto (default), device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--tag", Description = "Capability/routing tags advertised to the relay (repeatable or comma-separated).")]
    public string[]? Tags { get; set; }

    [Option("--expose", Description = "Explicit tool names to probe and advertise in agent capabilities (repeatable or comma-separated).")]
    public string[]? ExposeTools { get; set; }

    [Option("--require-e2ee", Description = "Require Stage 3 end-to-end encryption (--e2ee) for interactive executions.")]
    public bool RequireE2ee { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--skip-probe", Description = "Skip probing GET /healthz on the relay.")]
    public bool SkipProbe { get; set; }

    [Option("--no-join-code", Description = "Skip issuing a self-contained dmj1_... join token on startup.")]
    public bool NoJoinCode { get; set; }

    [Option("--join-code-ttl", Description = "Join code lifetime in seconds (30-3600, default: 900).")]
    public int JoinCodeTtlSeconds { get; set; } = MirrorProtocolConstants.UpDefaultJoinCodeTtlSeconds;

    [Option("--join-code-uses", Description = "Maximum number of uses for the issued join code (1-20, default: 1).")]
    public int JoinCodeUses { get; set; } = MirrorProtocolConstants.JoinCodeDefaultMaxUses;

    [Option("--events-json", Description = "Emit single-line NDJSON lifecycle events (schemaVersion: 1) to stderr.")]
    public bool EventsJson { get; set; }

    [Option("--policy-file", Description = "Optional JSON file configuring Stage 3 execution policy.")]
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

    [Option("-d|--background", Description = "Install and start the user-level background agent service, issue a 15-minute join token, and exit immediately.")]
    public bool Background { get; set; }

    [Option("--dotrack-path", Description = "Optional explicit path to the dotrack executable when using --background.")]
    public string? DotrackPath { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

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
        var validatedAgentId = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror up", "--agent-id")
            : !string.IsNullOrWhiteSpace(settings.AgentId)
                ? AgentIdValidator.ValidateOrThrow(settings.AgentId, "mirror up", "--agent-id")
                : AgentIdValidator.ResolveDefaultFromHostname();

        // Smart anti-hijack reuse: if an active local agent is already running for this agentId,
        // issue a fresh join token without stealing its live relay tunnel.
        var existingState = _runtimeStateStore.Read(context.Paths.DataDirectory);
        if (_runtimeStateStore.IsAgentAlive(existingState, validatedAgentId) && existingState is not null)
        {
            var runningRelay = !string.IsNullOrWhiteSpace(existingState.RelayUrl)
                ? existingState.RelayUrl.Trim().TrimEnd('/')
                : MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror up").ToString().TrimEnd('/');
            var fingerprint = !string.IsNullOrWhiteSpace(existingState.AgentFingerprint)
                ? existingState.AgentFingerprint
                : _identityStore.TryGet(context.Paths.DataDirectory)?.Fingerprint;

            IssuedJoinTokenResult? freshToken = null;
            if (!NoJoinCode)
            {
                freshToken = _agentControlPlane.IssueJoinToken(
                    context.Paths.DataDirectory,
                    validatedAgentId,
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
                    AlreadyRunning = true,
                    existingState.Pid,
                    AgentId = validatedAgentId,
                    RelayUrl = runningRelay,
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
                    $"Mirror agent '{validatedAgentId}' is already running (pid={existingState.Pid}, state={existingState.State}, generation={existingState.Generation}). Reusing existing tunnel.");
                if (freshToken is not null)
                {
                    context.Output.WriteResultLine($"  Join Token : {freshToken.JoinToken}");
                    context.Output.WriteResultLine($"  Expires At : {freshToken.ExpiresAt} ({JoinCodeTtlSeconds}s, uses={JoinCodeUses})");
                    context.Output.WriteResultLine("Run on client host:");
                    context.Output.WriteResultLine($"  {freshToken.JoinCommand}");
                }
            }

            return ExitCodes.Success;
        }

        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror up");
        var normalizedRelayUrl = relayBaseUri.ToString().TrimEnd('/');

        string? explicitWorkDir = null;
        if (!string.IsNullOrWhiteSpace(WorkDir))
        {
            explicitWorkDir = Path.GetFullPath(WorkDir.Trim());
            if (!Directory.Exists(explicitWorkDir))
            {
                throw new CommandUsageException($"Working directory does not exist: '{explicitWorkDir}'.", "mirror up", "--workdir");
            }
        }

        var effectiveAuthModeRaw = !string.IsNullOrWhiteSpace(AuthMode) ? AuthMode : settings.AuthMode;
        var parsedAuthMode = MirrorAuthModeParser.Parse(effectiveAuthModeRaw, "mirror up");
        var canonicalAuthMode = parsedAuthMode.ToString().ToLowerInvariant();

        var basePolicy = string.IsNullOrWhiteSpace(PolicyFile)
            ? AgentPolicyConfig.Unrestricted
            : AgentPolicyFileLoader.LoadFromFile(PolicyFile, "mirror up");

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
        var agentSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (string.IsNullOrEmpty(agentSeed))
        {
            context.Output.WriteError(
                $"[mirror:{MirrorErrorCodes.InvalidDeviceAuth}] Local device private key is missing from ISecretStore. Run 'dotrack mirror device init --force'.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }

        var explicitTags = NormalizeOrNull(Tags);
        var explicitExposeTools = NormalizeOrNull(ExposeTools);
        var effectiveRequireE2ee = RequireE2ee || settings.RequireE2ee;
        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);

        var persistedProfile = _profileStore.Update(context.Paths.DataDirectory, context.ActiveProfile, current => current with
        {
            RelayUrl = normalizedRelayUrl,
            AgentId = validatedAgentId,
            WorkDir = explicitWorkDir ?? current.WorkDir,
            Tags = explicitTags ?? current.Tags,
            ExposeTools = explicitExposeTools ?? current.ExposeTools,
            RequireE2ee = RequireE2ee ? true : current.RequireE2ee,
            AuthMode = !string.IsNullOrWhiteSpace(AuthMode) ? canonicalAuthMode : (current.AuthMode ?? canonicalAuthMode),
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
                context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
                return MirrorProtocolConstants.ExitCodeTransportError;
            }
        }

        var effectiveWorkDir = explicitWorkDir
            ?? (!string.IsNullOrWhiteSpace(persistedProfile.WorkDir)
                ? Path.GetFullPath(persistedProfile.WorkDir.Trim())
                : Environment.CurrentDirectory);

        if (!Directory.Exists(effectiveWorkDir))
        {
            throw new CommandUsageException($"Working directory does not exist: '{effectiveWorkDir}'.", "mirror up", "--workdir");
        }

        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, validatedAgentId);
        if (parsedAuthMode == MirrorAuthMode.Token && !callerToken.HasValue)
        {
            throw new CommandUsageException(
                $"Caller token is required by default (fail-closed) in --auth-mode token for '{validatedAgentId}'.",
                "mirror up",
                "--auth-mode");
        }

        var configWarnings = MirrorSetupConfigShadowDetector.DetectOverrides(
            context,
            profileName,
            savedRelayUrl: normalizedRelayUrl,
            savedDefaultTarget: null,
            savedAgentId: validatedAgentId);
        foreach (var warning in configWarnings)
        {
            context.Output.WriteDiagnostic($"[mirror:config_shadowed] {warning}");
        }

        IssuedJoinTokenResult? initialToken = null;
        if (!NoJoinCode)
        {
            initialToken = _agentControlPlane.IssueJoinToken(
                context.Paths.DataDirectory,
                validatedAgentId,
                normalizedRelayUrl,
                JoinCodeTtlSeconds,
                JoinCodeUses,
                label: Background ? "up-background" : "up",
                agentFingerprint: identity.Fingerprint);
        }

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
                    StartImmediately = true,
                },
                cancellationToken).ConfigureAwait(false);

            if (!serviceResult.Ok)
            {
                context.Output.WriteError($"[mirror:{serviceResult.ErrorCode ?? "service_error"}] {serviceResult.Message}");
                if (context.Format == OutputFormat.Json)
                {
                    context.Output.WriteJson(new
                    {
                        SchemaVersion = ControlPlaneSchema.CurrentVersion,
                        Ok = false,
                        Background = true,
                        AlreadyRunning = false,
                        AgentId = validatedAgentId,
                        RelayUrl = normalizedRelayUrl,
                        serviceResult.ServiceName,
                        serviceResult.Platform,
                        ErrorCode = serviceResult.ErrorCode ?? "service_error",
                        serviceResult.Message,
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
                    Background = true,
                    AlreadyRunning = false,
                    AgentId = validatedAgentId,
                    RelayUrl = normalizedRelayUrl,
                    AgentDeviceId = identity.DeviceId,
                    AgentFingerprint = identity.Fingerprint,
                    serviceResult.Platform,
                    serviceResult.ServiceName,
                    serviceResult.DefinitionPath,
                    serviceResult.LogFilePath,
                    JoinCode = initialToken?.JoinCode,
                    JoinToken = initialToken?.JoinToken,
                    JoinCommand = initialToken?.JoinCommand,
                    JoinCodeExpiresAt = initialToken?.ExpiresAt,
                });
            }
            else
            {
                context.Output.WriteResultLine($"Mirror agent started in background ({serviceResult.Platform}, service '{serviceResult.ServiceName}').");
                context.Output.WriteResultLine($"  Agent ID    : {validatedAgentId}");
                context.Output.WriteResultLine($"  Relay       : {normalizedRelayUrl}");
                context.Output.WriteResultLine($"  Fingerprint : {identity.Fingerprint}");
                context.Output.WriteResultLine($"  Log File    : {serviceResult.LogFilePath}");
                if (initialToken is not null)
                {
                    context.Output.WriteResultLine($"  Join Token  : {initialToken.JoinToken}");
                    context.Output.WriteResultLine($"  Expires At  : {initialToken.ExpiresAt} ({JoinCodeTtlSeconds}s, uses={JoinCodeUses})");
                    context.Output.WriteResultLine("Run on client host:");
                    context.Output.WriteResultLine($"  {initialToken.JoinCommand}");
                }
            }

            return ExitCodes.Success;
        }

        var stderr = context.Output.StandardError;
        stderr.WriteLine($"Mirror agent starting: agentId={validatedAgentId} relay={normalizedRelayUrl} fingerprint={identity.Fingerprint}");
        if (initialToken is not null)
        {
            stderr.WriteLine($"  Join Token : {initialToken.JoinToken}");
            stderr.WriteLine($"  Expires At : {initialToken.ExpiresAt} ({JoinCodeTtlSeconds}s, uses={JoinCodeUses})");
            stderr.WriteLine("  Join on client host:");
            stderr.WriteLine($"    {initialToken.JoinCommand}");
        }

        stderr.WriteLine("  Interactive commands (type line + Enter): [i] new join token | [s] status | [q] stop");
        stderr.Flush();

        var effectiveExposeTools = explicitExposeTools ?? (persistedProfile.ExposeTools is { Count: > 0 } ? persistedProfile.ExposeTools : null);
        var mergedPolicy = AgentPolicyFileLoader.MergeCliOverrides(
            basePolicy,
            allowCommands: NormalizeOrNull(AllowCommands),
            denyCommands: NormalizeOrNull(DenyCommands),
            allowCwds: NormalizeOrNull(AllowCwds),
            allowShell: NoShell ? false : null,
            allowEnvKeys: NormalizeOrNull(AllowEnvKeys),
            exposeTools: effectiveExposeTools,
            requireE2ee: effectiveRequireE2ee ? true : null);
        var effectiveTags = explicitTags ?? (persistedProfile.Tags is { Count: > 0 } ? persistedProfile.Tags : null);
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
                ExpectedCallerToken = parsedAuthMode == MirrorAuthMode.Device ? null : callerToken.Value,
                AllowNoCallerToken = false,
                AuthMode = parsedAuthMode,
                AgentVersion = MirrorProtocolConstants.DefaultRelayVersion,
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
                            $"[mirror:status] agentId={agentId} state={stateName} generation={gen} activeSessions={status.ActiveSessions.Count} trustedDevices={status.TrustedDeviceCount} pendingPairings={status.PendingPairingCount} activeJoinCodes={status.ActiveJoinCodeCount}");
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
}

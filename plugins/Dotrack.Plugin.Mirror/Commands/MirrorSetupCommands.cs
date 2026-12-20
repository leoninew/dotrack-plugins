using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// One-line setup command group for configuring a mirror agent or client (<c>dotrack mirror setup</c> / <c>init</c>).
/// </summary>
[Command("setup", Aliases = ["init"], Description = "One-line setup for a mirror agent or client profile.")]
public sealed class MirrorSetupCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Configures the active profile for a remote mirror agent host in a single command,
/// initializing Ed25519 identity, probing the relay, and optionally starting the agent immediately.
/// </summary>
[Command("agent", Description = "Configure this host as a mirror agent, initialize Ed25519 identity, probe relay, and optionally start.")]
public sealed class MirrorSetupAgentCommand : CommandBase<MirrorSetupCommand>
{
    private readonly IRelayHttpClient _relayHttpClient;
    private readonly DeviceIdentityStore _identityStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorAgentRunner _agentRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly ToolCapabilityProber _capabilityProber;
    private readonly JoinCodeStore _joinCodeStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorSetupAgentCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorSetupAgentCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        MirrorProfileSettingsStore profileStore,
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver,
        ToolCapabilityProber capabilityProber,
        JoinCodeStore joinCodeStore)
    {
        _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _agentRunner = agentRunner ?? throw new ArgumentNullException(nameof(agentRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _capabilityProber = capabilityProber ?? throw new ArgumentNullException(nameof(capabilityProber));
        _joinCodeStore = joinCodeStore ?? throw new ArgumentNullException(nameof(joinCodeStore));
    }

    /// <summary>
    /// Compatibility constructor using a default <see cref="JoinCodeStore"/>.
    /// </summary>
    public MirrorSetupAgentCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        MirrorProfileSettingsStore profileStore,
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver,
        ToolCapabilityProber capabilityProber)
        : this(relayHttpClient, identityStore, profileStore, agentRunner, credentialResolver, capabilityProber, new JoinCodeStore())
    {
    }

    [Option("-r|--relay", Description = "Relay base URL (persisted to the active profile; inherits existing config if omitted).")]
    public string? Relay { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID matching ^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$ (defaults to existing setting or sanitized hostname).")]
    public string? AgentId { get; set; }

    [Option("--label", Description = "Human-friendly device label stored in device.json when initializing identity.")]
    public string? Label { get; set; }

    [Option("--workdir", Description = "Default working directory persisted for mirror agent executions.")]
    public string? WorkDir { get; set; }

    [Option("--auth-mode", Description = "Caller authorization mode persisted to profile: auto (default), device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--tag", Description = "Capability/routing tags persisted for mirror agent (repeatable or comma-separated).")]
    public string[]? Tags { get; set; }

    [Option("--expose", Description = "Explicit tool names to probe and advertise in agent capabilities (repeatable or comma-separated).")]
    public string[]? ExposeTools { get; set; }

    [Option("--require-e2ee", Description = "Require Stage 3 end-to-end encryption (--e2ee) for interactive executions.")]
    public bool RequireE2ee { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--skip-probe", Description = "Skip probing GET /healthz on the relay.")]
    public bool SkipProbe { get; set; }

    [Option("--start", Description = "Start the mirror agent immediately after setup completes.")]
    public bool Start { get; set; }

    [Option("--policy-file", Description = "Optional JSON file configuring Stage 3 execution policy (used when --start is set).")]
    public string? PolicyFile { get; set; }

    [Option("--allow", Description = "Allowlist executable names when --start is set (repeatable or comma-separated).")]
    public string[]? AllowCommands { get; set; }

    [Option("--deny", Description = "Explicitly deny executable names when --start is set (repeatable or comma-separated).")]
    public string[]? DenyCommands { get; set; }

    [Option("--allow-cwd", Description = "Permitted working directory roots when --start is set (repeatable or comma-separated).")]
    public string[]? AllowCwds { get; set; }

    [Option("--no-shell", Description = "Disable remote --shell execution unconditionally when --start is set.")]
    public bool NoShell { get; set; }

    [Option("--allow-env", Description = "Permitted caller-supplied environment variable keys when --start is set (repeatable or comma-separated).")]
    public string[]? AllowEnvKeys { get; set; }

    [Option("--timeout", Description = "Relay /healthz probe timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    [Option("--no-join-code", Description = "Do not automatically issue a one-time join code for zero-approval client onboarding.")]
    public bool NoJoinCode { get; set; }

    [Option("--join-code-ttl", Description = "Lifetime in seconds for the generated one-time join code (30-3600, default: 300).")]
    public int JoinCodeTtlSeconds { get; set; } = MirrorProtocolConstants.JoinCodeDefaultTtlSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror setup agent", "--timeout");
        }

        if (JoinCodeTtlSeconds < MirrorProtocolConstants.JoinCodeMinTtlSeconds ||
            JoinCodeTtlSeconds > MirrorProtocolConstants.JoinCodeMaxTtlSeconds)
        {
            throw new CommandUsageException(
                $"--join-code-ttl must be between {MirrorProtocolConstants.JoinCodeMinTtlSeconds} and {MirrorProtocolConstants.JoinCodeMaxTtlSeconds} seconds.",
                "mirror setup agent",
                "--join-code-ttl");
        }

        var existingSettings = MirrorSettings.FromContext(context, _profileStore);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, existingSettings, "mirror setup agent");
        var normalizedRelayUrl = relayBaseUri.ToString().TrimEnd('/');

        var validatedAgentId = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror setup agent", "--agent-id")
            : !string.IsNullOrWhiteSpace(existingSettings.AgentId)
                ? AgentIdValidator.ValidateOrThrow(existingSettings.AgentId, "mirror setup agent", "--agent-id")
                : AgentIdValidator.ResolveDefaultFromHostname();

        string? explicitWorkDir = null;
        if (!string.IsNullOrWhiteSpace(WorkDir))
        {
            explicitWorkDir = Path.GetFullPath(WorkDir.Trim());
            if (!Directory.Exists(explicitWorkDir))
            {
                throw new CommandUsageException(
                    $"Working directory does not exist: '{explicitWorkDir}'.",
                    "mirror setup agent",
                    "--workdir");
            }
        }

        var rawAuthMode = !string.IsNullOrWhiteSpace(AuthMode) ? AuthMode : existingSettings.AuthMode;
        var parsedAuthMode = MirrorAuthModeParser.Parse(rawAuthMode, "mirror setup agent");
        var canonicalAuthMode = parsedAuthMode.ToString().ToLowerInvariant();

        var basePolicy = string.IsNullOrWhiteSpace(PolicyFile)
            ? AgentPolicyConfig.Unrestricted
            : AgentPolicyFileLoader.LoadFromFile(PolicyFile, "mirror setup agent");

        var explicitTags = MirrorSettings.NormalizeList(Tags ?? []);
        var explicitExpose = MirrorSettings.NormalizeList(ExposeTools ?? []);
        var effectiveTags = explicitTags.Count > 0 ? explicitTags : existingSettings.Tags;
        var effectiveExpose = explicitExpose.Count > 0 ? explicitExpose : existingSettings.ExposeTools;
        var effectiveRequireE2ee = RequireE2ee || existingSettings.RequireE2ee;
        var allowFallback = AllowCleartextFallback || existingSettings.AllowCleartextSecretFallback;

        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);
        var profilePath = MirrorProfileSettingsStore.GetProfileFilePath(context.Paths.DataDirectory, context.ActiveProfile);

        var persistedProfile = _profileStore.Update(
            context.Paths.DataDirectory,
            context.ActiveProfile,
            current => current with
            {
                RelayUrl = normalizedRelayUrl,
                AgentId = validatedAgentId,
                WorkDir = explicitWorkDir ?? current.WorkDir,
                Tags = explicitTags.Count > 0 ? explicitTags : current.Tags,
                ExposeTools = explicitExpose.Count > 0 ? explicitExpose : current.ExposeTools,
                RequireE2ee = RequireE2ee ? true : current.RequireE2ee,
                AuthMode = !string.IsNullOrWhiteSpace(AuthMode) ? canonicalAuthMode : current.AuthMode,
                AllowCleartextSecretFallback = AllowCleartextFallback ? true : current.AllowCleartextSecretFallback,
            });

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
            return EmitFailure(
                context,
                profileName,
                profilePath,
                normalizedRelayUrl,
                validatedAgentId,
                "secret_store_error",
                $"{ex.Message}{hint}",
                ExitCodes.RuntimeError);
        }

        var identity = initResult.Identity;
        var privateKeySeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (string.IsNullOrEmpty(privateKeySeed))
        {
            return EmitFailure(
                context,
                profileName,
                profilePath,
                normalizedRelayUrl,
                validatedAgentId,
                MirrorErrorCodes.InvalidDeviceAuth,
                "Local device private key is missing from ISecretStore. Run 'dotrack mirror device init --force'.",
                MirrorProtocolConstants.ExitCodeTransportError);
        }

        RelayHealthResponse? health = null;
        if (!SkipProbe)
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            try
            {
                health = await _relayHttpClient
                    .GetHealthAsync(relayBaseUri, probeCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ExitCodes.Cancelled;
            }
            catch (OperationCanceledException)
            {
                return EmitFailure(
                    context,
                    profileName,
                    profilePath,
                    normalizedRelayUrl,
                    validatedAgentId,
                    MirrorErrorCodes.RelayUnreachable,
                    $"Timed out after {TimeoutSeconds}s probing relay health at '{normalizedRelayUrl}/healthz'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
            catch (RelayRequestException ex)
            {
                return EmitFailure(
                    context,
                    profileName,
                    profilePath,
                    normalizedRelayUrl,
                    validatedAgentId,
                    ex.ErrorCode,
                    ex.Message,
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
        }

        JoinCodeCreateResult? joinCodeResult = null;
        if (!NoJoinCode)
        {
            joinCodeResult = _joinCodeStore.Create(
                context.Paths.DataDirectory,
                validatedAgentId,
                JoinCodeTtlSeconds,
                MirrorProtocolConstants.JoinCodeDefaultMaxUses,
                label: "setup-agent");
        }

        var nextClientCommand = joinCodeResult is not null
            ? $"dotrack mirror setup client -r {normalizedRelayUrl} -t {validatedAgentId} --join-code {joinCodeResult.DisplayCode}"
            : $"dotrack mirror setup client -r {normalizedRelayUrl} -t {validatedAgentId}";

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

        if (Start)
        {
            var effectiveWorkDir = explicitWorkDir
                ?? (!string.IsNullOrWhiteSpace(persistedProfile.WorkDir)
                    ? Path.GetFullPath(persistedProfile.WorkDir.Trim())
                    : Environment.CurrentDirectory);

            if (!Directory.Exists(effectiveWorkDir))
            {
                throw new CommandUsageException(
                    $"Working directory does not exist: '{effectiveWorkDir}'.",
                    "mirror setup agent",
                    "--workdir");
            }

            var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, validatedAgentId);
            if (parsedAuthMode == MirrorAuthMode.Token && !callerToken.HasValue)
            {
                throw new CommandUsageException(
                    $"Caller token is required by default (fail-closed) in --auth-mode token for '{validatedAgentId}'. Store one with 'dotrack mirror auth set caller-token --agent-id {validatedAgentId} --token-stdin' or set {MirrorSecretKeys.EnvCallerToken}.",
                    "mirror setup agent",
                    "--auth-mode");
            }

            var mergedPolicy = AgentPolicyFileLoader.MergeCliOverrides(
                basePolicy,
                allowCommands: NormalizeOrNull(AllowCommands),
                denyCommands: NormalizeOrNull(DenyCommands),
                allowCwds: NormalizeOrNull(AllowCwds),
                allowShell: NoShell ? false : null,
                allowEnvKeys: NormalizeOrNull(AllowEnvKeys),
                exposeTools: effectiveExpose.Count > 0 ? effectiveExpose : null,
                requireE2ee: effectiveRequireE2ee ? true : null);

            var capabilities = _capabilityProber.BuildCapabilities(mergedPolicy);

            context.Output.WriteDiagnostic($"Configured mirror agent '{validatedAgentId}' (profile '{profileName}', device '{identity.DeviceId}', fingerprint '{identity.Fingerprint}').");
            if (joinCodeResult is not null)
            {
                context.Output.WriteDiagnostic($"One-time join code: {joinCodeResult.DisplayCode} (expires {joinCodeResult.Record.ExpiresAt}, single-use)");
            }

            context.Output.WriteDiagnostic($"Run on client host: {nextClientCommand}");
            context.Output.Flush();

            var runnerOptions = new AgentRunnerOptions
            {
                RelayBaseUri = relayBaseUri,
                AgentId = validatedAgentId,
                AgentDeviceId = identity.DeviceId,
                AgentPublicKey = identity.PublicKey,
                AgentFingerprint = identity.Fingerprint,
                AgentPrivateKeySeed = privateKeySeed,
                WorkDir = effectiveWorkDir,
                ExpectedCallerToken = parsedAuthMode == MirrorAuthMode.Device ? null : callerToken.Value,
                AllowNoCallerToken = false,
                AuthMode = parsedAuthMode,
                AgentVersion = MirrorProtocolConstants.DefaultRelayVersion,
                DataDirectory = context.Paths.DataDirectory,
                Tags = effectiveTags.Count > 0 ? effectiveTags : null,
                Policy = mergedPolicy,
                Capabilities = capabilities,
            };

            return await _agentRunner
                .RunAsync(runnerOptions, context.Output.StandardError, cancellationToken)
                .ConfigureAwait(false);
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Ok = true,
                TransportOk = true,
                Role = "agent",
                Profile = profileName,
                ProfilePath = profilePath,
                RelayUrl = normalizedRelayUrl,
                AgentId = validatedAgentId,
                identity.DeviceId,
                identity.PublicKey,
                identity.Fingerprint,
                DeviceCreated = initResult.Created,
                AuthMode = canonicalAuthMode,
                RequireE2ee = effectiveRequireE2ee,
                persistedProfile.WorkDir,
                Tags = effectiveTags,
                ExposeTools = effectiveExpose,
                RelayReachable = !SkipProbe,
                ProbeSkipped = SkipProbe,
                RelayStatus = health?.Status,
                RelayVersion = health?.Version,
                JoinCode = joinCodeResult?.DisplayCode,
                JoinCodeExpiresAt = joinCodeResult?.Record.ExpiresAt,
                Warnings = configWarnings,
                NextClientCommand = nextClientCommand,
                NextStartCommand = "dotrack mirror agent",
            });
        }
        else
        {
            context.Output.WriteResultLine($"Mirror agent profile '{profileName}' configured.");
            context.Output.WriteResultLine($"  Relay       : {normalizedRelayUrl}");
            context.Output.WriteResultLine($"  Agent ID    : {validatedAgentId}");
            context.Output.WriteResultLine($"  Device ID   : {identity.DeviceId} ({(initResult.Created ? "created" : "existing")})");
            context.Output.WriteResultLine($"  Public Key  : {identity.PublicKey}");
            context.Output.WriteResultLine($"  Fingerprint : {identity.Fingerprint}");
            context.Output.WriteResultLine($"  Auth Mode   : {canonicalAuthMode}");
            context.Output.WriteResultLine($"  Require E2EE: {effectiveRequireE2ee.ToString().ToLowerInvariant()}");
            context.Output.WriteResultLine(
                SkipProbe
                    ? "  Relay Health: skipped (--skip-probe)"
                    : $"  Relay Health: {health?.Status ?? "ok"} (version={health?.Version ?? "unknown"}, mode={health?.Mode ?? "unknown"})");
            if (joinCodeResult is not null)
            {
                context.Output.WriteResultLine($"  Join Code   : {joinCodeResult.DisplayCode} (expires {joinCodeResult.Record.ExpiresAt}, single-use)");
            }

            context.Output.WriteResultLine($"  Profile File: {profilePath}");
            if (configWarnings.Count > 0)
            {
                context.Output.WriteResultLine("Warnings:");
                foreach (var warning in configWarnings)
                {
                    context.Output.WriteResultLine($"  - {warning}");
                }
            }

            context.Output.WriteResultLine("Next steps:");
            context.Output.WriteResultLine("  1. Start agent on this host : dotrack mirror agent");
            context.Output.WriteResultLine($"  2. Setup client on B host   : {nextClientCommand}");
        }

        return ExitCodes.Success;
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

    private static int EmitFailure(
        ICommandContext context,
        string profileName,
        string profilePath,
        string relayUrl,
        string agentId,
        string errorCode,
        string message,
        int exitCode)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Ok = false,
                TransportOk = false,
                Role = "agent",
                Profile = profileName,
                ProfilePath = profilePath,
                RelayUrl = relayUrl,
                AgentId = agentId,
                RelayReachable = false,
                ErrorCode = errorCode,
                Message = message,
            });
        }

        return exitCode;
    }
}

/// <summary>
/// Configures the active profile for a mirror client host in a single command:
/// persists profile settings, initializes Ed25519 identity, optionally stores a relay API token via stdin,
/// probes relay health, pairs and pins the target agent public key, and runs an end-to-end <c>PING</c> probe.
/// </summary>
[Command("client", Description = "Configure this host as a mirror client, pair with a target agent, and verify connectivity.")]
public sealed class MirrorSetupClientCommand : CommandBase<MirrorSetupCommand>
{
    private readonly IRelayHttpClient _relayHttpClient;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorPairingService _pairingService;
    private readonly MirrorPingService _pingService;
    private readonly IEnvironmentVariableProvider _envProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorSetupClientCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorSetupClientCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore,
        MirrorProfileSettingsStore profileStore,
        MirrorPairingService pairingService,
        MirrorPingService pingService,
        IEnvironmentVariableProvider envProvider)
    {
        _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _pairingService = pairingService ?? throw new ArgumentNullException(nameof(pairingService));
        _pingService = pingService ?? throw new ArgumentNullException(nameof(pingService));
        _envProvider = envProvider ?? throw new ArgumentNullException(nameof(envProvider));
    }

    /// <summary>
    /// Compatibility constructor using the system environment variable provider.
    /// </summary>
    public MirrorSetupClientCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore,
        MirrorProfileSettingsStore profileStore,
        MirrorPairingService pairingService,
        MirrorPingService pingService)
        : this(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, new SystemEnvironmentVariableProvider())
    {
    }

    [Option("-r|--relay", Description = "Relay base URL (persisted to the active profile; inherits existing config if omitted).")]
    public string? Relay { get; set; }

    [Option("-t|--target", Description = "Default target agent ID (persisted to profile; paired automatically unless --no-pair).")]
    public string? Target { get; set; }

    [Option("--label", Description = "Human-friendly label identifying this client device.")]
    public string? Label { get; set; }

    [Option("--e2ee", Description = "Enable default end-to-end encryption (defaultE2ee=true) for mirror exec.")]
    public bool E2ee { get; set; }

    [Option("--no-e2ee", Description = "Disable default end-to-end encryption (defaultE2ee=false) for mirror exec.")]
    public bool NoE2ee { get; set; }

    [Option("--api-token-stdin", Description = "Read relay-api-token from standard input and persist it in ISecretStore (never in profile JSON).")]
    public bool ApiTokenStdin { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--skip-probe", Description = "Skip probing relay /healthz and end-to-end PING.")]
    public bool SkipProbe { get; set; }

    [Option("--no-pair", Description = "Skip automatic device pairing even when a target agent is specified.")]
    public bool NoPair { get; set; }

    [Option("--force-pair", Description = "Re-run pairing even when the target is already paired.")]
    public bool ForcePair { get; set; }

    [Option("--join-code", Description = "One-time join code issued by the target agent (XXXX-XXXX, or '-' to read from stdin; also reads DOTRACK_MIRROR_JOIN_CODE).")]
    public string? JoinCode { get; set; }

    [Option("--timeout", Description = "Maximum seconds for pairing and probe operations (default: 120).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.PairingDefaultTtlSeconds;

    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror setup client", "--timeout");
        }

        if (E2ee && NoE2ee)
        {
            throw new CommandUsageException(
                "--e2ee and --no-e2ee cannot be used together.",
                "mirror setup client",
                "--no-e2ee");
        }

        if (NoPair && ForcePair)
        {
            throw new CommandUsageException(
                "--no-pair and --force-pair cannot be used together.",
                "mirror setup client",
                "--force-pair");
        }

        if (NoPair && JoinCode is not null)
        {
            throw new CommandUsageException(
                "--join-code and --no-pair cannot be used together.",
                "mirror setup client",
                "--join-code");
        }

        if (ApiTokenStdin && string.Equals(JoinCode?.Trim(), "-", StringComparison.Ordinal))
        {
            throw new CommandUsageException(
                "--api-token-stdin and '--join-code -' cannot both read from standard input.",
                "mirror setup client",
                "--join-code");
        }

        var normalizedJoinCode = NoPair
            ? null
            : await MirrorPairingService
                .ResolveJoinCodeAsync(JoinCode, _envProvider, context, "mirror setup client", cancellationToken)
                .ConfigureAwait(false);

        var existingSettings = MirrorSettings.FromContext(context, _profileStore);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, existingSettings, "mirror setup client");
        var normalizedRelayUrl = relayBaseUri.ToString().TrimEnd('/');

        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : existingSettings.DefaultTarget;
        var targetAgentId = !string.IsNullOrWhiteSpace(rawTarget)
            ? AgentIdValidator.ValidateOrThrow(rawTarget, "mirror setup client", "--target")
            : null;

        // Default to defaultE2ee=true unless --no-e2ee was explicitly requested.
        var defaultE2ee = !NoE2ee;
        var allowFallback = AllowCleartextFallback || existingSettings.AllowCleartextSecretFallback;
        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);
        var profilePath = MirrorProfileSettingsStore.GetProfileFilePath(context.Paths.DataDirectory, context.ActiveProfile);

        string? apiTokenFromStdin = null;
        if (ApiTokenStdin)
        {
            apiTokenFromStdin = await context.Streams.StandardInput
                .ReadToEndAsync(cancellationToken)
                .ConfigureAwait(false);
            apiTokenFromStdin = apiTokenFromStdin.TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(apiTokenFromStdin))
            {
                throw new CommandUsageException(
                    "Relay API token from --api-token-stdin cannot be empty or whitespace.",
                    "mirror setup client",
                    "--api-token-stdin");
            }
        }

        _profileStore.Update(
            context.Paths.DataDirectory,
            context.ActiveProfile,
            current => current with
            {
                RelayUrl = normalizedRelayUrl,
                DefaultTarget = targetAgentId ?? current.DefaultTarget,
                DefaultE2ee = defaultE2ee,
                AllowCleartextSecretFallback = AllowCleartextFallback ? true : current.AllowCleartextSecretFallback,
            });

        if (apiTokenFromStdin is not null)
        {
            try
            {
                context.Secrets.SetSecret(
                    MirrorProtocolConstants.SecretStoreScope,
                    MirrorSecretKeys.DefaultRelayApiTokenKey,
                    apiTokenFromStdin,
                    new SecretStoreOptions { AllowClearTextFallback = allowFallback });
            }
            catch (SecretStoreException ex)
            {
                var hint = allowFallback
                    ? string.Empty
                    : " Pass --allow-cleartext-fallback or set mirror:allowCleartextSecretFallback=true on headless Unix hosts without a keyring.";
                return EmitFailure(
                    context,
                    profileName,
                    profilePath,
                    normalizedRelayUrl,
                    targetAgentId,
                    defaultE2ee,
                    paired: false,
                    alreadyPaired: false,
                    pingOk: false,
                    "secret_store_error",
                    $"{ex.Message}{hint}",
                    ExitCodes.RuntimeError);
            }
        }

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
            return EmitFailure(
                context,
                profileName,
                profilePath,
                normalizedRelayUrl,
                targetAgentId,
                defaultE2ee,
                paired: false,
                alreadyPaired: false,
                pingOk: false,
                "secret_store_error",
                $"{ex.Message}{hint}",
                ExitCodes.RuntimeError);
        }

        var identity = initResult.Identity;

        RelayHealthResponse? health = null;
        if (!SkipProbe)
        {
            var probeSeconds = Math.Min(TimeoutSeconds, MirrorProtocolConstants.HeartbeatTimeoutSeconds);
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(probeSeconds));
            try
            {
                health = await _relayHttpClient
                    .GetHealthAsync(relayBaseUri, probeCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ExitCodes.Cancelled;
            }
            catch (OperationCanceledException)
            {
                return EmitFailure(
                    context,
                    profileName,
                    profilePath,
                    normalizedRelayUrl,
                    targetAgentId,
                    defaultE2ee,
                    paired: false,
                    alreadyPaired: false,
                    pingOk: false,
                    MirrorErrorCodes.RelayUnreachable,
                    $"Timed out after {probeSeconds}s probing relay health at '{normalizedRelayUrl}/healthz'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
            catch (RelayRequestException ex)
            {
                return EmitFailure(
                    context,
                    profileName,
                    profilePath,
                    normalizedRelayUrl,
                    targetAgentId,
                    defaultE2ee,
                    paired: false,
                    alreadyPaired: false,
                    pingOk: false,
                    ex.ErrorCode,
                    ex.Message,
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
        }

        var paired = false;
        var alreadyPaired = false;
        string? grantId = null;
        string? agentDeviceId = null;
        string? agentPublicKey = null;
        string? agentFingerprint = null;

        if (targetAgentId is not null)
        {
            var existingPair = _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId);
            var isMatchingPair = existingPair is not null
                && string.Equals(existingPair.RelayUrl?.TrimEnd('/'), normalizedRelayUrl, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existingPair.ClientDeviceId, identity.DeviceId, StringComparison.Ordinal);

            if (NoPair)
            {
                if (isMatchingPair)
                {
                    alreadyPaired = true;
                    grantId = existingPair!.GrantId;
                    agentDeviceId = existingPair.AgentDeviceId;
                    agentPublicKey = existingPair.AgentPublicKey;
                    agentFingerprint = existingPair.AgentFingerprint;
                }
            }
            else if (isMatchingPair && !ForcePair)
            {
                alreadyPaired = true;
                grantId = existingPair!.GrantId;
                agentDeviceId = existingPair.AgentDeviceId;
                agentPublicKey = existingPair.AgentPublicKey;
                agentFingerprint = existingPair.AgentFingerprint;
            }
            else
            {
                var pairOutcome = await _pairingService
                    .PairAsync(
                        new MirrorPairingRequest
                        {
                            RelayBaseUri = relayBaseUri,
                            TargetAgentId = targetAgentId,
                            Label = Label,
                            TimeoutSeconds = TimeoutSeconds,
                            AllowCleartextFallback = allowFallback,
                            PollInterval = PollInterval,
                            ExistingIdentity = identity,
                            NormalizedJoinCode = normalizedJoinCode,
                        },
                        context,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!pairOutcome.Ok)
                {
                    return EmitFailure(
                        context,
                        profileName,
                        profilePath,
                        normalizedRelayUrl,
                        targetAgentId,
                        defaultE2ee,
                        paired: false,
                        alreadyPaired: false,
                        pingOk: false,
                        pairOutcome.ErrorCode ?? MirrorErrorCodes.InternalError,
                        pairOutcome.Message ?? "Pairing failed.",
                        pairOutcome.ExitCode);
                }

                paired = true;
                grantId = pairOutcome.GrantId;
                agentDeviceId = pairOutcome.AgentDeviceId;
                agentPublicKey = pairOutcome.AgentPublicKey;
                agentFingerprint = pairOutcome.AgentFingerprint;
            }
        }

        var pingOk = false;
        var pingSkipped = SkipProbe || targetAgentId is null || NoPair;
        MirrorPingOutcome? pingOutcome = null;

        if (!pingSkipped && targetAgentId is not null)
        {
            var pingSeconds = Math.Min(TimeoutSeconds, MirrorProtocolConstants.HeartbeatTimeoutSeconds);
            pingOutcome = await _pingService
                .ProbeAsync(relayBaseUri, targetAgentId, pingSeconds, cancellationToken)
                .ConfigureAwait(false);

            if (pingOutcome.ExitCode == ExitCodes.Cancelled)
            {
                return ExitCodes.Cancelled;
            }

            if (!pingOutcome.TransportOk)
            {
                return EmitFailure(
                    context,
                    profileName,
                    profilePath,
                    normalizedRelayUrl,
                    targetAgentId,
                    defaultE2ee,
                    paired,
                    alreadyPaired,
                    pingOk: false,
                    pingOutcome.ErrorCode ?? MirrorErrorCodes.InternalError,
                    pingOutcome.Message ?? "End-to-end PING probe failed.",
                    pingOutcome.ExitCode);
            }

            pingOk = true;
        }

        const string nextExecCommand = "dotrack mirror exec -- <cmd>";

        var configWarnings = MirrorSetupConfigShadowDetector.DetectOverrides(
            context,
            profileName,
            savedRelayUrl: normalizedRelayUrl,
            savedDefaultTarget: targetAgentId,
            savedAgentId: null);

        foreach (var warning in configWarnings)
        {
            context.Output.WriteDiagnostic($"[mirror:config_shadowed] {warning}");
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Ok = true,
                TransportOk = true,
                Role = "client",
                Profile = profileName,
                ProfilePath = profilePath,
                RelayUrl = normalizedRelayUrl,
                DefaultTarget = targetAgentId,
                identity.DeviceId,
                identity.PublicKey,
                identity.Fingerprint,
                DeviceCreated = initResult.Created,
                DefaultE2ee = defaultE2ee,
                ApiTokenStored = ApiTokenStdin,
                RelayReachable = !SkipProbe,
                ProbeSkipped = SkipProbe,
                RelayStatus = health?.Status,
                RelayVersion = health?.Version,
                Paired = paired,
                AlreadyPaired = alreadyPaired,
                GrantId = grantId,
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentPublicKey,
                AgentFingerprint = agentFingerprint,
                PingOk = pingOk,
                PingSkipped = pingSkipped,
                EndToEndRttMs = pingOutcome?.EndToEndRttMs,
                RelayRttMs = pingOutcome?.RelayRttMs,
                Warnings = configWarnings,
                NextExecCommand = nextExecCommand,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Mirror client profile '{profileName}' configured.");
            context.Output.WriteResultLine($"  Relay       : {normalizedRelayUrl}");
            context.Output.WriteResultLine($"  Target      : {targetAgentId ?? "(not set)"}");
            context.Output.WriteResultLine($"  Device ID   : {identity.DeviceId} ({(initResult.Created ? "created" : "existing")})");
            context.Output.WriteResultLine($"  Fingerprint : {identity.Fingerprint}");
            context.Output.WriteResultLine($"  Default E2EE: {defaultE2ee.ToString().ToLowerInvariant()}");
            if (ApiTokenStdin)
            {
                context.Output.WriteResultLine("  API Token   : stored in ISecretStore (relay-api-token)");
            }

            if (targetAgentId is not null)
            {
                var pairSummary = paired
                    ? $"paired (grant={grantId}, agentFingerprint={agentFingerprint ?? "none"})"
                    : alreadyPaired
                        ? $"already paired (grant={grantId}, agentFingerprint={agentFingerprint ?? "none"})"
                        : "skipped (--no-pair)";
                context.Output.WriteResultLine($"  Pairing     : {pairSummary}");
                context.Output.WriteResultLine(
                    pingSkipped
                        ? "  End-to-End  : skipped"
                        : $"  End-to-End  : pong ok (rtt={pingOutcome!.EndToEndRttMs}ms, relayRtt={pingOutcome.RelayRttMs}ms)");
            }

            context.Output.WriteResultLine($"  Profile File: {profilePath}");
            if (configWarnings.Count > 0)
            {
                context.Output.WriteResultLine("Warnings:");
                foreach (var warning in configWarnings)
                {
                    context.Output.WriteResultLine($"  - {warning}");
                }
            }

            context.Output.WriteResultLine($"Next step: {nextExecCommand}");
        }

        return ExitCodes.Success;
    }

    private static int EmitFailure(
        ICommandContext context,
        string profileName,
        string profilePath,
        string relayUrl,
        string? targetAgentId,
        bool defaultE2ee,
        bool paired,
        bool alreadyPaired,
        bool pingOk,
        string errorCode,
        string message,
        int exitCode)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Ok = false,
                TransportOk = false,
                Role = "client",
                Profile = profileName,
                ProfilePath = profilePath,
                RelayUrl = relayUrl,
                DefaultTarget = targetAgentId,
                DefaultE2ee = defaultE2ee,
                Paired = paired,
                AlreadyPaired = alreadyPaired,
                PingOk = pingOk,
                ErrorCode = errorCode,
                Message = message,
            });
        }

        return exitCode;
    }
}

internal static class MirrorSetupConfigShadowDetector
{
    public static IReadOnlyList<string> DetectOverrides(
        ICommandContext context,
        string profileName,
        string? savedRelayUrl,
        string? savedDefaultTarget,
        string? savedAgentId)
    {
        ArgumentNullException.ThrowIfNull(context);
        var warnings = new List<string>();

        CheckEnvironmentOverride(
            context,
            MirrorConfigurationKeys.RelayUrl,
            savedRelayUrl,
            profileName,
            normalizeUrl: true,
            warnings);
        CheckEnvironmentOverride(
            context,
            MirrorConfigurationKeys.DefaultTarget,
            savedDefaultTarget,
            profileName,
            normalizeUrl: false,
            warnings);
        CheckEnvironmentOverride(
            context,
            MirrorConfigurationKeys.AgentId,
            savedAgentId,
            profileName,
            normalizeUrl: false,
            warnings);

        return warnings;
    }

    private static void CheckEnvironmentOverride(
        ICommandContext context,
        string key,
        string? savedValue,
        string profileName,
        bool normalizeUrl,
        List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(savedValue))
        {
            return;
        }

        var envRaw = MirrorSettings.TryGetEnvironmentOverride(context, key);
        if (string.IsNullOrWhiteSpace(envRaw))
        {
            return;
        }

        var envTrimmed = normalizeUrl ? envRaw.Trim().TrimEnd('/') : envRaw.Trim();
        var savedTrimmed = normalizeUrl ? savedValue.Trim().TrimEnd('/') : savedValue.Trim();
        var comparison = normalizeUrl ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!string.Equals(envTrimmed, savedTrimmed, comparison))
        {
            var envName = MirrorSettings.GetEnvironmentVariableName(key);
            warnings.Add(
                $"Environment variable '{envName}' ('{envTrimmed}') overrides profile '{profileName}' value ('{savedTrimmed}'). Unset '{envName}' so zero-argument commands use '{savedTrimmed}'.");
        }
    }
}

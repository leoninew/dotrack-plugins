using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Connects outbound to <c>mirror-relay</c> (<c>/tunnel/v1</c>) using the host's unified Ed25519 device identity
/// and executes authorized remote CLI commands.
/// </summary>
[Command("agent", Description = "Run a mirror agent connected outbound to mirror-relay to serve remote CLI executions.")]
public sealed class MirrorAgentCommand : CommandBase<MirrorRootCommand>
{
    private readonly MirrorAgentRunner _agentRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly DeviceIdentityStore _identityStore;
    private readonly ToolCapabilityProber _capabilityProber;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorAgentCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorAgentCommand(
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        ToolCapabilityProber capabilityProber)
    {
        _agentRunner = agentRunner ?? throw new ArgumentNullException(nameof(agentRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _capabilityProber = capabilityProber ?? throw new ArgumentNullException(nameof(capabilityProber));
    }

    /// <summary>
    /// Convenience constructor using default device store and capability prober.
    /// </summary>
    public MirrorAgentCommand(
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver)
        : this(agentRunner, credentialResolver, new DeviceIdentityStore(), new ToolCapabilityProber())
    {
    }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent identifier matching ^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$ (defaults to sanitized hostname).")]
    public string? AgentId { get; set; }

    [Option("--workdir", Description = "Default working directory for executed commands (defaults to current directory).")]
    public string? WorkDir { get; set; }

    [Option("--max-concurrent", Description = "Maximum concurrent command executions permitted (default: 8).")]
    public int MaxConcurrent { get; set; } = 8;

    [Option("--max-timeout", Description = "Maximum allowed command timeout in seconds (default: 3600).")]
    public int MaxTimeoutSeconds { get; set; } = 3600;

    [Option("--reconnect-min-ms", Description = "Initial reconnect backoff in milliseconds (default: 500).")]
    public int ReconnectMinMs { get; set; } = 500;

    [Option("--reconnect-max-ms", Description = "Maximum reconnect backoff in milliseconds (default: 30000).")]
    public int ReconnectMaxMs { get; set; } = 30000;

    [Option("--auth-mode", Description = "Caller authorization mode: auto (default), device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--allow-no-caller-token", Description = "Explicitly allow anonymous remote executions without callerToken or device auth (forbidden in --auth-mode device).")]
    public bool AllowNoCallerToken { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring when initializing device identity.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--policy-file", Description = "Optional JSON file configuring Stage 3 execution policy (allowedCommands, deniedCommands, allowedCwds, devicePolicies).")]
    public string? PolicyFile { get; set; }

    [Option("--allow", Description = "Allowlist executable names (repeatable or comma-separated; enables strict allowlist mode).")]
    public string[]? AllowCommands { get; set; }

    [Option("--deny", Description = "Explicitly deny executable names (repeatable or comma-separated; overrides --allow).")]
    public string[]? DenyCommands { get; set; }

    [Option("--allow-cwd", Description = "Permitted working directory roots (repeatable or comma-separated).")]
    public string[]? AllowCwds { get; set; }

    [Option("--no-shell", Description = "Disable remote --shell execution unconditionally.")]
    public bool NoShell { get; set; }

    [Option("--allow-env", Description = "Permitted caller-supplied environment variable keys (repeatable or comma-separated).")]
    public string[]? AllowEnvKeys { get; set; }

    [Option("--require-e2ee", Description = "Require Stage 3 end-to-end encryption (--e2ee) for all interactive executions.")]
    public bool RequireE2ee { get; set; }

    [Option("--tag", Description = "Capability/routing tags advertised to the relay (repeatable or comma-separated).")]
    public string[]? Tags { get; set; }

    [Option("--expose", Description = "Explicit tool names to probe on PATH and advertise in agent capabilities (repeatable or comma-separated).")]
    public string[]? ExposeTools { get; set; }

    [Option("--events-json", Description = "Emit single-line NDJSON lifecycle events (schemaVersion: 1) to stderr.")]
    public bool EventsJson { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromContext(context);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror agent");
        var validatedAgentId = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror agent", "--agent-id")
            : !string.IsNullOrWhiteSpace(settings.AgentId)
                ? AgentIdValidator.ValidateOrThrow(settings.AgentId, "mirror agent", "--agent-id")
                : AgentIdValidator.ResolveDefaultFromHostname();

        if (MaxConcurrent <= 0)
        {
            throw new CommandUsageException("--max-concurrent must be a positive integer.", "mirror agent", "--max-concurrent");
        }

        if (MaxTimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--max-timeout must be a positive integer.", "mirror agent", "--max-timeout");
        }

        if (ReconnectMinMs <= 0)
        {
            throw new CommandUsageException("--reconnect-min-ms must be a positive integer.", "mirror agent", "--reconnect-min-ms");
        }

        if (ReconnectMaxMs < ReconnectMinMs)
        {
            throw new CommandUsageException("--reconnect-max-ms must be greater than or equal to --reconnect-min-ms.", "mirror agent", "--reconnect-max-ms");
        }

        var resolvedWorkDir = !string.IsNullOrWhiteSpace(WorkDir)
            ? Path.GetFullPath(WorkDir.Trim())
            : !string.IsNullOrWhiteSpace(settings.WorkDir)
                ? Path.GetFullPath(settings.WorkDir.Trim())
                : Environment.CurrentDirectory;

        if (!Directory.Exists(resolvedWorkDir))
        {
            throw new CommandUsageException($"Working directory does not exist: '{resolvedWorkDir}'.", "mirror agent", "--workdir");
        }

        var effectiveAuthModeRaw = !string.IsNullOrWhiteSpace(AuthMode) ? AuthMode : settings.AuthMode;
        var authMode = MirrorAuthModeParser.Parse(effectiveAuthModeRaw, "mirror agent");

        if (authMode == MirrorAuthMode.Device && AllowNoCallerToken)
        {
            throw new CommandUsageException(
                "--allow-no-caller-token cannot be combined with --auth-mode device.",
                "mirror agent",
                "--allow-no-caller-token");
        }

        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, validatedAgentId);
        if (authMode == MirrorAuthMode.Token && !AllowNoCallerToken && !callerToken.HasValue)
        {
            throw new CommandUsageException(
                $"Caller token is required by default (fail-closed) in --auth-mode token for '{validatedAgentId}'. Store one with 'dotrack mirror auth set caller-token --agent-id {validatedAgentId} --token-stdin', set {MirrorSecretKeys.EnvCallerToken}, or pass --allow-no-caller-token explicitly.",
                "mirror agent",
                "--allow-no-caller-token");
        }

        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;
        DeviceInitResult initResult;
        try
        {
            initResult = _identityStore.EnsureInitialized(
                context.Paths.DataDirectory,
                context.Secrets,
                new DeviceInitOptions
                {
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

        var agentIdentity = initResult.Identity;
        var agentPrivateKeySeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (string.IsNullOrEmpty(agentPrivateKeySeed))
        {
            context.Output.WriteError(
                $"[mirror:{MirrorErrorCodes.InvalidDeviceAuth}] Local device private key is missing from ISecretStore. Run 'dotrack mirror device init --force'.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }

        var basePolicy = string.IsNullOrWhiteSpace(PolicyFile)
            ? AgentPolicyConfig.Unrestricted
            : AgentPolicyFileLoader.LoadFromFile(PolicyFile, "mirror agent");

        var effectiveExposeTools = SplitMultiValues(ExposeTools) ?? (settings.ExposeTools.Count > 0 ? settings.ExposeTools : null);
        var effectiveRequireE2ee = RequireE2ee || settings.RequireE2ee;

        var mergedPolicy = AgentPolicyFileLoader.MergeCliOverrides(
            basePolicy,
            allowCommands: SplitMultiValues(AllowCommands),
            denyCommands: SplitMultiValues(DenyCommands),
            allowCwds: SplitMultiValues(AllowCwds),
            allowShell: NoShell ? false : null,
            allowEnvKeys: SplitMultiValues(AllowEnvKeys),
            exposeTools: effectiveExposeTools,
            requireE2ee: effectiveRequireE2ee ? true : null);

        var normalizedTags = SplitMultiValues(Tags) ?? (settings.Tags.Count > 0 ? settings.Tags : null);
        var capabilities = _capabilityProber.BuildCapabilities(mergedPolicy);

        var runnerOptions = new AgentRunnerOptions
        {
            RelayBaseUri = relayBaseUri,
            AgentId = validatedAgentId,
            AgentDeviceId = agentIdentity.DeviceId,
            AgentPublicKey = agentIdentity.PublicKey,
            AgentFingerprint = agentIdentity.Fingerprint,
            AgentPrivateKeySeed = agentPrivateKeySeed,
            WorkDir = resolvedWorkDir,
            ExpectedCallerToken = authMode == MirrorAuthMode.Device ? null : callerToken.Value,
            AllowNoCallerToken = AllowNoCallerToken,
            AuthMode = authMode,
            MaxConcurrent = MaxConcurrent,
            MaxTimeoutSeconds = MaxTimeoutSeconds,
            ReconnectMinMs = ReconnectMinMs,
            ReconnectMaxMs = ReconnectMaxMs,
            AgentVersion = MirrorProtocolConstants.DefaultRelayVersion,
            DataDirectory = context.Paths.DataDirectory,
            Tags = normalizedTags,
            Policy = mergedPolicy,
            Capabilities = capabilities,
            EventSink = EventsJson ? new NdjsonMirrorEventSink(context.Output.StandardError) : NullMirrorEventSink.Instance,
        };

        return await _agentRunner
            .RunAsync(runnerOptions, context.Output.StandardError, cancellationToken)
            .ConfigureAwait(false);
    }

    private static IReadOnlyList<string>? SplitMultiValues(string[]? rawValues)
    {
        if (rawValues is null || rawValues.Length == 0)
        {
            return null;
        }

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    list.Add(trimmed);
                }
            }
        }

        return list.Count == 0 ? null : list;
    }
}

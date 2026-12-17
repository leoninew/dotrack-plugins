using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Agent;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Policy;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Connects outbound to <c>mirror-relay</c> (<c>/tunnel/v1</c>) and executes authorized remote CLI commands.
/// </summary>
[Command("agent", Description = "Run a mirror agent connected outbound to mirror-relay to serve remote CLI executions.")]
public sealed class MirrorAgentCommand : CommandBase<MirrorRootCommand>
{
    private readonly MirrorAgentRunner _agentRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly ToolCapabilityProber _capabilityProber;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorAgentCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorAgentCommand(
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver,
        ToolCapabilityProber capabilityProber)
    {
        _agentRunner = agentRunner ?? throw new ArgumentNullException(nameof(agentRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _capabilityProber = capabilityProber ?? throw new ArgumentNullException(nameof(capabilityProber));
    }

    /// <summary>
    /// Convenience constructor using the default <see cref="ToolCapabilityProber"/>.
    /// </summary>
    public MirrorAgentCommand(
        MirrorAgentRunner agentRunner,
        MirrorCredentialResolver credentialResolver)
        : this(agentRunner, credentialResolver, new ToolCapabilityProber())
    {
    }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("-a|--agent-id", Description = "Unique agent identifier matching ^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$.", Required = true)]
    public string AgentId { get; set; } = string.Empty;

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

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror agent");
        var validatedAgentId = AgentIdValidator.ValidateOrThrow(AgentId, "mirror agent", "--agent-id");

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

        var resolvedWorkDir = string.IsNullOrWhiteSpace(WorkDir)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(WorkDir.Trim());

        if (!Directory.Exists(resolvedWorkDir))
        {
            throw new CommandUsageException($"Working directory does not exist: '{resolvedWorkDir}'.", "mirror agent", "--workdir");
        }

        var authMode = MirrorAuthModeParser.Parse(AuthMode, "mirror agent");

        if (authMode == MirrorAuthMode.Device && AllowNoCallerToken)
        {
            throw new CommandUsageException(
                "--allow-no-caller-token cannot be combined with --auth-mode device.",
                "mirror agent",
                "--allow-no-caller-token");
        }

        var agentSecret = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.AgentSecret, validatedAgentId);
        if (!agentSecret.HasValue)
        {
            throw new CommandUsageException(
                $"Agent secret is required for '{validatedAgentId}'. Store one with 'dotrack mirror auth set agent-secret --agent-id {validatedAgentId} --token-stdin' or set {MirrorSecretKeys.EnvAgentSecret}.",
                "mirror agent");
        }

        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, validatedAgentId);
        if (authMode == MirrorAuthMode.Token && !AllowNoCallerToken && !callerToken.HasValue)
        {
            throw new CommandUsageException(
                $"Caller token is required by default (fail-closed) in --auth-mode token for '{validatedAgentId}'. Store one with 'dotrack mirror auth set caller-token --agent-id {validatedAgentId} --token-stdin', set {MirrorSecretKeys.EnvCallerToken}, or pass --allow-no-caller-token explicitly.",
                "mirror agent",
                "--allow-no-caller-token");
        }

        var basePolicy = string.IsNullOrWhiteSpace(PolicyFile)
            ? AgentPolicyConfig.Unrestricted
            : AgentPolicyFileLoader.LoadFromFile(PolicyFile, "mirror agent");

        var mergedPolicy = AgentPolicyFileLoader.MergeCliOverrides(
            basePolicy,
            allowCommands: SplitMultiValues(AllowCommands),
            denyCommands: SplitMultiValues(DenyCommands),
            allowCwds: SplitMultiValues(AllowCwds),
            allowShell: NoShell ? false : null,
            allowEnvKeys: SplitMultiValues(AllowEnvKeys),
            exposeTools: SplitMultiValues(ExposeTools),
            requireE2ee: RequireE2ee ? true : null);

        var normalizedTags = SplitMultiValues(Tags);
        var capabilities = _capabilityProber.BuildCapabilities(mergedPolicy);

        var runnerOptions = new AgentRunnerOptions
        {
            RelayBaseUri = relayBaseUri,
            AgentId = validatedAgentId,
            AgentSecret = agentSecret.Value!,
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

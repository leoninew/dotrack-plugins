using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Exec;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Executes a remote CLI command on a connected mirror agent via <c>/exec/v1</c>,
/// streaming raw binary <c>stdin</c>/<c>stdout</c>/<c>stderr</c> and propagating the exact remote exit code.
/// </summary>
[Command(
    "exec",
    Description = "Execute a command on a remote mirror agent (pass command after '--').",
    AllowUnmatchedTokens = true)]
public sealed class MirrorExecCommand : CommandBase<MirrorRootCommand>
{
    private readonly MirrorExecRunner _execRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorExecCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorExecCommand(
        MirrorExecRunner execRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
    {
        _execRunner = execRunner ?? throw new ArgumentNullException(nameof(execRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    /// <summary>
    /// Convenience constructor for tests using Stage 1 token mode without custom device/trust stores.
    /// </summary>
    public MirrorExecCommand(
        MirrorExecRunner execRunner,
        MirrorCredentialResolver credentialResolver)
        : this(execRunner, credentialResolver, new DeviceIdentityStore(), new TrustedDeviceStore())
    {
    }

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--cwd", Description = "Optional working directory on the remote agent.")]
    public string? Cwd { get; set; }

    [Option("--timeout", Description = "Execution timeout in seconds (0 uses agent default).")]
    public int TimeoutSeconds { get; set; }

    [Option("--shell", Description = "Run the remote command via the target platform shell (cmd.exe /c or /bin/sh -c).")]
    public bool Shell { get; set; }

    [Option("--raw", Description = "Write raw binary stdout/stderr bytes directly even if JSON format is configured.")]
    public bool Raw { get; set; }

    [Option("--no-stdin", Description = "Do not forward local standard input to the remote process.")]
    public bool NoStdin { get; set; }

    [Option("-e|--env", Description = "Additional environment variables in KEY=VALUE format (repeatable).")]
    public string[]? Env { get; set; }

    [Option("--auth-mode", Description = "Authentication mode: auto (default), device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback when caching device grant tokens on headless Unix hosts.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--e2ee", Description = "Encrypt stdin/stdout/stderr end-to-end with X25519 + AES-256-GCM (incompatible with --detach and --no-e2ee).")]
    public bool E2ee { get; set; }

    [Option("--no-e2ee", Description = "Disable end-to-end encryption for this execution (overrides defaultE2ee from profile/config).")]
    public bool NoE2ee { get; set; }

    [Option("--detach", Description = "Start the remote command as a detached background job and return its jobId immediately (incompatible with --e2ee).")]
    public bool Detach { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds < 0)
        {
            throw new CommandUsageException("--timeout cannot be negative.", "mirror exec", "--timeout");
        }

        if (E2ee && NoE2ee)
        {
            throw new CommandUsageException("--e2ee and --no-e2ee cannot be used together.", "mirror exec", "--no-e2ee");
        }

        if (E2ee && Detach)
        {
            throw new CommandUsageException("--e2ee and --detach cannot be used together.", "mirror exec", "--detach");
        }

        var authMode = MirrorAuthModeParser.Parse(AuthMode, "mirror exec");
        var settings = MirrorSettings.FromContext(context);
        var effectiveUseE2ee = E2ee || (!NoE2ee && !Detach && settings.DefaultE2ee);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror exec");

        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : settings.DefaultTarget;
        var targetAgentId = AgentIdValidator.ValidateOrThrow(rawTarget, "mirror exec", "--target");

        var argv = ExtractRemoteArgv(context.UnmatchedTokens);
        if (argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            throw new CommandUsageException(
                "Remote command is required after '--'. Example: dotrack mirror exec -t <agent> -- git status --short",
                "mirror exec");
        }

        var envMap = ParseEnvEntries(Env);
        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, targetAgentId);
        var hasStdin = !Detach && !NoStdin && context.Streams.IsInputRedirected;
        var allowCleartextFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var deviceSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        var hasLocalDevice = identity is not null && !string.IsNullOrEmpty(deviceSeed);
        var pairedTarget = _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId);
        var isTargetPaired = hasLocalDevice && pairedTarget is not null;

        bool useDeviceAuth;
        switch (authMode)
        {
            case MirrorAuthMode.Token:
                useDeviceAuth = false;
                break;

            case MirrorAuthMode.Device:
                if (!hasLocalDevice)
                {
                    const string message = "Local device identity is not initialized. Run 'dotrack mirror device init' and 'dotrack mirror pair'.";
                    context.Output.WriteError($"[mirror:{MirrorErrorCodes.DeviceNotTrusted}] {message}");
                    if (context.Format == OutputFormat.Json && !Raw)
                    {
                        context.Output.WriteJson(new MirrorExecJsonResult
                        {
                            TransportOk = false,
                            AgentId = targetAgentId,
                            RequestId = string.Empty,
                            ErrorCode = MirrorErrorCodes.DeviceNotTrusted,
                            ErrorMessage = message,
                        });
                    }

                    return MirrorProtocolConstants.ExitCodeTransportError;
                }

                useDeviceAuth = true;
                break;

            case MirrorAuthMode.Auto:
            default:
                useDeviceAuth = hasLocalDevice && (isTargetPaired || !callerToken.HasValue);
                break;
        }

        var execOptions = new MirrorExecOptions
        {
            RelayBaseUri = relayBaseUri,
            TargetAgentId = targetAgentId,
            CallerToken = useDeviceAuth ? null : callerToken.Value,
            UseDeviceAuth = useDeviceAuth,
            ClientDeviceId = useDeviceAuth ? identity!.DeviceId : null,
            DevicePrivateKeySeed = useDeviceAuth ? deviceSeed : null,
            AllowCleartextSecretFallback = allowCleartextFallback,
            Argv = argv,
            Shell = Shell,
            Cwd = Cwd,
            Env = envMap,
            TimeoutSeconds = TimeoutSeconds,
            HasStdin = hasStdin,
            RawMode = Raw,
            UseE2ee = effectiveUseE2ee,
            PinnedAgentPublicKey = pairedTarget?.AgentPublicKey,
            PinnedAgentDeviceId = pairedTarget?.AgentDeviceId,
            Detach = Detach,
        };

        return await _execRunner
            .ExecuteAsync(execOptions, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private static IReadOnlyList<string> ExtractRemoteArgv(IReadOnlyList<string> unmatchedTokens)
    {
        if (unmatchedTokens is null || unmatchedTokens.Count == 0)
        {
            return [];
        }

        if (string.Equals(unmatchedTokens[0], "--", StringComparison.Ordinal))
        {
            return unmatchedTokens.Skip(1).ToArray();
        }

        return unmatchedTokens;
    }

    private static Dictionary<string, string>? ParseEnvEntries(string[]? entries)
    {
        if (entries is null || entries.Length == 0)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry))
            {
                throw new CommandUsageException(
                    "Invalid --env entry: expected KEY=VALUE.",
                    "mirror exec",
                    "--env");
            }

            var eqIndex = entry.IndexOf('=');
            if (eqIndex <= 0)
            {
                throw new CommandUsageException(
                    $"Invalid --env entry '{entry}': expected KEY=VALUE with a non-empty key.",
                    "mirror exec",
                    "--env");
            }

            var key = entry[..eqIndex];
            var value = entry[(eqIndex + 1)..];
            map[key] = value;
        }

        return map;
    }
}

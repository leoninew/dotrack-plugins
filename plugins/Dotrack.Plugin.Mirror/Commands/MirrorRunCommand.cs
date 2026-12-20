using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Aliases;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Executes a saved mirror command alias with optional trailing arguments (<c>dotrack mirror run &lt;name&gt; [-- args...]</c>).
/// </summary>
[Command(
    "run",
    Description = "Execute a saved mirror command alias with optional extra arguments after '--'.",
    AllowUnmatchedTokens = true)]
public sealed class MirrorRunCommand : CommandBase<MirrorRootCommand>
{
    private readonly AliasStore _aliasStore;
    private readonly MirrorExecRunner _execRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorRunCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorRunCommand(
        AliasStore aliasStore,
        MirrorExecRunner execRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
    {
        _aliasStore = aliasStore ?? throw new ArgumentNullException(nameof(aliasStore));
        _execRunner = execRunner ?? throw new ArgumentNullException(nameof(execRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    [Argument(0, "name", Description = "Saved alias name to execute.", Required = true)]
    public string Name { get; set; } = string.Empty;

    [Option("-r|--relay", Description = "Optional relay base URL overriding the alias and mirror:relayUrl.")]
    public string? Relay { get; set; }

    [Option("--cwd", Description = "Optional remote working directory overriding the alias default.")]
    public string? Cwd { get; set; }

    [Option("--timeout", Description = "Optional timeout in seconds overriding the alias default.")]
    public int? TimeoutSeconds { get; set; }

    [Option("--auth-mode", Description = "Optional authentication mode overriding the alias default (auto|device|token).")]
    public string? AuthMode { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback when caching device grant tokens on headless Unix hosts.")]
    public bool AllowCleartextFallback { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var validatedName = AliasNameValidator.ValidateOrThrow(Name, "mirror run", "name");

        if (TimeoutSeconds is < 0)
        {
            throw new CommandUsageException("--timeout cannot be negative.", "mirror run", "--timeout");
        }

        var alias = _aliasStore.TryGet(context.Paths.DataDirectory, validatedName);
        if (alias is null)
        {
            var message = $"Mirror alias '{validatedName}' not found. Define one with 'dotrack mirror alias set {validatedName} -t <agent> -- <cmd>'.";
            context.Output.WriteError($"[mirror:alias_not_found] {message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    TransportOk = false,
                    Alias = validatedName,
                    ErrorCode = "alias_not_found",
                    Message = message,
                });
            }

            return ExitCodes.RuntimeError;
        }

        var settings = MirrorSettings.FromContext(context);
        var relayOverride = !string.IsNullOrWhiteSpace(Relay) ? Relay : alias.RelayUrl;
        var resolvedTarget = MirrorTargetResolver.Resolve(context, settings, _trustStore, alias.Target, relayOverride, "mirror run");
        var relayBaseUri = resolvedTarget.RelayBaseUri;
        var targetAgentId = resolvedTarget.AgentId;

        var effectiveAuthModeRaw = !string.IsNullOrWhiteSpace(AuthMode) ? AuthMode : alias.AuthMode;
        var authMode = MirrorAuthModeParser.Parse(effectiveAuthModeRaw, "mirror run");

        var extraTokens = ExtractExtraArgs(context.UnmatchedTokens);
        var combinedArgv = new List<string>(alias.Argv.Count + extraTokens.Count);
        combinedArgv.AddRange(alias.Argv);
        combinedArgv.AddRange(extraTokens);

        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, targetAgentId);
        var hasStdin = !alias.NoStdin && context.Streams.IsInputRedirected;
        var allowCleartextFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var deviceSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        var hasLocalDevice = identity is not null && !string.IsNullOrEmpty(deviceSeed);
        var pairedTarget = resolvedTarget.PairedTarget ?? _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId);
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
                    if (context.Format == OutputFormat.Json && !alias.Raw)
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
            Argv = combinedArgv,
            Shell = alias.Shell,
            Cwd = !string.IsNullOrWhiteSpace(Cwd) ? Cwd.Trim() : alias.Cwd,
            Env = alias.Env,
            TimeoutSeconds = TimeoutSeconds ?? alias.TimeoutSeconds,
            HasStdin = hasStdin,
            RawMode = alias.Raw,
            UseE2ee = alias.E2ee,
            PinnedAgentPublicKey = pairedTarget?.AgentPublicKey,
            PinnedAgentDeviceId = pairedTarget?.AgentDeviceId,
        };

        return await _execRunner
            .ExecuteAsync(execOptions, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private static IReadOnlyList<string> ExtractExtraArgs(IReadOnlyList<string> unmatchedTokens)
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
}

using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Minimalist client pairing command (<c>dotrack mirror join &lt;dmj1_...&gt;</c>) that parses a self-contained
/// join token, verifies optional agent fingerprint pinning fail-closed, pairs the host, assigns an optional local
/// alias/tags, updates the active profile default, and verifies end-to-end connectivity with <c>PING</c>.
/// </summary>
[Command("join", Description = "Pair with a remote mirror agent using a self-contained dmj1_... join token.")]
public sealed class MirrorJoinCommand : CommandBase<MirrorRootCommand>
{
    private readonly IRelayHttpClient _relayHttpClient;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorPairingService _pairingService;
    private readonly MirrorPingService _pingService;
    private readonly IEnvironmentVariableProvider _envProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorJoinCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorJoinCommand(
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

    [Argument(0, "token", Description = "Self-contained dmj1_... join token, or '-' to read from stdin (falls back to DOTRACK_MIRROR_JOIN_TOKEN).", Required = false)]
    public string? Token { get; set; }

    [Option("--as", Description = "Optional local alias for this host (unique across paired aliases and agent IDs).")]
    public string? Alias { get; set; }

    [Option("--tag", Description = "Optional local classification tags for this host (repeatable or comma-separated).")]
    public string[]? Tags { get; set; }

    [Option("--label", Description = "Human-friendly device label sent during pairing.")]
    public string? Label { get; set; }

    [Option("--no-default", Description = "Pair and save host without changing the active profile defaultTarget/relayUrl.")]
    public bool NoDefault { get; set; }

    [Option("--no-e2ee", Description = "Disable default Stage 3 E2EE in the active profile (enabled by default).")]
    public bool NoE2ee { get; set; }

    [Option("--force-pair", Description = "Re-pair with the target agent even if already present in paired-targets.json.")]
    public bool ForcePair { get; set; }

    [Option("--skip-probe", Description = "Skip relay /healthz and end-to-end PING connectivity probes.")]
    public bool SkipProbe { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--timeout", Description = "Maximum seconds to wait for pairing and connectivity probes (default: 120).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.PairingDefaultTtlSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror join", "--timeout");
        }

        string? rawToken;
        if (string.Equals(Token?.Trim(), "-", StringComparison.Ordinal))
        {
            rawToken = await context.Streams.StandardInput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(Token))
        {
            rawToken = Token.Trim();
        }
        else
        {
            rawToken = _envProvider.GetEnvironmentVariable(MirrorSecretKeys.EnvJoinToken);
        }

        var tokenPayload = JoinTokenCodec.ParseOrThrow(rawToken, "mirror join", "token");
        var normalizedJoinCode = JoinCodeCrypto.NormalizeOrThrow(tokenPayload.JoinCode, "mirror join", "token");
        var relayBaseUri = MirrorRelayEndpoint.ParseBaseUri(tokenPayload.RelayUrl, "mirror join");
        var normalizedRelayUrl = tokenPayload.RelayUrl;
        var targetAgentId = tokenPayload.AgentId;

        string? validatedAlias = null;
        if (!string.IsNullOrWhiteSpace(Alias))
        {
            validatedAlias = TrustedDeviceStore.ValidateHostAliasOrThrow(Alias, "mirror join", "--as");
            _trustStore.EnsureHostAliasAvailable(
                context.Paths.DataDirectory,
                validatedAlias,
                excludeAgentId: targetAgentId,
                commandName: "mirror join",
                optionName: "--as");
        }

        var normalizedTags = Tags is { Length: > 0 } ? MirrorSettings.NormalizeList(Tags) : null;
        var settings = MirrorSettings.FromContext(context, _profileStore, _envProvider);
        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;
        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);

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
                targetAgentId,
                validatedAlias,
                normalizedRelayUrl,
                "secret_store_error",
                $"{ex.Message}{hint}",
                ExitCodes.RuntimeError);
        }

        var identity = initResult.Identity;

        if (!SkipProbe)
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(TimeSpan.FromSeconds(Math.Min(TimeoutSeconds, MirrorProtocolConstants.HeartbeatTimeoutSeconds)));
                _ = await _relayHttpClient.GetHealthAsync(relayBaseUri, probeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ExitCodes.Cancelled;
            }
            catch (OperationCanceledException)
            {
                return EmitFailure(
                    context,
                    targetAgentId,
                    validatedAlias,
                    normalizedRelayUrl,
                    MirrorErrorCodes.RelayUnreachable,
                    $"Timed out probing relay health at '{normalizedRelayUrl}'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
            catch (RelayRequestException ex)
            {
                return EmitFailure(
                    context,
                    targetAgentId,
                    validatedAlias,
                    normalizedRelayUrl,
                    ex.ErrorCode,
                    ex.Message,
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
        }

        var existingPaired = _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId);
        var alreadyPaired = !ForcePair &&
            existingPaired is not null &&
            string.Equals(existingPaired.RelayUrl.TrimEnd('/'), normalizedRelayUrl, StringComparison.OrdinalIgnoreCase);

        if (alreadyPaired &&
            !string.IsNullOrWhiteSpace(tokenPayload.AgentFingerprint) &&
            !string.Equals(existingPaired!.AgentFingerprint, tokenPayload.AgentFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return EmitFailure(
                context,
                targetAgentId,
                validatedAlias,
                normalizedRelayUrl,
                MirrorErrorCodes.AgentIdentityMismatch,
                $"Agent identity fingerprint mismatch for '{targetAgentId}': join token pinned '{tokenPayload.AgentFingerprint}', but existing paired record has '{existingPaired.AgentFingerprint ?? "<missing>"}'. Pass --force-pair only if you intentionally rotated the agent key.",
                MirrorProtocolConstants.ExitCodeTransportError);
        }

        bool paired = false;
        string? grantId = existingPaired?.GrantId;
        string? agentDeviceId = existingPaired?.AgentDeviceId;
        string? agentFingerprint = existingPaired?.AgentFingerprint;
        string? finalAlias = existingPaired?.Alias;

        if (!alreadyPaired)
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
                        ExistingIdentity = identity,
                        NormalizedJoinCode = normalizedJoinCode,
                        ExpectedAgentFingerprint = tokenPayload.AgentFingerprint,
                        Alias = validatedAlias,
                        Tags = normalizedTags,
                    },
                    context,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!pairOutcome.Ok)
            {
                return EmitFailure(
                    context,
                    targetAgentId,
                    validatedAlias,
                    normalizedRelayUrl,
                    pairOutcome.ErrorCode ?? MirrorErrorCodes.InternalError,
                    pairOutcome.Message ?? "Device pairing failed.",
                    pairOutcome.ExitCode);
            }

            paired = true;
            grantId = pairOutcome.GrantId;
            agentDeviceId = pairOutcome.AgentDeviceId;
            agentFingerprint = pairOutcome.AgentFingerprint;
            finalAlias = validatedAlias ?? _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId)?.Alias;
        }
        else if (validatedAlias is not null || normalizedTags is not null)
        {
            var updatedRecord = existingPaired! with
            {
                Alias = validatedAlias ?? existingPaired.Alias,
                Tags = normalizedTags ?? existingPaired.Tags,
                LastUsedAt = DateTimeOffset.UtcNow.ToString("O"),
            };
            _trustStore.SavePairedTarget(context.Paths.DataDirectory, updatedRecord);
            finalAlias = updatedRecord.Alias;
        }

        var defaultE2ee = !NoE2ee;
        var defaultTargetUpdated = false;
        _profileStore.Update(context.Paths.DataDirectory, context.ActiveProfile, current =>
        {
            var next = current with
            {
                DefaultE2ee = NoE2ee ? false : (current.DefaultE2ee ?? true),
                AllowCleartextSecretFallback = AllowCleartextFallback ? true : current.AllowCleartextSecretFallback,
            };

            if (!NoDefault)
            {
                defaultTargetUpdated = true;
                next = next with
                {
                    DefaultTarget = targetAgentId,
                    RelayUrl = normalizedRelayUrl,
                };
            }

            return next;
        });

        MirrorPingOutcome? pingOutcome = null;
        var pingOk = false;
        if (!SkipProbe)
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
                    targetAgentId,
                    finalAlias,
                    normalizedRelayUrl,
                    pingOutcome.ErrorCode ?? MirrorErrorCodes.InternalError,
                    pingOutcome.Message ?? "End-to-end PING probe failed.",
                    pingOutcome.ExitCode);
            }

            pingOk = true;
        }

        var selectorDisplay = !string.IsNullOrWhiteSpace(finalAlias) ? finalAlias : targetAgentId;
        var nextCommand = defaultTargetUpdated
            ? "dotrack mirror exec -- <cmd>"
            : $"dotrack mirror exec -t {selectorDisplay} -- <cmd>";

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                TransportOk = true,
                Profile = profileName,
                AgentId = targetAgentId,
                Alias = finalAlias,
                RelayUrl = normalizedRelayUrl,
                ClientDeviceId = identity.DeviceId,
                ClientFingerprint = identity.Fingerprint,
                GrantId = grantId,
                AgentDeviceId = agentDeviceId,
                AgentFingerprint = agentFingerprint,
                DefaultTargetUpdated = defaultTargetUpdated,
                DefaultE2ee = defaultE2ee,
                Paired = paired,
                AlreadyPaired = alreadyPaired,
                PingOk = pingOk,
                EndToEndRttMs = pingOutcome?.EndToEndRttMs,
                RelayRttMs = pingOutcome?.RelayRttMs,
                NextCommand = nextCommand,
            });
        }
        else
        {
            var aliasPart = string.IsNullOrWhiteSpace(finalAlias) ? string.Empty : $" (alias '{finalAlias}')";
            context.Output.WriteResultLine($"Joined host '{targetAgentId}'{aliasPart} via {normalizedRelayUrl}.");
            context.Output.WriteResultLine($"  Device ID   : {identity.DeviceId}");
            if (!string.IsNullOrWhiteSpace(agentFingerprint))
            {
                context.Output.WriteResultLine($"  Agent Key   : {agentFingerprint} (pinned)");
            }

            context.Output.WriteResultLine($"  Default Host: {(defaultTargetUpdated ? "updated" : "unchanged (--no-default)")}");
            context.Output.WriteResultLine($"  Default E2EE: {defaultE2ee.ToString().ToLowerInvariant()}");
            context.Output.WriteResultLine(
                SkipProbe
                    ? "  End-to-End  : skipped (--skip-probe)"
                    : $"  End-to-End  : pong ok (rtt={pingOutcome!.EndToEndRttMs}ms, relayRtt={pingOutcome.RelayRttMs}ms)");
            context.Output.WriteResultLine($"Next step: {nextCommand}");
        }

        return ExitCodes.Success;
    }

    private static int EmitFailure(
        ICommandContext context,
        string agentId,
        string? alias,
        string relayUrl,
        string errorCode,
        string message,
        int exitCode)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = false,
                TransportOk = false,
                AgentId = agentId,
                Alias = alias,
                RelayUrl = relayUrl,
                ErrorCode = errorCode,
                Message = message,
            });
        }

        return exitCode;
    }
}

using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using Microsoft.Extensions.DependencyInjection;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Initiates a Stage 2 zero-trust Ed25519 device pairing request with a remote mirror agent
/// using a 6-digit out-of-band confirmation code.
/// </summary>
[Command("pair", Description = "Pair this device with a remote mirror agent using a 6-digit confirmation code.")]
public sealed class MirrorPairCommand : CommandBase<MirrorRootCommand>
{
    private readonly MirrorPairingService _pairingService;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorPairCommand"/> class using the shared pairing service.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorPairCommand(MirrorPairingService pairingService)
    {
        _pairingService = pairingService ?? throw new ArgumentNullException(nameof(pairingService));
    }

    /// <summary>
    /// Compatibility constructor accepting underlying pairing dependencies directly.
    /// </summary>
    internal MirrorPairCommand(
        IRelayHttpClient relayHttpClient,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : this(new MirrorPairingService(relayHttpClient, identityStore, trustStore))
    {
    }

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--label", Description = "Human-friendly label identifying this client device.")]
    public string? Label { get; set; }

    [Option("--timeout", Description = "Maximum seconds to wait for operator approval (default: 120).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.PairingDefaultTtlSeconds;

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror pair", "--timeout");
        }

        var settings = MirrorSettings.FromContext(context);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror pair");
        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : settings.DefaultTarget;
        var targetAgentId = AgentIdValidator.ValidateOrThrow(rawTarget, "mirror pair", "--target");
        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        var outcome = await _pairingService
            .PairAsync(
                new MirrorPairingRequest
                {
                    RelayBaseUri = relayBaseUri,
                    TargetAgentId = targetAgentId,
                    Label = Label,
                    TimeoutSeconds = TimeoutSeconds,
                    AllowCleartextFallback = allowFallback,
                    PollInterval = PollInterval,
                },
                context,
                cancellationToken)
            .ConfigureAwait(false);

        if (!outcome.Ok)
        {
            var errorCode = outcome.ErrorCode ?? MirrorErrorCodes.InternalError;
            var message = outcome.Message ?? "Pairing failed.";
            context.Output.WriteError($"[mirror:{errorCode}] {message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = false,
                    TransportOk = false,
                    outcome.RelayUrl,
                    outcome.AgentId,
                    outcome.ClientDeviceId,
                    outcome.RequestId,
                    outcome.ConfirmCode,
                    ErrorCode = errorCode,
                    Message = message,
                });
            }

            return outcome.ExitCode;
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Ok = true,
                TransportOk = true,
                outcome.Status,
                outcome.RelayUrl,
                outcome.AgentId,
                outcome.RequestId,
                outcome.ConfirmCode,
                outcome.GrantId,
                outcome.ClientDeviceId,
                outcome.Fingerprint,
                outcome.AgentDeviceId,
                outcome.AgentPublicKey,
                outcome.AgentFingerprint,
                outcome.PairedAt,
            });
        }
        else
        {
            var agentPinInfo = !string.IsNullOrEmpty(outcome.AgentFingerprint)
                ? $", agentDeviceId={outcome.AgentDeviceId ?? "unknown"}, agentFingerprint={outcome.AgentFingerprint}"
                : string.Empty;
            context.Output.WriteResultLine(
                $"Paired device '{outcome.ClientDeviceId}' with agent '{outcome.AgentId}' (grant={outcome.GrantId}, fingerprint={outcome.Fingerprint}{agentPinInfo}).");
        }

        return ExitCodes.Success;
    }
}

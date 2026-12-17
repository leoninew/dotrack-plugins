using System.Globalization;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Abstractions.Security;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using DotRack.Plugin.Mirror.Security;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Initiates a Stage 2 zero-trust Ed25519 device pairing request with a remote mirror agent
/// using a 6-digit out-of-band confirmation code.
/// </summary>
[Command("pair", Description = "Pair this device with a remote mirror agent using a 6-digit confirmation code.")]
public sealed class MirrorPairCommand(
    IRelayHttpClient relayHttpClient,
    DeviceIdentityStore identityStore,
    TrustedDeviceStore trustStore) : CommandBase<MirrorRootCommand>
{
    private readonly IRelayHttpClient _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
    private readonly DeviceIdentityStore _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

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

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror pair");
        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : settings.DefaultTarget;
        var targetAgentId = AgentIdValidator.ValidateOrThrow(rawTarget, "mirror pair", "--target");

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
            var message = $"{ex.Message}{hint}";
            context.Output.WriteError($"[mirror:secret_store_error] {message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = false,
                    TransportOk = false,
                    AgentId = targetAgentId,
                    ErrorCode = "secret_store_error",
                    Message = message,
                });
            }

            return ExitCodes.RuntimeError;
        }

        var identity = initResult.Identity;
        var seed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (string.IsNullOrEmpty(seed))
        {
            return EmitFailure(
                context,
                relayBaseUri,
                targetAgentId,
                identity.DeviceId,
                requestId: null,
                confirmCode: null,
                MirrorErrorCodes.InvalidDeviceAuth,
                "Device private key is missing from ISecretStore. Run 'dotrack mirror device init --force'.",
                MirrorProtocolConstants.ExitCodeTransportError);
        }

        var deviceLabel = !string.IsNullOrWhiteSpace(Label) ? Label.Trim() : identity.Label;
        var issuedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var canonicalProofMessage = Ed25519DeviceCrypto.BuildPairProofMessage(
            targetAgentId,
            identity.DeviceId,
            identity.KeyAlgorithm,
            identity.PublicKey,
            issuedAt);
        var proofSignature = Ed25519DeviceCrypto.SignBase64Url(seed, canonicalProofMessage);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        CreatePairingResponse created;
        try
        {
            created = await _relayHttpClient
                .CreatePairingAsync(
                    relayBaseUri,
                    new CreatePairingRequest
                    {
                        AgentId = targetAgentId,
                        DeviceLabel = deviceLabel,
                        ClientDeviceId = identity.DeviceId,
                        ClientKeyAlgorithm = identity.KeyAlgorithm,
                        ClientPublicKey = identity.PublicKey,
                        ClientProof = proofSignature,
                        ClientProofIssuedAt = issuedAt,
                    },
                    timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return EmitFailure(
                context,
                relayBaseUri,
                targetAgentId,
                identity.DeviceId,
                null,
                null,
                "cancelled",
                "Pairing cancelled by user.",
                ExitCodes.Cancelled);
        }
        catch (OperationCanceledException)
        {
            return EmitFailure(
                context,
                relayBaseUri,
                targetAgentId,
                identity.DeviceId,
                null,
                null,
                MirrorErrorCodes.PairingExpired,
                $"Timed out creating pairing request for '{targetAgentId}'.",
                MirrorProtocolConstants.ExitCodeTransportError);
        }
        catch (RelayRequestException ex)
        {
            return EmitFailure(
                context,
                relayBaseUri,
                targetAgentId,
                identity.DeviceId,
                null,
                null,
                ex.ErrorCode,
                ex.Message,
                MirrorProtocolConstants.ExitCodeTransportError);
        }

        // Write confirmation instructions to stderr so stdout remains 100% pure for --output json.
        context.Output.WriteDiagnostic($"Pairing request created for agent '{targetAgentId}'.");
        context.Output.WriteDiagnostic($"  Confirm Code : {created.ConfirmCode}");
        context.Output.WriteDiagnostic($"  Device ID    : {identity.DeviceId}");
        context.Output.WriteDiagnostic($"  Fingerprint  : {identity.Fingerprint}");
        context.Output.WriteDiagnostic($"  Expires At   : {created.ExpiresAt}");
        context.Output.WriteDiagnostic($"Run on the target agent host: dotrack mirror trust approve {created.ConfirmCode}");
        context.Output.Flush();

        var pollDelay = PollInterval > TimeSpan.Zero ? PollInterval : TimeSpan.FromMilliseconds(250);

        while (!timeoutCts.Token.IsCancellationRequested)
        {
            PairingStatusResponse statusResp;
            try
            {
                statusResp = await _relayHttpClient
                    .GetPairingStatusAsync(relayBaseUri, created.RequestId, created.ClaimSecret, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return EmitFailure(
                    context,
                    relayBaseUri,
                    targetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "cancelled",
                    "Pairing cancelled by user.",
                    ExitCodes.Cancelled);
            }
            catch (OperationCanceledException)
            {
                return EmitFailure(
                    context,
                    relayBaseUri,
                    targetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    MirrorErrorCodes.PairingExpired,
                    $"Pairing timed out after {TimeoutSeconds}s awaiting approval on '{targetAgentId}'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
            catch (RelayRequestException ex)
            {
                return EmitFailure(
                    context,
                    relayBaseUri,
                    targetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    ex.ErrorCode,
                    ex.Message,
                    MirrorProtocolConstants.ExitCodeTransportError);
            }

            switch (statusResp.Status.Trim().ToLowerInvariant())
            {
                case "approved":
                    var grantId = statusResp.GrantId ?? string.Empty;
                    var agentDeviceId = string.IsNullOrWhiteSpace(statusResp.AgentDeviceId) ? null : statusResp.AgentDeviceId.Trim();
                    var agentPublicKey = string.IsNullOrWhiteSpace(statusResp.AgentPublicKey) ? null : statusResp.AgentPublicKey.Trim();
                    var agentFingerprint = string.IsNullOrWhiteSpace(statusResp.AgentFingerprint) ? null : statusResp.AgentFingerprint.Trim().ToLowerInvariant();

                    if (agentPublicKey is not null)
                    {
                        string computedAgentFingerprint;
                        try
                        {
                            computedAgentFingerprint = Ed25519DeviceCrypto.ComputeFingerprintFromBase64Url(agentPublicKey);
                        }
                        catch (ArgumentException)
                        {
                            return EmitFailure(
                                context,
                                relayBaseUri,
                                targetAgentId,
                                identity.DeviceId,
                                created.RequestId,
                                created.ConfirmCode,
                                MirrorErrorCodes.InvalidDeviceAuth,
                                $"Relay returned a malformed agentPublicKey for '{targetAgentId}'.",
                                MirrorProtocolConstants.ExitCodeTransportError);
                        }

                        if (agentFingerprint is not null &&
                            !string.Equals(agentFingerprint, computedAgentFingerprint, StringComparison.Ordinal))
                        {
                            return EmitFailure(
                                context,
                                relayBaseUri,
                                targetAgentId,
                                identity.DeviceId,
                                created.RequestId,
                                created.ConfirmCode,
                                MirrorErrorCodes.InvalidDeviceAuth,
                                $"Agent public key fingerprint mismatch during pairing for '{targetAgentId}': expected '{computedAgentFingerprint}', got '{agentFingerprint}'.",
                                MirrorProtocolConstants.ExitCodeTransportError);
                        }

                        agentFingerprint = computedAgentFingerprint;
                    }

                    var pairedAt = DateTimeOffset.UtcNow.ToString("O");
                    _trustStore.SavePairedTarget(
                        context.Paths.DataDirectory,
                        new PairedTargetRecord
                        {
                            AgentId = targetAgentId,
                            RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                            GrantId = grantId,
                            ClientDeviceId = identity.DeviceId,
                            DeviceFingerprint = identity.Fingerprint,
                            AgentDeviceId = agentDeviceId,
                            AgentPublicKey = agentPublicKey,
                            AgentFingerprint = agentFingerprint,
                            PairedAt = pairedAt,
                        });

                    if (context.Format == OutputFormat.Json)
                    {
                        context.Output.WriteJson(new
                        {
                            Ok = true,
                            TransportOk = true,
                            Status = "approved",
                            RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                            AgentId = targetAgentId,
                            RequestId = created.RequestId,
                            ConfirmCode = created.ConfirmCode,
                            GrantId = grantId,
                            ClientDeviceId = identity.DeviceId,
                            Fingerprint = identity.Fingerprint,
                            AgentDeviceId = agentDeviceId,
                            AgentPublicKey = agentPublicKey,
                            AgentFingerprint = agentFingerprint,
                            PairedAt = pairedAt,
                        });
                    }
                    else
                    {
                        var agentPinInfo = !string.IsNullOrEmpty(agentFingerprint)
                            ? $", agentDeviceId={agentDeviceId ?? "unknown"}, agentFingerprint={agentFingerprint}"
                            : string.Empty;
                        context.Output.WriteResultLine(
                            $"Paired device '{identity.DeviceId}' with agent '{targetAgentId}' (grant={grantId}, fingerprint={identity.Fingerprint}{agentPinInfo}).");
                    }

                    return ExitCodes.Success;

                case "rejected":
                    return EmitFailure(
                        context,
                        relayBaseUri,
                        targetAgentId,
                        identity.DeviceId,
                        created.RequestId,
                        created.ConfirmCode,
                        MirrorErrorCodes.PairingRejected,
                        $"Pairing request '{created.RequestId}' was rejected by '{targetAgentId}'.",
                        MirrorProtocolConstants.ExitCodeTransportError);

                case "expired":
                    return EmitFailure(
                        context,
                        relayBaseUri,
                        targetAgentId,
                        identity.DeviceId,
                        created.RequestId,
                        created.ConfirmCode,
                        MirrorErrorCodes.PairingExpired,
                        $"Pairing request '{created.RequestId}' expired before approval.",
                        MirrorProtocolConstants.ExitCodeTransportError);

                case "offline":
                    return EmitFailure(
                        context,
                        relayBaseUri,
                        targetAgentId,
                        identity.DeviceId,
                        created.RequestId,
                        created.ConfirmCode,
                        MirrorErrorCodes.AgentOffline,
                        $"Target agent '{targetAgentId}' went offline during pairing.",
                        MirrorProtocolConstants.ExitCodeTransportError);
            }

            try
            {
                await Task.Delay(pollDelay, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return EmitFailure(
                    context,
                    relayBaseUri,
                    targetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "cancelled",
                    "Pairing cancelled by user.",
                    ExitCodes.Cancelled);
            }
            catch (OperationCanceledException)
            {
                return EmitFailure(
                    context,
                    relayBaseUri,
                    targetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    MirrorErrorCodes.PairingExpired,
                    $"Pairing timed out after {TimeoutSeconds}s awaiting approval on '{targetAgentId}'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
        }

        return EmitFailure(
            context,
            relayBaseUri,
            targetAgentId,
            identity.DeviceId,
            created.RequestId,
            created.ConfirmCode,
            MirrorErrorCodes.PairingExpired,
            $"Pairing timed out after {TimeoutSeconds}s awaiting approval on '{targetAgentId}'.",
            MirrorProtocolConstants.ExitCodeTransportError);
    }

    private static int EmitFailure(
        ICommandContext context,
        Uri relayBaseUri,
        string agentId,
        string clientDeviceId,
        string? requestId,
        string? confirmCode,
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
                RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                AgentId = agentId,
                ClientDeviceId = clientDeviceId,
                RequestId = requestId,
                ConfirmCode = confirmCode,
                ErrorCode = errorCode,
                Message = message,
            });
        }

        return exitCode;
    }
}

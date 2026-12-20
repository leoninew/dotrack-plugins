using System.Globalization;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Input parameters for initiating and completing a 6-digit Ed25519 device pairing workflow.
/// </summary>
public sealed record MirrorPairingRequest
{
    /// <summary>Relay base URI.</summary>
    public required Uri RelayBaseUri { get; init; }

    /// <summary>Validated target agent ID.</summary>
    public required string TargetAgentId { get; init; }

    /// <summary>Optional human-friendly device label.</summary>
    public string? Label { get; init; }

    /// <summary>Maximum seconds to wait for approval.</summary>
    public int TimeoutSeconds { get; init; } = MirrorProtocolConstants.PairingDefaultTtlSeconds;

    /// <summary>Whether cleartext secret fallback is permitted when initializing the local device key.</summary>
    public bool AllowCleartextFallback { get; init; }

    /// <summary>Polling interval for <c>GET /v1/pairings/{requestId}</c>.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Optional pre-initialized device identity; if omitted, <see cref="DeviceIdentityStore.EnsureInitialized"/> is called.</summary>
    public DeviceIdentity? ExistingIdentity { get; init; }

    /// <summary>Optional normalized 8-character one-time join code for zero-approval pairing (<c>SPEC.md</c> Section 11).</summary>
    public string? NormalizedJoinCode { get; init; }

    /// <summary>
    /// Optional 16-character lowercase hex Ed25519 fingerprint expected from the target agent (for example, embedded in a <c>dmj1_...</c> join token).
    /// When set, pairing fails closed with <c>agent_identity_mismatch</c> if the approved response lacks or mismatches this fingerprint.
    /// </summary>
    public string? ExpectedAgentFingerprint { get; init; }

    /// <summary>Optional local alias to assign to this paired host in <c>paired-targets.json</c>.</summary>
    public string? Alias { get; init; }

    /// <summary>Optional local tags to attach to this paired host in <c>paired-targets.json</c>.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
}

/// <summary>
/// Structured outcome of a <see cref="MirrorPairingService.PairAsync"/> workflow.
/// </summary>
public sealed record MirrorPairingOutcome
{
    /// <summary>Whether pairing completed with status <c>approved</c> and persisted the pinned target record.</summary>
    public bool Ok { get; init; }

    /// <summary>Whether transport with the relay succeeded.</summary>
    public bool TransportOk { get; init; }

    /// <summary>Terminal pairing status (for example, <c>approved</c>, <c>rejected</c>, <c>expired</c>, <c>offline</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Normalized relay base URL.</summary>
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Target agent ID.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Local client device ID, if initialized.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Local client device fingerprint, if initialized.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>Pairing request ID issued by the relay, if created.</summary>
    public string? RequestId { get; init; }

    /// <summary>6-digit confirmation code issued by the relay, if created.</summary>
    public string? ConfirmCode { get; init; }

    /// <summary>Approved grant ID, if approved.</summary>
    public string? GrantId { get; init; }

    /// <summary>Pinned agent device ID, if returned by the agent.</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Pinned agent Ed25519 public key (base64url), if returned by the agent.</summary>
    public string? AgentPublicKey { get; init; }

    /// <summary>Verified agent public key SHA-256 fingerprint, if returned by the agent.</summary>
    public string? AgentFingerprint { get; init; }

    /// <summary>ISO-8601 UTC timestamp when pairing succeeded.</summary>
    public string? PairedAt { get; init; }

    /// <summary>Machine-readable error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Human-readable error message when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? Message { get; init; }

    /// <summary>Recommended CLI exit code (<c>0</c>, <c>1</c>, <c>130</c>, or <c>255</c>).</summary>
    public int ExitCode { get; init; }
}

/// <summary>
/// Reusable service executing the Stage 2/4 Ed25519 device pairing and agent public key pinning flow.
/// Shared by <c>dotrack mirror pair</c> and <c>dotrack mirror setup client</c>.
/// </summary>
public sealed class MirrorPairingService(
    IRelayHttpClient relayHttpClient,
    DeviceIdentityStore identityStore,
    TrustedDeviceStore trustStore)
{
    private readonly IRelayHttpClient _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
    private readonly DeviceIdentityStore _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

    /// <summary>
    /// Resolves and validates an optional join code from CLI <c>--join-code &lt;code|-&gt;</c>
    /// (reading a single line from <see cref="ICommandContext.Streams"/> when <c>"-"</c> is passed)
    /// or falls back to environment variable <see cref="MirrorSecretKeys.EnvJoinCode"/>.
    /// Throws <see cref="CommandUsageException"/> (exit code 2) if a value is present but invalid.
    /// </summary>
    public static async Task<string?> ResolveJoinCodeAsync(
        string? cliJoinCode,
        IEnvironmentVariableProvider? envProvider,
        ICommandContext context,
        string commandName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (cliJoinCode is not null)
        {
            var trimmed = cliJoinCode.Trim();
            if (string.Equals(trimmed, "-", StringComparison.Ordinal))
            {
                var line = await context.Streams.StandardInput
                    .ReadLineAsync(cancellationToken)
                    .ConfigureAwait(false);
                return JoinCodeCrypto.NormalizeOrThrow(line, commandName, "--join-code");
            }

            return JoinCodeCrypto.NormalizeOrThrow(trimmed, commandName, "--join-code");
        }

        var envValue = envProvider?.GetEnvironmentVariable(MirrorSecretKeys.EnvJoinCode);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            return JoinCodeCrypto.NormalizeOrThrow(envValue, commandName, MirrorSecretKeys.EnvJoinCode);
        }

        return null;
    }

    /// <summary>
    /// Executes the pairing workflow, emitting confirmation instructions to <c>stderr</c>
    /// (preserving pure <c>stdout</c> for JSON mode) and persisting the pinned agent key on approval.
    /// </summary>
    public async Task<MirrorPairingOutcome> PairAsync(
        MirrorPairingRequest request,
        ICommandContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var relayUrl = request.RelayBaseUri.ToString().TrimEnd('/');

        DeviceIdentity identity;
        if (request.ExistingIdentity is not null)
        {
            identity = request.ExistingIdentity;
        }
        else
        {
            try
            {
                var initResult = _identityStore.EnsureInitialized(
                    context.Paths.DataDirectory,
                    context.Secrets,
                    new DeviceInitOptions
                    {
                        Label = request.Label,
                        AllowCleartextFallback = request.AllowCleartextFallback,
                    });
                identity = initResult.Identity;
            }
            catch (SecretStoreException ex)
            {
                var hint = request.AllowCleartextFallback
                    ? string.Empty
                    : " Pass --allow-cleartext-fallback or set mirror:allowCleartextSecretFallback=true on headless Unix hosts without a keyring.";
                return Failure(
                    relayUrl,
                    request.TargetAgentId,
                    clientDeviceId: null,
                    requestId: null,
                    confirmCode: null,
                    status: "error",
                    errorCode: "secret_store_error",
                    message: $"{ex.Message}{hint}",
                    exitCode: ExitCodes.RuntimeError);
            }
        }

        var seed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (string.IsNullOrEmpty(seed))
        {
            return Failure(
                relayUrl,
                request.TargetAgentId,
                identity.DeviceId,
                requestId: null,
                confirmCode: null,
                status: "error",
                errorCode: MirrorErrorCodes.InvalidDeviceAuth,
                message: "Device private key is missing from ISecretStore. Run 'dotrack mirror device init --force'.",
                exitCode: MirrorProtocolConstants.ExitCodeTransportError);
        }

        var deviceLabel = !string.IsNullOrWhiteSpace(request.Label) ? request.Label.Trim() : identity.Label;
        var issuedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var canonicalProofMessage = Ed25519DeviceCrypto.BuildPairProofMessage(
            request.TargetAgentId,
            identity.DeviceId,
            identity.KeyAlgorithm,
            identity.PublicKey,
            issuedAt);
        var proofSignature = Ed25519DeviceCrypto.SignBase64Url(seed, canonicalProofMessage);
        var joinProof = !string.IsNullOrWhiteSpace(request.NormalizedJoinCode)
            ? JoinCodeCrypto.ComputeProof(
                request.NormalizedJoinCode,
                request.TargetAgentId,
                identity.DeviceId,
                identity.PublicKey,
                issuedAt)
            : null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));

        CreatePairingResponse created;
        try
        {
            created = await _relayHttpClient
                .CreatePairingAsync(
                    request.RelayBaseUri,
                    new CreatePairingRequest
                    {
                        AgentId = request.TargetAgentId,
                        DeviceLabel = deviceLabel,
                        ClientDeviceId = identity.DeviceId,
                        ClientKeyAlgorithm = identity.KeyAlgorithm,
                        ClientPublicKey = identity.PublicKey,
                        ClientProof = proofSignature,
                        ClientProofIssuedAt = issuedAt,
                        JoinProof = joinProof,
                    },
                    timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure(
                relayUrl,
                request.TargetAgentId,
                identity.DeviceId,
                null,
                null,
                "cancelled",
                "cancelled",
                "Pairing cancelled by user.",
                ExitCodes.Cancelled);
        }
        catch (OperationCanceledException)
        {
            return Failure(
                relayUrl,
                request.TargetAgentId,
                identity.DeviceId,
                null,
                null,
                "expired",
                MirrorErrorCodes.PairingExpired,
                $"Timed out creating pairing request for '{request.TargetAgentId}'.",
                MirrorProtocolConstants.ExitCodeTransportError);
        }
        catch (RelayRequestException ex)
        {
            return Failure(
                relayUrl,
                request.TargetAgentId,
                identity.DeviceId,
                null,
                null,
                "error",
                ex.ErrorCode,
                ex.Message,
                MirrorProtocolConstants.ExitCodeTransportError);
        }

        // Write diagnostics to stderr so stdout remains 100% pure for --output json.
        // Never print plaintext joinCode or joinProof.
        if (joinProof is not null)
        {
            context.Output.WriteDiagnostic($"Pairing request created for agent '{request.TargetAgentId}' using one-time join code (awaiting automatic verification).");
            context.Output.WriteDiagnostic($"  Device ID    : {identity.DeviceId}");
            context.Output.WriteDiagnostic($"  Fingerprint  : {identity.Fingerprint}");
        }
        else
        {
            context.Output.WriteDiagnostic($"Pairing request created for agent '{request.TargetAgentId}'.");
            context.Output.WriteDiagnostic($"  Confirm Code : {created.ConfirmCode}");
            context.Output.WriteDiagnostic($"  Device ID    : {identity.DeviceId}");
            context.Output.WriteDiagnostic($"  Fingerprint  : {identity.Fingerprint}");
            context.Output.WriteDiagnostic($"  Expires At   : {created.ExpiresAt}");
            context.Output.WriteDiagnostic($"Run on the target agent host: dotrack mirror trust approve {created.ConfirmCode}");
        }

        context.Output.Flush();

        var pollDelay = request.PollInterval > TimeSpan.Zero ? request.PollInterval : TimeSpan.FromMilliseconds(250);

        while (!timeoutCts.Token.IsCancellationRequested)
        {
            PairingStatusResponse statusResp;
            try
            {
                statusResp = await _relayHttpClient
                    .GetPairingStatusAsync(request.RelayBaseUri, created.RequestId, created.ClaimSecret, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Failure(
                    relayUrl,
                    request.TargetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "cancelled",
                    "cancelled",
                    "Pairing cancelled by user.",
                    ExitCodes.Cancelled);
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    relayUrl,
                    request.TargetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "expired",
                    MirrorErrorCodes.PairingExpired,
                    $"Pairing timed out after {request.TimeoutSeconds}s awaiting approval on '{request.TargetAgentId}'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
            catch (RelayRequestException ex)
            {
                return Failure(
                    relayUrl,
                    request.TargetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "error",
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
                            return Failure(
                                relayUrl,
                                request.TargetAgentId,
                                identity.DeviceId,
                                created.RequestId,
                                created.ConfirmCode,
                                "error",
                                MirrorErrorCodes.InvalidDeviceAuth,
                                $"Relay returned a malformed agentPublicKey for '{request.TargetAgentId}'.",
                                MirrorProtocolConstants.ExitCodeTransportError);
                        }

                        if (agentFingerprint is not null &&
                            !string.Equals(agentFingerprint, computedAgentFingerprint, StringComparison.Ordinal))
                        {
                            return Failure(
                                relayUrl,
                                request.TargetAgentId,
                                identity.DeviceId,
                                created.RequestId,
                                created.ConfirmCode,
                                "error",
                                MirrorErrorCodes.InvalidDeviceAuth,
                                $"Agent public key fingerprint mismatch during pairing for '{request.TargetAgentId}': expected '{computedAgentFingerprint}', got '{agentFingerprint}'.",
                                MirrorProtocolConstants.ExitCodeTransportError);
                        }

                        agentFingerprint = computedAgentFingerprint;
                    }

                    if (!string.IsNullOrWhiteSpace(request.ExpectedAgentFingerprint))
                    {
                        var expectedFp = request.ExpectedAgentFingerprint.Trim().ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(agentFingerprint) ||
                            !string.Equals(agentFingerprint, expectedFp, StringComparison.Ordinal))
                        {
                            return Failure(
                                relayUrl,
                                request.TargetAgentId,
                                identity.DeviceId,
                                created.RequestId,
                                created.ConfirmCode,
                                "error",
                                MirrorErrorCodes.AgentIdentityMismatch,
                                $"Agent identity fingerprint mismatch for '{request.TargetAgentId}': join token pinned '{expectedFp}', but agent returned '{agentFingerprint ?? "<missing>"}'. Pairing aborted without saving.",
                                MirrorProtocolConstants.ExitCodeTransportError);
                        }
                    }

                    var pairedAt = DateTimeOffset.UtcNow.ToString("O");
                    _trustStore.SavePairedTarget(
                        context.Paths.DataDirectory,
                        new PairedTargetRecord
                        {
                            AgentId = request.TargetAgentId,
                            RelayUrl = relayUrl,
                            GrantId = grantId,
                            ClientDeviceId = identity.DeviceId,
                            DeviceFingerprint = identity.Fingerprint,
                            AgentDeviceId = agentDeviceId,
                            AgentPublicKey = agentPublicKey,
                            AgentFingerprint = agentFingerprint,
                            PairedAt = pairedAt,
                            Alias = request.Alias,
                            Tags = request.Tags,
                            LastUsedAt = pairedAt,
                        });

                    return new MirrorPairingOutcome
                    {
                        Ok = true,
                        TransportOk = true,
                        Status = "approved",
                        RelayUrl = relayUrl,
                        AgentId = request.TargetAgentId,
                        ClientDeviceId = identity.DeviceId,
                        Fingerprint = identity.Fingerprint,
                        RequestId = created.RequestId,
                        ConfirmCode = created.ConfirmCode,
                        GrantId = grantId,
                        AgentDeviceId = agentDeviceId,
                        AgentPublicKey = agentPublicKey,
                        AgentFingerprint = agentFingerprint,
                        PairedAt = pairedAt,
                        ExitCode = ExitCodes.Success,
                    };

                case "rejected":
                    var rejectReason = string.IsNullOrWhiteSpace(statusResp.Reason) ? null : statusResp.Reason.Trim();
                    var isJoinCodeInvalid = string.Equals(rejectReason, MirrorErrorCodes.JoinCodeInvalid, StringComparison.OrdinalIgnoreCase);
                    return Failure(
                        relayUrl,
                        request.TargetAgentId,
                        identity.DeviceId,
                        created.RequestId,
                        created.ConfirmCode,
                        "rejected",
                        isJoinCodeInvalid ? MirrorErrorCodes.JoinCodeInvalid : MirrorErrorCodes.PairingRejected,
                        isJoinCodeInvalid
                            ? $"One-time join code was rejected by '{request.TargetAgentId}' (invalid, expired, or already used)."
                            : $"Pairing request '{created.RequestId}' was rejected by '{request.TargetAgentId}'.",
                        MirrorProtocolConstants.ExitCodeTransportError);

                case "expired":
                    return Failure(
                        relayUrl,
                        request.TargetAgentId,
                        identity.DeviceId,
                        created.RequestId,
                        created.ConfirmCode,
                        "expired",
                        MirrorErrorCodes.PairingExpired,
                        $"Pairing request '{created.RequestId}' expired before approval.",
                        MirrorProtocolConstants.ExitCodeTransportError);

                case "offline":
                    return Failure(
                        relayUrl,
                        request.TargetAgentId,
                        identity.DeviceId,
                        created.RequestId,
                        created.ConfirmCode,
                        "offline",
                        MirrorErrorCodes.AgentOffline,
                        $"Target agent '{request.TargetAgentId}' went offline during pairing.",
                        MirrorProtocolConstants.ExitCodeTransportError);
            }

            try
            {
                await Task.Delay(pollDelay, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Failure(
                    relayUrl,
                    request.TargetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "cancelled",
                    "cancelled",
                    "Pairing cancelled by user.",
                    ExitCodes.Cancelled);
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    relayUrl,
                    request.TargetAgentId,
                    identity.DeviceId,
                    created.RequestId,
                    created.ConfirmCode,
                    "expired",
                    MirrorErrorCodes.PairingExpired,
                    $"Pairing timed out after {request.TimeoutSeconds}s awaiting approval on '{request.TargetAgentId}'.",
                    MirrorProtocolConstants.ExitCodeTransportError);
            }
        }

        return Failure(
            relayUrl,
            request.TargetAgentId,
            identity.DeviceId,
            created.RequestId,
            created.ConfirmCode,
            "expired",
            MirrorErrorCodes.PairingExpired,
            $"Pairing timed out after {request.TimeoutSeconds}s awaiting approval on '{request.TargetAgentId}'.",
            MirrorProtocolConstants.ExitCodeTransportError);
    }

    private static MirrorPairingOutcome Failure(
        string relayUrl,
        string agentId,
        string? clientDeviceId,
        string? requestId,
        string? confirmCode,
        string status,
        string errorCode,
        string message,
        int exitCode)
    {
        return new MirrorPairingOutcome
        {
            Ok = false,
            TransportOk = false,
            Status = status,
            RelayUrl = relayUrl,
            AgentId = agentId,
            ClientDeviceId = clientDeviceId,
            RequestId = requestId,
            ConfirmCode = confirmCode,
            ErrorCode = errorCode,
            Message = message,
            ExitCode = exitCode,
        };
    }
}

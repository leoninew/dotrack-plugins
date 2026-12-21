using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Agent;

/// <summary>
/// Result of validating a Stage 2 device authentication token presented on <c>EXEC_OPEN</c>.
/// </summary>
public sealed record DeviceAuthValidationResult(
    bool IsValid,
    string? ErrorCode,
    string? GrantId,
    string? ClientDeviceId);

/// <summary>
/// Agent-side Stage 2 zero-trust device authentication service handling:
/// <list type="bullet">
///   <item><description><c>PAIR_REQUEST</c> proof-of-possession and ±300s clock-skew verification</description></item>
///   <item><description><c>DEVICE_AUTH_CHALLENGE</c> single-use 30s challenge issuance against live <c>trusted-devices.json</c></description></item>
///   <item><description><c>DEVICE_AUTH_EXCHANGE</c> atomic anti-replay challenge consumption, Ed25519 signature verification, and bound <c>mdt_</c> token issuance (600s TTL)</description></item>
///   <item><description>Per-<c>EXEC_OPEN</c> live token and trust verification plus instant grant invalidation on revocation</description></item>
/// </list>
/// </summary>
public sealed class DeviceAuthService
{
    private readonly TrustedDeviceStore _trustStore;
    private readonly JoinCodeStore _joinCodeStore;
    private readonly string _dataDirectory;
    private readonly string _agentId;
    private readonly string? _agentDeviceId;
    private readonly string? _agentPublicKey;
    private readonly string? _agentFingerprint;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _challengeTtl;
    private readonly TimeSpan _tokenTtl;

    private readonly ConcurrentDictionary<string, ChallengeEntry> _challenges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IssuedTokenEntry> _issuedTokens = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceAuthService"/> class.
    /// </summary>
    public DeviceAuthService(
        TrustedDeviceStore trustStore,
        string dataDirectory,
        string agentId,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? challengeTtl = null,
        TimeSpan? tokenTtl = null,
        JoinCodeStore? joinCodeStore = null,
        string? agentDeviceId = null,
        string? agentPublicKey = null,
        string? agentFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(trustStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        _trustStore = trustStore;
        _joinCodeStore = joinCodeStore ?? new JoinCodeStore();
        _dataDirectory = dataDirectory;
        _agentId = agentId;
        _agentDeviceId = string.IsNullOrWhiteSpace(agentDeviceId) ? null : agentDeviceId.Trim();
        _agentPublicKey = string.IsNullOrWhiteSpace(agentPublicKey) ? null : agentPublicKey.Trim();
        _agentFingerprint = string.IsNullOrWhiteSpace(agentFingerprint) ? null : agentFingerprint.Trim().ToLowerInvariant();
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _challengeTtl = challengeTtl ?? TimeSpan.FromSeconds(MirrorProtocolConstants.DeviceChallengeTtlSeconds);
        _tokenTtl = tokenTtl ?? TimeSpan.FromSeconds(MirrorProtocolConstants.DeviceTokenTtlSeconds);
    }

    /// <summary>
    /// Verifies an incoming <c>PAIR_REQUEST</c> from the relay using mandatory one-time <c>joinProof</c> validation.
    /// Always returns an immediate <see cref="PairDecisionPayload"/>: rejects invalid proofs with <c>invalid_proof</c>,
    /// rejects missing or invalid <c>joinProof</c> with <c>join_code_invalid</c>, and approves valid requests directly.
    /// </summary>
    public PairDecisionPayload HandlePairRequest(PairRequestPayload request, TextWriter stderrWriter)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(stderrWriter);

        var now = _utcNow();

        if (!IsValidPairRequest(request, now, out var computedFingerprint))
        {
            return new PairDecisionPayload
            {
                RequestId = request.RequestId,
                Approved = false,
                ClientDeviceId = request.ClientDeviceId,
                Reason = "invalid_proof",
            };
        }

        if (string.IsNullOrEmpty(request.JoinProof))
        {
            stderrWriter.WriteLine(
                $"[mirror:pair_auto_rejected] agentId={_agentId} deviceId={request.ClientDeviceId} reason={MirrorErrorCodes.JoinCodeInvalid}");
            stderrWriter.Flush();
            return new PairDecisionPayload
            {
                RequestId = request.RequestId,
                Approved = false,
                ClientDeviceId = request.ClientDeviceId,
                Reason = MirrorErrorCodes.JoinCodeInvalid,
            };
        }

        var deviceLabel = string.IsNullOrWhiteSpace(request.DeviceLabel)
            ? request.ClientDeviceId
            : request.DeviceLabel.Trim();

        var consumeResult = _joinCodeStore.TryConsumeMatchingProof(
            _dataDirectory,
            _agentId,
            request.ClientDeviceId,
            request.ClientPublicKey,
            request.ClientProofIssuedAt,
            request.JoinProof,
            now);

        if (!consumeResult.Matched)
        {
            stderrWriter.WriteLine(
                $"[mirror:pair_auto_rejected] agentId={_agentId} deviceId={request.ClientDeviceId} reason={MirrorErrorCodes.JoinCodeInvalid}");
            stderrWriter.Flush();
            return new PairDecisionPayload
            {
                RequestId = request.RequestId,
                Approved = false,
                ClientDeviceId = request.ClientDeviceId,
                Reason = MirrorErrorCodes.JoinCodeInvalid,
            };
        }

        var trustedRecord = _trustStore.ApproveDirect(
            _dataDirectory,
            request.ClientDeviceId,
            deviceLabel,
            request.ClientKeyAlgorithm,
            request.ClientPublicKey,
            computedFingerprint!,
            now);

        stderrWriter.WriteLine(
            $"[mirror:pair_auto_approved] agentId={_agentId} deviceId={trustedRecord.DeviceId} label={trustedRecord.Label} fingerprint={trustedRecord.Fingerprint} grantId={trustedRecord.GrantId} codeId={consumeResult.CodeId} remainingUses={consumeResult.RemainingUses}");
        stderrWriter.Flush();

        return new PairDecisionPayload
        {
            RequestId = request.RequestId,
            Approved = true,
            GrantId = trustedRecord.GrantId,
            ClientDeviceId = trustedRecord.DeviceId,
            AgentDeviceId = _agentDeviceId,
            AgentPublicKey = _agentPublicKey,
            AgentFingerprint = _agentFingerprint,
        };
    }

    /// <summary>
    /// Handles an incoming <c>DEVICE_AUTH_CHALLENGE</c> RPC by re-reading <c>trusted-devices.json</c> live
    /// and issuing a single-use 30s challenge nonce when the device is trusted and active.
    /// </summary>
    public DeviceAuthChallengeResultPayload HandleChallenge(DeviceAuthChallengePayload request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _utcNow();
        PruneExpiredChallenges(now);

        if (!string.Equals(request.AgentId, _agentId, StringComparison.Ordinal) ||
            !ClientDeviceIdValidator.IsValid(request.ClientDeviceId))
        {
            return new DeviceAuthChallengeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidDeviceAuth,
            };
        }

        var device = _trustStore.FindTrustedDevice(_dataDirectory, request.ClientDeviceId);
        if (device is null)
        {
            return new DeviceAuthChallengeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.DeviceNotTrusted,
            };
        }

        if (device.Revoked)
        {
            return new DeviceAuthChallengeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.DeviceRevoked,
            };
        }

        var challengeId = $"chl_{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}";
        var nonce = Ed25519DeviceCrypto.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expiresAt = now.Add(_challengeTtl);

        _challenges[challengeId] = new ChallengeEntry(
            challengeId,
            _agentId,
            device.DeviceId,
            nonce,
            expiresAt);

        return new DeviceAuthChallengeResultPayload
        {
            RequestId = request.RequestId,
            Ok = true,
            ChallengeId = challengeId,
            Nonce = nonce,
            AgentId = _agentId,
            ExpiresAt = expiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Handles an incoming <c>DEVICE_AUTH_EXCHANGE</c> RPC by atomically consuming the single-use challenge,
    /// re-verifying live trust status, validating the Ed25519 signature, and issuing a bound short-lived <c>mdt_</c> token.
    /// </summary>
    public DeviceAuthExchangeResultPayload HandleExchange(DeviceAuthExchangePayload request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _utcNow();
        PruneExpiredTokens(now);

        if (string.IsNullOrWhiteSpace(request.ChallengeId) ||
            !string.Equals(request.AgentId, _agentId, StringComparison.Ordinal) ||
            !ClientDeviceIdValidator.IsValid(request.ClientDeviceId))
        {
            return new DeviceAuthExchangeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidDeviceAuth,
            };
        }

        // Atomic single-use removal prevents any replay of the challenge regardless of outcome.
        if (!_challenges.TryRemove(request.ChallengeId, out var challenge))
        {
            return new DeviceAuthExchangeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.ChallengeExpired,
            };
        }

        if (challenge.ExpiresAt <= now ||
            !string.Equals(challenge.AgentId, request.AgentId, StringComparison.Ordinal) ||
            !string.Equals(challenge.ClientDeviceId, request.ClientDeviceId, StringComparison.Ordinal))
        {
            return new DeviceAuthExchangeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.ChallengeExpired,
            };
        }

        // Secondary live check against trusted-devices.json to catch revocations between challenge and exchange.
        var device = _trustStore.FindTrustedDevice(_dataDirectory, request.ClientDeviceId);
        if (device is null)
        {
            return new DeviceAuthExchangeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.DeviceNotTrusted,
            };
        }

        if (device.Revoked)
        {
            return new DeviceAuthExchangeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.DeviceRevoked,
            };
        }

        var canonicalMessage = Ed25519DeviceCrypto.BuildDeviceAuthMessage(
            _agentId,
            device.DeviceId,
            challenge.ChallengeId,
            challenge.Nonce);

        if (!Ed25519DeviceCrypto.VerifyBase64Url(device.PublicKey, canonicalMessage, request.Signature))
        {
            return new DeviceAuthExchangeResultPayload
            {
                RequestId = request.RequestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidDeviceSignature,
            };
        }

        var deviceToken = $"mdt_{Ed25519DeviceCrypto.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))}";
        var tokenDigest = MirrorSecretHasher.ComputeSha256Hex(deviceToken);
        var expiresAt = now.Add(_tokenTtl);

        _issuedTokens[tokenDigest] = new IssuedTokenEntry(
            device.GrantId,
            device.DeviceId,
            expiresAt);

        return new DeviceAuthExchangeResultPayload
        {
            RequestId = request.RequestId,
            Ok = true,
            GrantId = device.GrantId,
            DeviceToken = deviceToken,
            AgentId = _agentId,
            ExpiresAt = expiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Validates a <c>deviceAuthToken</c> + <c>clientDeviceId</c> pair presented on <c>EXEC_OPEN</c>,
    /// performing both in-memory token checks and a live <c>trusted-devices.json</c> revocation check.
    /// </summary>
    public DeviceAuthValidationResult ValidateDeviceAuthToken(string? clientDeviceId, string? deviceAuthToken)
    {
        var now = _utcNow();
        PruneExpiredTokens(now);

        if (string.IsNullOrWhiteSpace(clientDeviceId) || string.IsNullOrWhiteSpace(deviceAuthToken))
        {
            if (!string.IsNullOrWhiteSpace(clientDeviceId))
            {
                var known = _trustStore.FindTrustedDevice(_dataDirectory, clientDeviceId);
                if (known is { Revoked: true })
                {
                    return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceRevoked, known.GrantId, known.DeviceId);
                }
            }

            return new DeviceAuthValidationResult(false, MirrorErrorCodes.InvalidDeviceAuth, null, clientDeviceId);
        }

        var trimmedDeviceId = clientDeviceId.Trim();
        var tokenDigest = MirrorSecretHasher.ComputeSha256Hex(deviceAuthToken);

        if (!_issuedTokens.TryGetValue(tokenDigest, out var issued))
        {
            // Distinguish revoked/untrusted devices from expired/restarted tokens so callers behave accurately.
            var persisted = _trustStore.FindTrustedDevice(_dataDirectory, trimmedDeviceId);
            if (persisted is null)
            {
                return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceNotTrusted, null, trimmedDeviceId);
            }

            if (persisted.Revoked)
            {
                return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceRevoked, persisted.GrantId, persisted.DeviceId);
            }

            return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceTokenExpired, persisted.GrantId, persisted.DeviceId);
        }

        if (!string.Equals(issued.ClientDeviceId, trimmedDeviceId, StringComparison.Ordinal))
        {
            return new DeviceAuthValidationResult(false, MirrorErrorCodes.InvalidDeviceAuth, null, trimmedDeviceId);
        }

        if (issued.ExpiresAt <= now)
        {
            _issuedTokens.TryRemove(tokenDigest, out _);
            return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceTokenExpired, issued.GrantId, issued.ClientDeviceId);
        }

        // Live disk check ensures offline or concurrent revocations take effect immediately even before background polling runs.
        var liveRecord = _trustStore.FindTrustedDeviceByGrant(_dataDirectory, issued.GrantId);
        if (liveRecord is null)
        {
            InvalidateGrant(issued.GrantId, issued.ClientDeviceId);
            return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceNotTrusted, null, issued.ClientDeviceId);
        }

        if (liveRecord.Revoked || !string.Equals(liveRecord.DeviceId, issued.ClientDeviceId, StringComparison.Ordinal))
        {
            InvalidateGrant(issued.GrantId, issued.ClientDeviceId);
            return new DeviceAuthValidationResult(false, MirrorErrorCodes.DeviceRevoked, issued.GrantId, issued.ClientDeviceId);
        }

        return new DeviceAuthValidationResult(true, null, issued.GrantId, issued.ClientDeviceId);
    }

    /// <summary>
    /// Handles an incoming <c>GRANT_SELF_REVOKE</c> RPC initiated by a paired client device
    /// (<c>SPEC.md</c> Section 14). Verifies timestamp skew (±300s), <c>grantId</c> ownership,
    /// and Ed25519 signature before idempotently revoking the trust record.
    /// </summary>
    public GrantSelfRevokeResultPayload HandleSelfRevoke(GrantSelfRevokePayload request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requestId = request.RequestId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(requestId) ||
            !string.Equals(request.AgentId, _agentId, StringComparison.Ordinal) ||
            !ClientDeviceIdValidator.IsValid(request.ClientDeviceId) ||
            string.IsNullOrWhiteSpace(request.GrantId) ||
            string.IsNullOrWhiteSpace(request.Timestamp) ||
            string.IsNullOrWhiteSpace(request.Signature))
        {
            return new GrantSelfRevokeResultPayload
            {
                RequestId = requestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidRequest,
                Message = "Invalid self-revoke request payload.",
            };
        }

        if (!DateTimeOffset.TryParse(
                request.Timestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var signedAt))
        {
            return new GrantSelfRevokeResultPayload
            {
                RequestId = requestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidDeviceSignature,
                Message = "Invalid self-revoke timestamp format.",
            };
        }

        var now = _utcNow();
        if (Math.Abs((now - signedAt).TotalSeconds) > MirrorProtocolConstants.SelfRevokeMaxSkewSeconds)
        {
            return new GrantSelfRevokeResultPayload
            {
                RequestId = requestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidDeviceSignature,
                Message = "Self-revoke timestamp is outside the +/-300s clock skew window.",
            };
        }

        var device = _trustStore.FindTrustedDevice(_dataDirectory, request.ClientDeviceId.Trim());
        if (device is null || !string.Equals(device.GrantId, request.GrantId.Trim(), StringComparison.Ordinal))
        {
            return new GrantSelfRevokeResultPayload
            {
                RequestId = requestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.DeviceNotTrusted,
                Message = "Client device is not trusted or grantId does not match.",
            };
        }

        var canonicalMessage = Ed25519DeviceCrypto.BuildSelfRevokeMessage(
            _agentId,
            device.DeviceId,
            device.GrantId,
            request.Timestamp);

        if (!Ed25519DeviceCrypto.VerifyBase64Url(device.PublicKey, canonicalMessage, request.Signature))
        {
            return new GrantSelfRevokeResultPayload
            {
                RequestId = requestId,
                Ok = false,
                ErrorCode = MirrorErrorCodes.InvalidDeviceSignature,
                Message = "Invalid self-revoke Ed25519 signature.",
            };
        }

        if (device.Revoked)
        {
            return new GrantSelfRevokeResultPayload
            {
                RequestId = requestId,
                Ok = true,
                Revoked = true,
                AlreadyRevoked = true,
                GrantId = device.GrantId,
                ClosedStreams = 0,
            };
        }

        var revokeResult = _trustStore.RevokeDevice(_dataDirectory, device.GrantId, now, enqueueNotification: false);
        InvalidateGrant(revokeResult.Device.GrantId, revokeResult.Device.DeviceId);

        return new GrantSelfRevokeResultPayload
        {
            RequestId = requestId,
            Ok = true,
            Revoked = true,
            AlreadyRevoked = revokeResult.AlreadyRevoked,
            GrantId = revokeResult.Device.GrantId,
            ClosedStreams = 0,
        };
    }

    /// <summary>
    /// Immediately invalidates all in-memory short-lived tokens and pending challenges bound to
    /// <paramref name="grantId"/> or <paramref name="clientDeviceId"/>.
    /// </summary>
    public void InvalidateGrant(string grantId, string? clientDeviceId = null)
    {
        foreach (var kvp in _issuedTokens)
        {
            if (string.Equals(kvp.Value.GrantId, grantId, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(clientDeviceId) &&
                 string.Equals(kvp.Value.ClientDeviceId, clientDeviceId, StringComparison.Ordinal)))
            {
                _issuedTokens.TryRemove(kvp.Key, out _);
            }
        }

        if (!string.IsNullOrEmpty(clientDeviceId))
        {
            foreach (var kvp in _challenges)
            {
                if (string.Equals(kvp.Value.ClientDeviceId, clientDeviceId, StringComparison.Ordinal))
                {
                    _challenges.TryRemove(kvp.Key, out _);
                }
            }
        }
    }

    private bool IsValidPairRequest(PairRequestPayload request, DateTimeOffset now, out string? computedFingerprint)
    {
        computedFingerprint = null;

        if (string.IsNullOrWhiteSpace(request.RequestId) ||
            !string.Equals(request.AgentId, _agentId, StringComparison.Ordinal) ||
            !ClientDeviceIdValidator.IsValid(request.ClientDeviceId) ||
            !Ed25519DeviceCrypto.IsSupportedKeyAlgorithm(request.ClientKeyAlgorithm) ||
            string.IsNullOrWhiteSpace(request.ClientPublicKey) ||
            string.IsNullOrWhiteSpace(request.ClientProof) ||
            string.IsNullOrWhiteSpace(request.ClientProofIssuedAt))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                request.ClientProofIssuedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var issuedAt))
        {
            return false;
        }

        if (Math.Abs((now - issuedAt).TotalSeconds) > MirrorProtocolConstants.PairProofMaxSkewSeconds)
        {
            return false;
        }

        if (!Ed25519DeviceCrypto.TryBase64UrlDecode(request.ClientPublicKey, out var pubKeyBytes) ||
            pubKeyBytes.Length != Ed25519DeviceCrypto.PublicKeySizeBytes)
        {
            return false;
        }

        computedFingerprint = Ed25519DeviceCrypto.ComputeFingerprint(pubKeyBytes);
        if (!string.IsNullOrWhiteSpace(request.ClientFingerprint) &&
            !string.Equals(request.ClientFingerprint.Trim(), computedFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var canonicalMessage = Ed25519DeviceCrypto.BuildPairProofMessage(
            request.AgentId,
            request.ClientDeviceId,
            request.ClientKeyAlgorithm,
            request.ClientPublicKey,
            request.ClientProofIssuedAt);

        return Ed25519DeviceCrypto.VerifyBase64Url(request.ClientPublicKey, canonicalMessage, request.ClientProof);
    }

    private void PruneExpiredChallenges(DateTimeOffset now)
    {
        foreach (var kvp in _challenges)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                _challenges.TryRemove(kvp.Key, out _);
            }
        }
    }

    private void PruneExpiredTokens(DateTimeOffset now)
    {
        foreach (var kvp in _issuedTokens)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                _issuedTokens.TryRemove(kvp.Key, out _);
            }
        }
    }

    private sealed record ChallengeEntry(
        string ChallengeId,
        string AgentId,
        string ClientDeviceId,
        string Nonce,
        DateTimeOffset ExpiresAt);

    private sealed record IssuedTokenEntry(
        string GrantId,
        string ClientDeviceId,
        DateTimeOffset ExpiresAt);
}

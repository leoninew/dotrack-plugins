using System.Globalization;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Multi-process-safe atomic storage for trusted client devices, pending pairing requests,
/// operator pairing decisions, grant revocation events, and client-side paired targets under
/// <c>&lt;DataDir&gt;/mirror/</c>. Shared by <c>mirror trust</c>, <c>mirror pair</c>, <c>mirror agent</c>, and <c>mirror exec</c>.
/// </summary>
public sealed class TrustedDeviceStore
{
    /// <summary>Error code used when no pending pairing matches the supplied code or request ID.</summary>
    public const string ErrorPairingNotFound = "pairing_not_found";

    /// <summary>Returns the path to <c>&lt;DataDir&gt;/mirror/trusted-devices.json</c>.</summary>
    public static string GetTrustedDevicesPath(string dataDirectory) =>
        Path.Combine(ValidateDataDirectory(dataDirectory), "mirror", "trusted-devices.json");

    /// <summary>Returns the path to <c>&lt;DataDir&gt;/mirror/pending-pairings.json</c>.</summary>
    public static string GetPendingPairingsPath(string dataDirectory) =>
        Path.Combine(ValidateDataDirectory(dataDirectory), "mirror", "pending-pairings.json");

    /// <summary>Returns the path to <c>&lt;DataDir&gt;/mirror/pair-decisions.json</c>.</summary>
    public static string GetPairDecisionsPath(string dataDirectory) =>
        Path.Combine(ValidateDataDirectory(dataDirectory), "mirror", "pair-decisions.json");

    /// <summary>Returns the path to <c>&lt;DataDir&gt;/mirror/revocations.json</c>.</summary>
    public static string GetRevocationsPath(string dataDirectory) =>
        Path.Combine(ValidateDataDirectory(dataDirectory), "mirror", "revocations.json");

    /// <summary>Returns the path to <c>&lt;DataDir&gt;/mirror/paired-targets.json</c>.</summary>
    public static string GetPairedTargetsPath(string dataDirectory) =>
        Path.Combine(ValidateDataDirectory(dataDirectory), "mirror", "paired-targets.json");

    /// <summary>
    /// Lists trusted client devices stored in <c>trusted-devices.json</c>.
    /// </summary>
    public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices(string dataDirectory, bool includeRevoked = false)
    {
        var doc = AtomicJsonFileStore.ReadOrDefault<TrustedDevicesDocument>(GetTrustedDevicesPath(dataDirectory));
        if (doc?.Devices is null || doc.Devices.Count == 0)
        {
            return [];
        }

        return doc.Devices
            .Where(d => includeRevoked || !d.Revoked)
            .OrderBy(static d => d.DeviceId, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Looks up a trusted device record by <paramref name="deviceId"/> (including revoked records so callers can distinguish
    /// <c>device_revoked</c> from <c>device_not_trusted</c>).
    /// </summary>
    public TrustedDeviceRecord? FindTrustedDevice(string dataDirectory, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        var doc = AtomicJsonFileStore.ReadOrDefault<TrustedDevicesDocument>(GetTrustedDevicesPath(dataDirectory));
        return doc?.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId.Trim(), StringComparison.Ordinal));
    }

    /// <summary>
    /// Looks up a trusted device record by <paramref name="grantId"/> (including revoked records).
    /// </summary>
    public TrustedDeviceRecord? FindTrustedDeviceByGrant(string dataDirectory, string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
        {
            return null;
        }

        var doc = AtomicJsonFileStore.ReadOrDefault<TrustedDevicesDocument>(GetTrustedDevicesPath(dataDirectory));
        return doc?.Devices.FirstOrDefault(d => string.Equals(d.GrantId, grantId.Trim(), StringComparison.Ordinal));
    }

    /// <summary>
    /// Persists or updates a pending pairing request in <c>pending-pairings.json</c> while pruning expired entries.
    /// </summary>
    public void AddOrUpdatePendingPairing(
        string dataDirectory,
        PendingPairingRecord record,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(record);

        var path = GetPendingPairingsPath(dataDirectory);
        var currentTime = now ?? DateTimeOffset.UtcNow;

        AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PendingPairingsDocument>(path) ?? new PendingPairingsDocument();
            var retained = doc.Pending
                .Where(p => !string.Equals(p.RequestId, record.RequestId, StringComparison.Ordinal) &&
                            !IsExpired(p.ExpiresAt, currentTime))
                .ToList();

            retained.Add(record);
            AtomicJsonFileStore.WriteAtomic(path, new PendingPairingsDocument { Pending = retained });
            return true;
        });
    }

    /// <summary>
    /// Lists pending pairing requests from <c>pending-pairings.json</c>, filtering out expired requests by default.
    /// </summary>
    public IReadOnlyList<PendingPairingRecord> ListPendingPairings(
        string dataDirectory,
        bool includeExpired = false,
        DateTimeOffset? now = null)
    {
        var path = GetPendingPairingsPath(dataDirectory);
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var doc = AtomicJsonFileStore.ReadOrDefault<PendingPairingsDocument>(path);
        if (doc?.Pending is null || doc.Pending.Count == 0)
        {
            return [];
        }

        return doc.Pending
            .Where(p => includeExpired || !IsExpired(p.ExpiresAt, currentTime))
            .OrderBy(static p => p.ReceivedAt, StringComparer.Ordinal)
            .ThenBy(static p => p.RequestId, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Approves a pending pairing matched by <c>confirmCode</c> or <c>requestId</c>:
    /// verifies it has not expired, generates a <c>grt_&lt;24hex&gt;</c> grant ID,
    /// writes the trusted device to <c>trusted-devices.json</c>, removes it from <c>pending-pairings.json</c>,
    /// and appends an approval decision to <c>pair-decisions.json</c> for online <c>mirror agent</c> delivery.
    /// </summary>
    public TrustApproveResult ApprovePairing(
        string dataDirectory,
        string codeOrRequestId,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(codeOrRequestId))
        {
            throw new TrustStoreException(ErrorPairingNotFound, "Confirmation code or request ID is required.");
        }

        var selector = codeOrRequestId.Trim();
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var pendingPath = GetPendingPairingsPath(dataDirectory);
        var trustedPath = GetTrustedDevicesPath(dataDirectory);
        var decisionsPath = GetPairDecisionsPath(dataDirectory);

        PendingPairingRecord? matched = null;
        var matchedExpired = false;

        AtomicJsonFileStore.ExecuteWithFileLock(pendingPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PendingPairingsDocument>(pendingPath) ?? new PendingPairingsDocument();
            var remaining = new List<PendingPairingRecord>(doc.Pending.Count);

            foreach (var item in doc.Pending)
            {
                if (matched is null && MatchesPendingSelector(item, selector))
                {
                    matched = item;
                    matchedExpired = IsExpired(item.ExpiresAt, currentTime);
                    // Remove matched item from pending queue either way (approved or expired cleanup).
                    continue;
                }

                if (!IsExpired(item.ExpiresAt, currentTime))
                {
                    remaining.Add(item);
                }
            }

            if (matched is not null || remaining.Count != doc.Pending.Count)
            {
                AtomicJsonFileStore.WriteAtomic(pendingPath, new PendingPairingsDocument { Pending = remaining });
            }

            return true;
        });

        if (matched is null)
        {
            throw new TrustStoreException(
                ErrorPairingNotFound,
                $"No pending pairing found matching '{selector}'.");
        }

        if (matchedExpired)
        {
            throw new TrustStoreException(
                MirrorErrorCodes.PairingExpired,
                $"Pairing request '{matched.RequestId}' (code {matched.ConfirmCode}) expired at {matched.ExpiresAt}.");
        }

        var approvedAt = currentTime.ToString("O");
        var grantId = Ed25519DeviceCrypto.GenerateGrantId();

        var trustedRecord = new TrustedDeviceRecord
        {
            DeviceId = matched.ClientDeviceId,
            GrantId = grantId,
            Label = matched.DeviceLabel,
            KeyAlgorithm = matched.ClientKeyAlgorithm,
            PublicKey = matched.ClientPublicKey,
            Fingerprint = matched.ClientFingerprint,
            ApprovedAt = approvedAt,
            Revoked = false,
            RevokedAt = null,
        };

        AtomicJsonFileStore.ExecuteWithFileLock(trustedPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<TrustedDevicesDocument>(trustedPath) ?? new TrustedDevicesDocument();
            var devices = doc.Devices
                .Where(d => !string.Equals(d.DeviceId, trustedRecord.DeviceId, StringComparison.Ordinal))
                .ToList();
            devices.Add(trustedRecord);
            AtomicJsonFileStore.WriteAtomic(trustedPath, new TrustedDevicesDocument { Devices = devices });
            return true;
        });

        AppendDecision(decisionsPath, new PairDecisionRecord
        {
            RequestId = matched.RequestId,
            Approved = true,
            GrantId = grantId,
            ClientDeviceId = matched.ClientDeviceId,
            Reason = null,
            DecidedAt = approvedAt,
        });

        return new TrustApproveResult(matched.RequestId, matched.ConfirmCode, trustedRecord);
    }

    /// <summary>
    /// Directly approves a verified client device (for example, via a valid one-time join code proof)
    /// without going through <c>pending-pairings.json</c> or <c>pair-decisions.json</c>,
    /// immediately issuing a fresh <c>grt_&lt;24hex&gt;</c> and writing to <c>trusted-devices.json</c>.
    /// </summary>
    public TrustedDeviceRecord ApproveDirect(
        string dataDirectory,
        string clientDeviceId,
        string deviceLabel,
        string keyAlgorithm,
        string clientPublicKey,
        string clientFingerprint,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientDeviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientFingerprint);

        var currentTime = now ?? DateTimeOffset.UtcNow;
        var approvedAt = currentTime.ToString("O");
        var grantId = Ed25519DeviceCrypto.GenerateGrantId();

        var trustedRecord = new TrustedDeviceRecord
        {
            DeviceId = clientDeviceId.Trim(),
            GrantId = grantId,
            Label = string.IsNullOrWhiteSpace(deviceLabel) ? clientDeviceId.Trim() : deviceLabel.Trim(),
            KeyAlgorithm = string.IsNullOrWhiteSpace(keyAlgorithm)
                ? MirrorProtocolConstants.DeviceKeyAlgorithmEd25519
                : keyAlgorithm.Trim(),
            PublicKey = clientPublicKey.Trim(),
            Fingerprint = clientFingerprint.Trim().ToLowerInvariant(),
            ApprovedAt = approvedAt,
            Revoked = false,
            RevokedAt = null,
        };

        var trustedPath = GetTrustedDevicesPath(dataDirectory);
        AtomicJsonFileStore.ExecuteWithFileLock(trustedPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<TrustedDevicesDocument>(trustedPath) ?? new TrustedDevicesDocument();
            var devices = doc.Devices
                .Where(d => !string.Equals(d.DeviceId, trustedRecord.DeviceId, StringComparison.Ordinal))
                .ToList();
            devices.Add(trustedRecord);
            AtomicJsonFileStore.WriteAtomic(trustedPath, new TrustedDevicesDocument { Devices = devices });
            return true;
        });

        return trustedRecord;
    }

    /// <summary>
    /// Rejects a pending pairing matched by <c>confirmCode</c> or <c>requestId</c>, removing it from
    /// <c>pending-pairings.json</c> and queueing a rejection decision in <c>pair-decisions.json</c>.
    /// </summary>
    public TrustRejectResult RejectPairing(
        string dataDirectory,
        string codeOrRequestId,
        string? reason = null,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(codeOrRequestId))
        {
            throw new TrustStoreException(ErrorPairingNotFound, "Confirmation code or request ID is required.");
        }

        var selector = codeOrRequestId.Trim();
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var pendingPath = GetPendingPairingsPath(dataDirectory);
        var decisionsPath = GetPairDecisionsPath(dataDirectory);

        PendingPairingRecord? matched = null;
        var matchedExpired = false;

        AtomicJsonFileStore.ExecuteWithFileLock(pendingPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PendingPairingsDocument>(pendingPath) ?? new PendingPairingsDocument();
            var remaining = new List<PendingPairingRecord>(doc.Pending.Count);

            foreach (var item in doc.Pending)
            {
                if (matched is null && MatchesPendingSelector(item, selector))
                {
                    matched = item;
                    matchedExpired = IsExpired(item.ExpiresAt, currentTime);
                    continue;
                }

                if (!IsExpired(item.ExpiresAt, currentTime))
                {
                    remaining.Add(item);
                }
            }

            if (matched is not null || remaining.Count != doc.Pending.Count)
            {
                AtomicJsonFileStore.WriteAtomic(pendingPath, new PendingPairingsDocument { Pending = remaining });
            }

            return true;
        });

        if (matched is null)
        {
            throw new TrustStoreException(
                ErrorPairingNotFound,
                $"No pending pairing found matching '{selector}'.");
        }

        if (matchedExpired)
        {
            throw new TrustStoreException(
                MirrorErrorCodes.PairingExpired,
                $"Pairing request '{matched.RequestId}' (code {matched.ConfirmCode}) expired at {matched.ExpiresAt}.");
        }

        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Rejected by operator" : reason.Trim();

        AppendDecision(decisionsPath, new PairDecisionRecord
        {
            RequestId = matched.RequestId,
            Approved = false,
            GrantId = null,
            ClientDeviceId = matched.ClientDeviceId,
            Reason = effectiveReason,
            DecidedAt = currentTime.ToString("O"),
        });

        return new TrustRejectResult(matched.RequestId, matched.ConfirmCode, matched.ClientDeviceId, effectiveReason);
    }

    /// <summary>
    /// Revokes a trusted device matched by <c>deviceId</c> or <c>grantId</c>.
    /// Marks <c>revoked: true</c> atomically in <c>trusted-devices.json</c> (effective offline and across restarts)
    /// AND queues a revocation event in <c>revocations.json</c> so an online <c>mirror agent</c> immediately
    /// sends <c>GRANT_REVOKED</c> and kills active process trees bound to that grant.
    /// </summary>
    public TrustRevokeResult RevokeDevice(
        string dataDirectory,
        string deviceIdOrGrantId,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(deviceIdOrGrantId))
        {
            throw new TrustStoreException(MirrorErrorCodes.DeviceNotTrusted, "Device ID or grant ID is required.");
        }

        var selector = deviceIdOrGrantId.Trim();
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var trustedPath = GetTrustedDevicesPath(dataDirectory);
        var revocationsPath = GetRevocationsPath(dataDirectory);

        TrustedDeviceRecord? updatedRecord = null;
        var alreadyRevoked = false;

        AtomicJsonFileStore.ExecuteWithFileLock(trustedPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<TrustedDevicesDocument>(trustedPath) ?? new TrustedDevicesDocument();
            var list = new List<TrustedDeviceRecord>(doc.Devices.Count);

            foreach (var item in doc.Devices)
            {
                if (updatedRecord is null &&
                    (string.Equals(item.DeviceId, selector, StringComparison.Ordinal) ||
                     string.Equals(item.GrantId, selector, StringComparison.Ordinal)))
                {
                    alreadyRevoked = item.Revoked;
                    updatedRecord = item.Revoked
                        ? item
                        : item with { Revoked = true, RevokedAt = currentTime.ToString("O") };
                    list.Add(updatedRecord);
                }
                else
                {
                    list.Add(item);
                }
            }

            if (updatedRecord is not null && !alreadyRevoked)
            {
                AtomicJsonFileStore.WriteAtomic(trustedPath, new TrustedDevicesDocument { Devices = list });
            }

            return true;
        });

        if (updatedRecord is null)
        {
            throw new TrustStoreException(
                MirrorErrorCodes.DeviceNotTrusted,
                $"No trusted device found matching '{selector}'.");
        }

        // Queue revocation event for online mirror agent pickup (even if already revoked, re-emit ensures relay sync).
        AppendRevocation(revocationsPath, new GrantRevocationRecord
        {
            GrantId = updatedRecord.GrantId,
            ClientDeviceId = updatedRecord.DeviceId,
            RevokedAt = updatedRecord.RevokedAt ?? currentTime.ToString("O"),
        });

        return new TrustRevokeResult(updatedRecord, alreadyRevoked);
    }

    /// <summary>
    /// Atomically drains all queued pairing decisions from <c>pair-decisions.json</c> (consumed by <c>mirror agent</c>).
    /// </summary>
    public IReadOnlyList<PairDecisionRecord> DrainPendingDecisions(string dataDirectory)
    {
        var path = GetPairDecisionsPath(dataDirectory);
        if (!File.Exists(path))
        {
            return [];
        }

        return AtomicJsonFileStore.ExecuteWithFileLock<IReadOnlyList<PairDecisionRecord>>(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairDecisionsDocument>(path);
            if (doc?.Decisions is null || doc.Decisions.Count == 0)
            {
                return [];
            }

            AtomicJsonFileStore.WriteAtomic(path, new PairDecisionsDocument { Decisions = [] });
            return doc.Decisions.ToArray();
        });
    }

    /// <summary>
    /// Atomically drains all queued grant revocation events from <c>revocations.json</c> (consumed by <c>mirror agent</c>).
    /// </summary>
    public IReadOnlyList<GrantRevocationRecord> DrainPendingRevocations(string dataDirectory)
    {
        var path = GetRevocationsPath(dataDirectory);
        if (!File.Exists(path))
        {
            return [];
        }

        return AtomicJsonFileStore.ExecuteWithFileLock<IReadOnlyList<GrantRevocationRecord>>(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<RevocationsDocument>(path);
            if (doc?.Revocations is null || doc.Revocations.Count == 0)
            {
                return [];
            }

            AtomicJsonFileStore.WriteAtomic(path, new RevocationsDocument { Revocations = [] });
            return doc.Revocations.ToArray();
        });
    }

    /// <summary>
    /// Saves or updates a client-side paired target entry in <c>paired-targets.json</c>.
    /// </summary>
    public void SavePairedTarget(string dataDirectory, PairedTargetRecord target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var path = GetPairedTargetsPath(dataDirectory);

        AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(path) ?? new PairedTargetsDocument();
            var list = doc.Targets
                .Where(t => !string.Equals(t.AgentId, target.AgentId, StringComparison.Ordinal))
                .ToList();
            list.Add(target);
            AtomicJsonFileStore.WriteAtomic(path, new PairedTargetsDocument { Targets = list });
            return true;
        });
    }

    /// <summary>
    /// Attempts to look up a paired target record by <paramref name="agentId"/> in <c>paired-targets.json</c>.
    /// </summary>
    public PairedTargetRecord? TryGetPairedTarget(string dataDirectory, string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return null;
        }

        var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(GetPairedTargetsPath(dataDirectory));
        return doc?.Targets.FirstOrDefault(t => string.Equals(t.AgentId, agentId.Trim(), StringComparison.Ordinal));
    }

    /// <summary>
    /// Lists all client-side paired targets from <c>paired-targets.json</c>.
    /// </summary>
    public IReadOnlyList<PairedTargetRecord> ListPairedTargets(string dataDirectory)
    {
        var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(GetPairedTargetsPath(dataDirectory));
        if (doc?.Targets is null || doc.Targets.Count == 0)
        {
            return [];
        }

        return doc.Targets.OrderBy(static t => t.AgentId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Removes a paired target record for <paramref name="agentId"/> from <c>paired-targets.json</c>.
    /// </summary>
    public bool RemovePairedTarget(string dataDirectory, string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return false;
        }

        var path = GetPairedTargetsPath(dataDirectory);
        if (!File.Exists(path))
        {
            return false;
        }

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(path) ?? new PairedTargetsDocument();
            var filtered = doc.Targets
                .Where(t => !string.Equals(t.AgentId, agentId.Trim(), StringComparison.Ordinal))
                .ToList();

            if (filtered.Count == doc.Targets.Count)
            {
                return false;
            }

            AtomicJsonFileStore.WriteAtomic(path, new PairedTargetsDocument { Targets = filtered });
            return true;
        });
    }

    private static void AppendDecision(string decisionsPath, PairDecisionRecord decision)
    {
        AtomicJsonFileStore.ExecuteWithFileLock(decisionsPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairDecisionsDocument>(decisionsPath) ?? new PairDecisionsDocument();
            var list = doc.Decisions
                .Where(d => !string.Equals(d.RequestId, decision.RequestId, StringComparison.Ordinal))
                .ToList();
            list.Add(decision);
            AtomicJsonFileStore.WriteAtomic(decisionsPath, new PairDecisionsDocument { Decisions = list });
            return true;
        });
    }

    private static void AppendRevocation(string revocationsPath, GrantRevocationRecord revocation)
    {
        AtomicJsonFileStore.ExecuteWithFileLock(revocationsPath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<RevocationsDocument>(revocationsPath) ?? new RevocationsDocument();
            var list = doc.Revocations
                .Where(r => !string.Equals(r.GrantId, revocation.GrantId, StringComparison.Ordinal))
                .ToList();
            list.Add(revocation);
            AtomicJsonFileStore.WriteAtomic(revocationsPath, new RevocationsDocument { Revocations = list });
            return true;
        });
    }

    private static bool MatchesPendingSelector(PendingPairingRecord item, string selector)
    {
        return string.Equals(item.ConfirmCode, selector, StringComparison.Ordinal) ||
               string.Equals(item.RequestId, selector, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpired(string? expiresAtIso, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(expiresAtIso))
        {
            return true;
        }

        return !DateTimeOffset.TryParse(
                   expiresAtIso,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.RoundtripKind,
                   out var expiresAt) ||
               expiresAt <= now;
    }

    private static string ValidateDataDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return dataDirectory;
    }

    private sealed record TrustedDevicesDocument
    {
        public IReadOnlyList<TrustedDeviceRecord> Devices { get; init; } = [];
    }

    private sealed record PendingPairingsDocument
    {
        public IReadOnlyList<PendingPairingRecord> Pending { get; init; } = [];
    }

    private sealed record PairDecisionsDocument
    {
        public IReadOnlyList<PairDecisionRecord> Decisions { get; init; } = [];
    }

    private sealed record RevocationsDocument
    {
        public IReadOnlyList<GrantRevocationRecord> Revocations { get; init; } = [];
    }

    private sealed record PairedTargetsDocument
    {
        public IReadOnlyList<PairedTargetRecord> Targets { get; init; } = [];
    }
}

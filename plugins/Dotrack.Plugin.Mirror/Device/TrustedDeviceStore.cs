using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Multi-process-safe atomic storage for trusted client devices, grant revocation events,
/// and client-side paired targets under <c>&lt;DataDir&gt;/mirror/</c>.
/// Shared by <c>mirror trust</c>, <c>mirror join</c>, <c>mirror up</c>, <c>mirror hosts</c>, and <c>mirror exec</c>.
/// </summary>
public sealed class TrustedDeviceStore
{
    /// <summary>Regular expression pattern for valid paired host alias values (1-64 chars).</summary>
    public const string HostAliasPattern = "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$";

    private static readonly Regex HostAliasRegex = new(HostAliasPattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Returns the path to <c>&lt;DataDir&gt;/mirror/trusted-devices.json</c>.</summary>
    public static string GetTrustedDevicesPath(string dataDirectory) =>
        Path.Combine(ValidateDataDirectory(dataDirectory), "mirror", "trusted-devices.json");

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
    /// Directly approves a verified client device (via a valid one-time join code proof),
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
    /// Revokes a trusted device matched by <c>deviceId</c> or <c>grantId</c>.
    /// Marks <c>revoked: true</c> atomically in <c>trusted-devices.json</c> (effective offline and across restarts)
    /// AND queues a revocation event in <c>revocations.json</c> so an online agent immediately
    /// sends <c>GRANT_REVOKED</c> and kills active process trees bound to that grant.
    /// </summary>
    public TrustRevokeResult RevokeDevice(
        string dataDirectory,
        string deviceIdOrGrantId,
        DateTimeOffset? now = null,
        bool enqueueNotification = true)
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

        if (enqueueNotification)
        {
            AppendRevocation(revocationsPath, new GrantRevocationRecord
            {
                GrantId = updatedRecord.GrantId,
                ClientDeviceId = updatedRecord.DeviceId,
                RevokedAt = updatedRecord.RevokedAt ?? currentTime.ToString("O"),
            });
        }

        return new TrustRevokeResult(updatedRecord, alreadyRevoked);
    }

    /// <summary>
    /// Atomically drains all queued grant revocation events from <c>revocations.json</c>.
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
    /// Returns <see langword="true"/> when <paramref name="alias"/> matches <see cref="HostAliasPattern"/>.
    /// </summary>
    public static bool IsValidHostAlias(string? alias)
    {
        return !string.IsNullOrWhiteSpace(alias) && HostAliasRegex.IsMatch(alias.Trim());
    }

    /// <summary>
    /// Validates a host alias or throws <see cref="CommandUsageException"/> (exit code 2).
    /// </summary>
    public static string ValidateHostAliasOrThrow(string? alias, string? commandName = null, string? optionName = "--as")
    {
        if (!IsValidHostAlias(alias))
        {
            throw new CommandUsageException(
                $"Invalid host alias '{alias}'. Expected 1-64 characters matching {HostAliasPattern}.",
                commandName,
                optionName);
        }

        return alias!.Trim();
    }

    /// <summary>
    /// Validates that <paramref name="alias"/> does not collide with any other host's <c>Alias</c> or <c>AgentId</c>.
    /// </summary>
    public void EnsureHostAliasAvailable(
        string dataDirectory,
        string alias,
        string? excludeAgentId = null,
        string? commandName = null,
        string? optionName = "--as")
    {
        var validated = ValidateHostAliasOrThrow(alias, commandName, optionName);
        var targets = ListPairedTargets(dataDirectory);
        var conflict = FindAliasConflict(targets, validated, excludeAgentId);
        if (conflict is not null)
        {
            throw new CommandUsageException(
                $"Host alias '{validated}' conflicts with existing paired host '{conflict.AgentId}'" +
                (string.IsNullOrWhiteSpace(conflict.Alias) ? "." : $" (alias '{conflict.Alias}')."),
                commandName,
                optionName);
        }
    }

    /// <summary>
    /// Saves or updates a client-side paired target entry in <c>paired-targets.json</c>.
    /// Preserves existing <c>Alias</c>, <c>Tags</c>, and <c>LastUsedAt</c> on re-pair when omitted in <paramref name="target"/>.
    /// </summary>
    public void SavePairedTarget(string dataDirectory, PairedTargetRecord target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var path = GetPairedTargetsPath(dataDirectory);

        AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(path) ?? new PairedTargetsDocument();
            var existing = doc.Targets.FirstOrDefault(t => string.Equals(t.AgentId, target.AgentId, StringComparison.Ordinal));

            var mergedAlias = !string.IsNullOrWhiteSpace(target.Alias)
                ? ValidateHostAliasOrThrow(target.Alias)
                : existing?.Alias;

            if (!string.IsNullOrWhiteSpace(mergedAlias))
            {
                var conflict = FindAliasConflict(doc.Targets, mergedAlias, target.AgentId);
                if (conflict is not null)
                {
                    throw new TrustStoreException(
                        MirrorErrorCodes.InvalidRequest,
                        $"Host alias '{mergedAlias}' conflicts with existing paired host '{conflict.AgentId}'.");
                }
            }

            var mergedTags = target.Tags is not null
                ? NormalizeTags(target.Tags)
                : existing?.Tags;
            var mergedLastUsedAt = !string.IsNullOrWhiteSpace(target.LastUsedAt)
                ? target.LastUsedAt
                : existing?.LastUsedAt;

            var toSave = target with
            {
                Alias = mergedAlias,
                Tags = mergedTags,
                LastUsedAt = mergedLastUsedAt,
            };

            var list = doc.Targets
                .Where(t => !string.Equals(t.AgentId, target.AgentId, StringComparison.Ordinal))
                .ToList();
            list.Add(toSave);
            AtomicJsonFileStore.WriteAtomic(path, new PairedTargetsDocument { Targets = list });
            return true;
        });
    }

    /// <summary>
    /// Attempts to look up a paired target record by exact <paramref name="agentId"/> in <c>paired-targets.json</c>.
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
    /// Resolves a paired target record by local <c>Alias</c> or <c>AgentId</c> (alias takes priority, then agentId).
    /// </summary>
    public PairedTargetRecord? ResolvePairedTarget(string dataDirectory, string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector) || string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(GetPairedTargetsPath(dataDirectory));
        if (doc?.Targets is null || doc.Targets.Count == 0)
        {
            return null;
        }

        return FindTargetBySelector(doc.Targets, selector.Trim());
    }

    /// <summary>
    /// Renames or clears the local alias of a paired host matched by <paramref name="selector"/> (alias or agentId).
    /// </summary>
    public PairedTargetRecord UpdateHostAlias(string dataDirectory, string selector, string? newAlias)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            throw new TrustStoreException(MirrorErrorCodes.InvalidRequest, "Host selector is required.");
        }

        string? validatedAlias = null;
        if (!string.IsNullOrWhiteSpace(newAlias))
        {
            validatedAlias = ValidateHostAliasOrThrow(newAlias, "mirror hosts rename", "newAlias");
        }

        var path = GetPairedTargetsPath(dataDirectory);
        var trimmedSelector = selector.Trim();

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(path) ?? new PairedTargetsDocument();
            var matched = FindTargetBySelector(doc.Targets, trimmedSelector);
            if (matched is null)
            {
                throw new TrustStoreException(
                    MirrorErrorCodes.DeviceNotTrusted,
                    $"No paired host found matching '{trimmedSelector}'.");
            }

            if (validatedAlias is not null)
            {
                var conflict = FindAliasConflict(doc.Targets, validatedAlias, matched.AgentId);
                if (conflict is not null)
                {
                    throw new TrustStoreException(
                        MirrorErrorCodes.InvalidRequest,
                        $"Host alias '{validatedAlias}' conflicts with existing paired host '{conflict.AgentId}'.");
                }
            }

            var updated = matched with { Alias = validatedAlias };
            var list = doc.Targets
                .Select(t => string.Equals(t.AgentId, matched.AgentId, StringComparison.Ordinal) ? updated : t)
                .ToList();
            AtomicJsonFileStore.WriteAtomic(path, new PairedTargetsDocument { Targets = list });
            return updated;
        });
    }

    /// <summary>
    /// Updates <c>lastUsedAt</c> for a paired host in <c>paired-targets.json</c> (best-effort; returns <see langword="false"/> if not found).
    /// </summary>
    public bool TouchHostLastUsed(string dataDirectory, string agentId, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(agentId))
        {
            return false;
        }

        var path = GetPairedTargetsPath(dataDirectory);
        if (!File.Exists(path))
        {
            return false;
        }

        var trimmed = agentId.Trim();
        var stamp = (now ?? DateTimeOffset.UtcNow).ToString("O");

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(path);
            if (doc?.Targets is null || doc.Targets.Count == 0)
            {
                return false;
            }

            var updated = false;
            var list = new List<PairedTargetRecord>(doc.Targets.Count);
            foreach (var item in doc.Targets)
            {
                if (string.Equals(item.AgentId, trimmed, StringComparison.Ordinal))
                {
                    list.Add(item with { LastUsedAt = stamp });
                    updated = true;
                }
                else
                {
                    list.Add(item);
                }
            }

            if (updated)
            {
                AtomicJsonFileStore.WriteAtomic(path, new PairedTargetsDocument { Targets = list });
            }

            return updated;
        });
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
        return RemovePairedTargetBySelector(dataDirectory, agentId) is not null;
    }

    /// <summary>
    /// Removes a paired target record matched by <c>Alias</c> or <c>AgentId</c> from <c>paired-targets.json</c>,
    /// returning the removed record or <see langword="null"/> when no host matched.
    /// </summary>
    public PairedTargetRecord? RemovePairedTargetBySelector(string dataDirectory, string selector)
    {
        if (string.IsNullOrWhiteSpace(selector) || string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        var path = GetPairedTargetsPath(dataDirectory);
        if (!File.Exists(path))
        {
            return null;
        }

        var trimmed = selector.Trim();
        return AtomicJsonFileStore.ExecuteWithFileLock<PairedTargetRecord?>(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<PairedTargetsDocument>(path) ?? new PairedTargetsDocument();
            var matched = FindTargetBySelector(doc.Targets, trimmed);
            if (matched is null)
            {
                return null;
            }

            var filtered = doc.Targets
                .Where(t => !string.Equals(t.AgentId, matched.AgentId, StringComparison.Ordinal))
                .ToList();

            AtomicJsonFileStore.WriteAtomic(path, new PairedTargetsDocument { Targets = filtered });
            return matched;
        });
    }

    private static PairedTargetRecord? FindTargetBySelector(IReadOnlyList<PairedTargetRecord> targets, string selector)
    {
        foreach (var item in targets)
        {
            if (!string.IsNullOrWhiteSpace(item.Alias) &&
                string.Equals(item.Alias, selector, StringComparison.Ordinal))
            {
                return item;
            }
        }

        foreach (var item in targets)
        {
            if (!string.IsNullOrWhiteSpace(item.Alias) &&
                string.Equals(item.Alias, selector, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        foreach (var item in targets)
        {
            if (string.Equals(item.AgentId, selector, StringComparison.Ordinal))
            {
                return item;
            }
        }

        foreach (var item in targets)
        {
            if (string.Equals(item.AgentId, selector, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    private static PairedTargetRecord? FindAliasConflict(
        IReadOnlyList<PairedTargetRecord> targets,
        string candidateAlias,
        string? excludeAgentId)
    {
        foreach (var item in targets)
        {
            if (!string.IsNullOrWhiteSpace(excludeAgentId) &&
                string.Equals(item.AgentId, excludeAgentId, StringComparison.Ordinal))
            {
                continue;
            }

            if ((!string.IsNullOrWhiteSpace(item.Alias) &&
                 string.Equals(item.Alias, candidateAlias, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(item.AgentId, candidateAlias, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    private static IReadOnlyList<string>? NormalizeTags(IReadOnlyList<string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return null;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            foreach (var part in tag.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }
        }

        return result.Count == 0 ? null : result;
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

    private static string ValidateDataDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return dataDirectory;
    }

    private sealed record TrustedDevicesDocument
    {
        public IReadOnlyList<TrustedDeviceRecord> Devices { get; init; } = [];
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

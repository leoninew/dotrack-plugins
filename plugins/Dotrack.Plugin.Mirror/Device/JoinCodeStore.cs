using System.Globalization;
using System.Security.Cryptography;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Persisted one-time join code record stored inside <c>&lt;DataDir&gt;/mirror/join-codes.json</c> (Unix <c>0600</c>).
/// </summary>
public sealed record JoinCodeRecord
{
    /// <summary>Unique join code identifier (<c>jc_&lt;16hex&gt;</c>).</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Optional target agent scope (<see langword="null"/> or empty permits any local agent).</summary>
    public string? AgentId { get; init; }

    /// <summary>Normalized 8-character join code secret (never printed by <c>--list</c> or diagnostic logs).</summary>
    public string NormalizedCode { get; init; } = string.Empty;

    /// <summary>Optional operator note describing who/what this join code is intended for.</summary>
    public string? Label { get; init; }

    /// <summary>UTC RFC3339 creation timestamp.</summary>
    public string CreatedAt { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;

    /// <summary>Initial configured maximum uses.</summary>
    public int MaxUses { get; init; } = MirrorProtocolConstants.JoinCodeDefaultMaxUses;

    /// <summary>Remaining permitted uses before automatic removal.</summary>
    public int RemainingUses { get; init; } = MirrorProtocolConstants.JoinCodeDefaultMaxUses;

    /// <summary>Cumulative failed verification attempts against this active code.</summary>
    public int FailedAttempts { get; init; }
}

/// <summary>
/// Safe non-secret metadata view returned by <see cref="JoinCodeStore.ListActive"/> (never contains plaintext code).
/// </summary>
public sealed record JoinCodeSummary
{
    /// <summary>Unique join code identifier (<c>jc_&lt;16hex&gt;</c>).</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Target agent scope, or <see langword="null"/> if unscoped.</summary>
    public string? AgentId { get; init; }

    /// <summary>Optional operator note.</summary>
    public string? Label { get; init; }

    /// <summary>UTC RFC3339 creation timestamp.</summary>
    public string CreatedAt { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 expiration timestamp.</summary>
    public string ExpiresAt { get; init; } = string.Empty;

    /// <summary>Initial configured maximum uses.</summary>
    public int MaxUses { get; init; }

    /// <summary>Remaining permitted uses.</summary>
    public int RemainingUses { get; init; }

    /// <summary>Cumulative failed attempts.</summary>
    public int FailedAttempts { get; init; }
}

/// <summary>
/// Result returned when issuing a new join code via <see cref="JoinCodeStore.Create"/>.
/// </summary>
public sealed record JoinCodeCreateResult(JoinCodeRecord Record, string DisplayCode);

/// <summary>
/// Result of atomically verifying and consuming a <c>joinProof</c> against active stored join codes.
/// </summary>
public sealed record JoinCodeConsumeResult(
    bool Matched,
    string? CodeId,
    string? Label,
    int RemainingUses);

internal sealed record JoinCodesDocument
{
    public List<JoinCodeRecord> Codes { get; init; } = [];
}

/// <summary>
/// Multi-process-safe atomic storage for one-time join codes at <c>&lt;DataDir&gt;/mirror/join-codes.json</c>.
/// Uses cross-process file locking, atomic replacement, and Unix <c>0600</c> permissions via <see cref="AtomicJsonFileStore"/>.
/// </summary>
public sealed class JoinCodeStore
{
    /// <summary>Returns the canonical path <c>&lt;DataDir&gt;/mirror/join-codes.json</c>.</summary>
    public static string GetJoinCodesPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "join-codes.json");
    }

    /// <summary>
    /// Generates and atomically persists a new short-lived join code (pruning expired/locked records).
    /// </summary>
    public JoinCodeCreateResult Create(
        string dataDirectory,
        string? agentId = null,
        int ttlSeconds = MirrorProtocolConstants.JoinCodeDefaultTtlSeconds,
        int maxUses = MirrorProtocolConstants.JoinCodeDefaultMaxUses,
        string? label = null,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        if (ttlSeconds < MirrorProtocolConstants.JoinCodeMinTtlSeconds ||
            ttlSeconds > MirrorProtocolConstants.JoinCodeMaxTtlSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttlSeconds),
                ttlSeconds,
                $"Join code TTL must be between {MirrorProtocolConstants.JoinCodeMinTtlSeconds} and {MirrorProtocolConstants.JoinCodeMaxTtlSeconds} seconds.");
        }

        if (maxUses < 1 || maxUses > MirrorProtocolConstants.JoinCodeMaxUsesLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxUses),
                maxUses,
                $"Join code max uses must be between 1 and {MirrorProtocolConstants.JoinCodeMaxUsesLimit}.");
        }

        var normalizedAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        var normalizedLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var displayCode = JoinCodeCrypto.Generate();
        if (!JoinCodeCrypto.TryNormalize(displayCode, out var normalizedCode))
        {
            throw new InvalidOperationException("Failed to normalize generated join code.");
        }

        var record = new JoinCodeRecord
        {
            Id = $"jc_{Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()}",
            AgentId = normalizedAgentId,
            NormalizedCode = normalizedCode,
            Label = normalizedLabel,
            CreatedAt = currentTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ExpiresAt = currentTime.AddSeconds(ttlSeconds).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            MaxUses = maxUses,
            RemainingUses = maxUses,
            FailedAttempts = 0,
        };

        var path = GetJoinCodesPath(dataDirectory);
        AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<JoinCodesDocument>(path) ?? new JoinCodesDocument();
            var active = PruneInactive(doc.Codes, currentTime);
            active.Add(record);
            AtomicJsonFileStore.WriteAtomic(path, new JoinCodesDocument { Codes = active });
            return true;
        });

        return new JoinCodeCreateResult(record, displayCode);
    }

    /// <summary>
    /// Lists all active non-expired join codes as safe metadata summaries (never exposing plaintext codes),
    /// automatically pruning expired/exhausted/locked entries.
    /// </summary>
    public IReadOnlyList<JoinCodeSummary> ListActive(
        string dataDirectory,
        string? agentId = null,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var path = GetJoinCodesPath(dataDirectory);
        if (!File.Exists(path))
        {
            return [];
        }

        var currentTime = now ?? DateTimeOffset.UtcNow;
        var filterAgent = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<JoinCodesDocument>(path) ?? new JoinCodesDocument();
            var active = PruneInactive(doc.Codes, currentTime);
            if (active.Count != doc.Codes.Count)
            {
                AtomicJsonFileStore.WriteAtomic(path, new JoinCodesDocument { Codes = active });
            }

            return active
                .Where(c => filterAgent is null || MatchesAgentScope(c.AgentId, filterAgent))
                .Select(static c => new JoinCodeSummary
                {
                    Id = c.Id,
                    AgentId = c.AgentId,
                    Label = c.Label,
                    CreatedAt = c.CreatedAt,
                    ExpiresAt = c.ExpiresAt,
                    MaxUses = c.MaxUses,
                    RemainingUses = c.RemainingUses,
                    FailedAttempts = c.FailedAttempts,
                })
                .ToArray();
        });
    }

    /// <summary>
    /// Removes active join codes (for <paramref name="agentId"/> when specified, or all codes when <see langword="null"/>/whitespace).
    /// Returns the number of removed records.
    /// </summary>
    public int Clear(string dataDirectory, string? agentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var path = GetJoinCodesPath(dataDirectory);
        if (!File.Exists(path))
        {
            return 0;
        }

        var filterAgent = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<JoinCodesDocument>(path) ?? new JoinCodesDocument();
            if (doc.Codes.Count == 0)
            {
                return 0;
            }

            List<JoinCodeRecord> remaining;
            int removed;
            if (filterAgent is null)
            {
                removed = doc.Codes.Count;
                remaining = [];
            }
            else
            {
                remaining = doc.Codes
                    .Where(c => !string.Equals(c.AgentId, filterAgent, StringComparison.Ordinal))
                    .ToList();
                removed = doc.Codes.Count - remaining.Count;
            }

            if (removed > 0)
            {
                AtomicJsonFileStore.WriteAtomic(path, new JoinCodesDocument { Codes = remaining });
            }

            return removed;
        });
    }

    /// <summary>
    /// Atomically verifies <paramref name="joinProof"/> against active stored join codes scoped to
    /// <paramref name="agentId"/> (or global unscoped codes) within a single cross-process file lock:
    /// <list type="bullet">
    ///   <item><description>On match: decrements <c>RemainingUses</c> (immediately deleting when 0) and returns <c>Matched = true</c>.</description></item>
    ///   <item><description>On mismatch: increments <c>FailedAttempts</c> for candidate codes (destroying any code reaching <see cref="MirrorProtocolConstants.JoinCodeMaxFailedAttempts"/>) and returns <c>Matched = false</c>.</description></item>
    /// </list>
    /// </summary>
    public JoinCodeConsumeResult TryConsumeMatchingProof(
        string dataDirectory,
        string agentId,
        string clientDeviceId,
        string clientPublicKey,
        string clientProofIssuedAt,
        string joinProof,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        if (string.IsNullOrWhiteSpace(joinProof) || joinProof.Length > MirrorProtocolConstants.MaxJoinProofLength)
        {
            return new JoinCodeConsumeResult(false, null, null, 0);
        }

        var path = GetJoinCodesPath(dataDirectory);
        if (!File.Exists(path))
        {
            return new JoinCodeConsumeResult(false, null, null, 0);
        }

        var currentTime = now ?? DateTimeOffset.UtcNow;
        var targetAgent = agentId.Trim();

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<JoinCodesDocument>(path) ?? new JoinCodesDocument();
            var active = PruneInactive(doc.Codes, currentTime);
            var changed = active.Count != doc.Codes.Count;

            if (active.Count == 0)
            {
                if (changed)
                {
                    AtomicJsonFileStore.WriteAtomic(path, new JoinCodesDocument { Codes = active });
                }

                return new JoinCodeConsumeResult(false, null, null, 0);
            }

            var matchedIndex = -1;
            for (var i = 0; i < active.Count; i++)
            {
                var candidate = active[i];
                if (!MatchesAgentScope(candidate.AgentId, targetAgent))
                {
                    continue;
                }

                if (JoinCodeCrypto.VerifyProof(
                        candidate.NormalizedCode,
                        targetAgent,
                        clientDeviceId,
                        clientPublicKey,
                        clientProofIssuedAt,
                        joinProof))
                {
                    if (matchedIndex < 0)
                    {
                        matchedIndex = i;
                    }
                }
            }

            if (matchedIndex >= 0)
            {
                var matched = active[matchedIndex];
                var nextRemaining = matched.RemainingUses - 1;
                if (nextRemaining <= 0)
                {
                    active.RemoveAt(matchedIndex);
                    nextRemaining = 0;
                }
                else
                {
                    active[matchedIndex] = matched with { RemainingUses = nextRemaining };
                }

                AtomicJsonFileStore.WriteAtomic(path, new JoinCodesDocument { Codes = active });
                return new JoinCodeConsumeResult(true, matched.Id, matched.Label, nextRemaining);
            }

            // Mismatch: increment FailedAttempts on every candidate code and destroy any reaching the lockout limit.
            var updated = new List<JoinCodeRecord>(active.Count);
            foreach (var item in active)
            {
                if (!MatchesAgentScope(item.AgentId, targetAgent))
                {
                    updated.Add(item);
                    continue;
                }

                changed = true;
                var nextFailures = item.FailedAttempts + 1;
                if (nextFailures < MirrorProtocolConstants.JoinCodeMaxFailedAttempts)
                {
                    updated.Add(item with { FailedAttempts = nextFailures });
                }
            }

            if (changed)
            {
                AtomicJsonFileStore.WriteAtomic(path, new JoinCodesDocument { Codes = updated });
            }

            return new JoinCodeConsumeResult(false, null, null, 0);
        });
    }

    private static bool MatchesAgentScope(string? recordAgentId, string targetAgentId)
    {
        return string.IsNullOrWhiteSpace(recordAgentId) ||
            string.Equals(recordAgentId.Trim(), targetAgentId, StringComparison.Ordinal);
    }

    private static List<JoinCodeRecord> PruneInactive(List<JoinCodeRecord> records, DateTimeOffset now)
    {
        var active = new List<JoinCodeRecord>(records.Count);
        foreach (var item in records)
        {
            if (item.RemainingUses <= 0 ||
                item.FailedAttempts >= MirrorProtocolConstants.JoinCodeMaxFailedAttempts ||
                IsExpired(item.ExpiresAt, now))
            {
                continue;
            }

            active.Add(item);
        }

        return active;
    }

    private static bool IsExpired(string? expiresAt, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(expiresAt))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(
                expiresAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return true;
        }

        return parsed <= now;
    }
}

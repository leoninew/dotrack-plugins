using System.Text;
using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Non-secret persisted profile defaults stored under
/// <c>&lt;DataDir&gt;/mirror/profiles/&lt;profile&gt;.json</c>.
/// Secrets (private keys, caller tokens, relay API tokens, grant tokens) are never stored here.
/// </summary>
public sealed record MirrorProfileSettings
{
    /// <summary>Persisted relay base URL.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Persisted default target <c>agentId</c> for client commands.</summary>
    public string? DefaultTarget { get; init; }

    /// <summary>Persisted local <c>agentId</c> for <c>mirror agent</c>.</summary>
    public string? AgentId { get; init; }

    /// <summary>Persisted working directory for <c>mirror agent</c>.</summary>
    public string? WorkDir { get; init; }

    /// <summary>Persisted workspace sandbox restriction flag for <c>mirror agent</c>.</summary>
    public bool? RestrictToWorkspace { get; init; }

    /// <summary>Persisted agent capability/routing tags.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Persisted explicit tool names to probe and expose.</summary>
    public IReadOnlyList<string>? ExposeTools { get; init; }

    /// <summary>Persisted agent E2EE requirement flag.</summary>
    public bool? RequireE2ee { get; init; }

    /// <summary>Persisted client default E2EE flag for <c>mirror exec</c>.</summary>
    public bool? DefaultE2ee { get; init; }

    /// <summary>Persisted headless Unix cleartext secret fallback preference.</summary>
    public bool? AllowCleartextSecretFallback { get; init; }

    /// <summary>Persisted GitHub repository hosting <c>mirror-relay</c> releases.</summary>
    public string? RelayRepo { get; init; }

    /// <summary>Persisted custom download base URL override for <c>mirror-relay</c>.</summary>
    public string? RelayBaseUrl { get; init; }

    /// <summary>Persisted <c>mirror-relay</c> version.</summary>
    public string? RelayVersion { get; init; }

    /// <summary>Persisted custom base URL override for <c>dotrack mirror update</c>.</summary>
    public string? UpdateBaseUrl { get; init; }

    /// <summary>ISO-8601 UTC timestamp when this profile file was last updated.</summary>
    public string? UpdatedAt { get; init; }
}

/// <summary>
/// Multi-process-safe atomic storage for per-profile non-secret mirror defaults under
/// <c>&lt;DataDir&gt;/mirror/profiles/&lt;sanitizedProfile&gt;.json</c>.
/// </summary>
public sealed class MirrorProfileSettingsStore
{
    /// <summary>Default profile identifier when <c>ICommandContext.ActiveProfile</c> is empty.</summary>
    public const string DefaultProfileName = "default";

    /// <summary>
    /// Sanitizes an arbitrary profile name into a safe single filename component, preventing path traversal.
    /// </summary>
    public static string SanitizeProfileName(string? profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return DefaultProfileName;
        }

        var trimmed = profileName.Trim();
        var builder = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('_');
            }
        }

        // Strip leading/trailing dots and collapse consecutive dots to guarantee no '.' or '..' segments.
        var sanitized = builder.ToString();
        while (sanitized.Contains("..", StringComparison.Ordinal))
        {
            sanitized = sanitized.Replace("..", "_", StringComparison.Ordinal);
        }

        sanitized = sanitized.Trim('.');
        if (string.IsNullOrEmpty(sanitized))
        {
            return DefaultProfileName;
        }

        if (sanitized.Length > 64)
        {
            sanitized = sanitized[..64];
        }

        return sanitized;
    }

    /// <summary>
    /// Returns the absolute JSON file path for <paramref name="profileName"/> inside <paramref name="dataDirectory"/>,
    /// enforcing strict containment within <c>&lt;DataDir&gt;/mirror/profiles</c>.
    /// </summary>
    public static string GetProfileFilePath(string dataDirectory, string? profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var profilesDir = Path.GetFullPath(Path.Combine(dataDirectory, "mirror", "profiles"));
        var safeName = SanitizeProfileName(profileName);
        var candidate = Path.GetFullPath(Path.Combine(profilesDir, $"{safeName}.json"));

        var expectedPrefix = profilesDir.EndsWith(Path.DirectorySeparatorChar)
            ? profilesDir
            : profilesDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!candidate.StartsWith(expectedPrefix, comparison))
        {
            throw new InvalidOperationException(
                $"Resolved profile settings path '{candidate}' escapes '{profilesDir}'.");
        }

        return candidate;
    }

    /// <summary>
    /// Loads persisted settings for <paramref name="profileName"/>, or returns an empty record when none exist.
    /// </summary>
    public MirrorProfileSettings Load(string dataDirectory, string? profileName)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return new MirrorProfileSettings();
        }

        var path = GetProfileFilePath(dataDirectory, profileName);
        return AtomicJsonFileStore.ReadOrDefault<MirrorProfileSettings>(path) ?? new MirrorProfileSettings();
    }

    /// <summary>
    /// Atomically persists <paramref name="settings"/> to the profile file under a cross-process file lock.
    /// </summary>
    public MirrorProfileSettings Save(string dataDirectory, string? profileName, MirrorProfileSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var path = GetProfileFilePath(dataDirectory, profileName);
        var stamped = settings with { UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            AtomicJsonFileStore.WriteAtomic(path, stamped);
            return stamped;
        });
    }

    /// <summary>
    /// Performs an atomic cross-process read-modify-write update on the profile settings file.
    /// </summary>
    public MirrorProfileSettings Update(
        string dataDirectory,
        string? profileName,
        Func<MirrorProfileSettings, MirrorProfileSettings> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);

        var path = GetProfileFilePath(dataDirectory, profileName);
        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var current = AtomicJsonFileStore.ReadOrDefault<MirrorProfileSettings>(path) ?? new MirrorProfileSettings();
            var updated = updater(current) with { UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
            AtomicJsonFileStore.WriteAtomic(path, updated);
            return updated;
        });
    }
}
